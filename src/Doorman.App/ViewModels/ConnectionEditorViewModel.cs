using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Providers;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.ViewModels;

/// <summary>
/// The connection editor: the form, its validation, the two database checks (test, privileges) and saving.
/// The password is only held here while typing; it is encrypted on save and never shown again.
/// </summary>
public sealed partial class ConnectionEditorViewModel : ObservableObject
{
    private const string LineBreak = "\r\n";

    private static readonly EnvironmentKind[] EnvironmentOrder =
        [EnvironmentKind.Development, EnvironmentKind.Staging, EnvironmentKind.Production];

    /// <summary>Kinds offered in the editor: only those with a registered provider, in enum order.</summary>
    private readonly DatabaseKind[] _kindOrder;

    private readonly IConnectionRepository _connections;
    private readonly IEventLog _events;
    private readonly IVault _vault;
    private readonly ConnectionChecker _checker;
    private readonly TimeProvider _time;
    private ConnectionProfile? _existing;
    private Guid _id = Guid.NewGuid();
    private bool _loading;
    private string _extraOptions = "";
    private CancellationTokenSource? _aliasLookup;

    public ConnectionEditorViewModel(
        IConnectionRepository connections,
        IEventLog events,
        IVault vault,
        IDatabaseProviderFactory providers,
        TimeProvider time)
    {
        _connections = connections;
        _events = events;
        _vault = vault;
        _time = time;
        _checker = new ConnectionChecker(providers, vault);
        _kindOrder = Enum.GetValues<DatabaseKind>().Where(kind => providers.SupportedKinds.Contains(kind)).ToArray();
        EnvironmentLabels = EnvironmentOrder.Select(kind => Loc.Enum(kind)).ToArray();
        KindLabels = _kindOrder.Select(kind => Loc.Enum(kind)).ToArray();
    }

    /// <summary>Raised when a pasted connection string brought a password; the page copies <see cref="Password"/> into the password box.</summary>
    public event EventHandler? PasswordFilled;

    /// <summary>Raised after a successful save; the page goes back.</summary>
    public event EventHandler? Saved;

    public IReadOnlyList<string> EnvironmentLabels { get; }

    public IReadOnlyList<string> KindLabels { get; }

    [ObservableProperty]
    public partial bool IsNew { get; set; } = true;

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    // Identification
    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string NameError { get; set; } = "";

    [ObservableProperty]
    public partial string Description { get; set; } = "";

    [ObservableProperty]
    public partial string AiInstructions { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction))]
    public partial int EnvironmentIndex { get; set; }

    // Server
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSqlServer), nameof(ShowDatabase), nameof(DataSourcePlaceholder), nameof(ShowCredentials), nameof(ShowWalletSwitch), nameof(ShowWalletWarning), nameof(ShowSaveFullAddress), nameof(ShowCopiedFrom), nameof(ShowWalletBlockedHint))]
    public partial int KindIndex { get; set; }

    [ObservableProperty]
    public partial string DataSource { get; set; } = "";

    /// <summary>Alias the full address was copied from; empty when DataSource was not copied from a tnsnames.ora.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSaveFullAddress), nameof(ShowCopiedFrom), nameof(CopiedFromText), nameof(ShowWalletBlockedHint))]
    public partial string TnsAlias { get; set; } = "";

    /// <summary>True when DataSource is a bare alias that a tnsnames.ora defines (looked up shortly after typing).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSaveFullAddress), nameof(ShowWalletBlockedHint))]
    public partial bool AliasFound { get; set; }

    [ObservableProperty]
    public partial string DataSourceError { get; set; } = "";

    [ObservableProperty]
    public partial string Database { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentials))]
    public partial bool UseWindowsAuthentication { get; set; }

    /// <summary>Oracle only: the credential comes from the Oracle wallet, so no user or password is kept here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentials), nameof(ShowWalletWarning), nameof(CanSaveFullAddress), nameof(ShowWalletBlockedHint))]
    public partial bool UseWallet { get; set; }

    [ObservableProperty]
    public partial string Username { get; set; } = "";

    [ObservableProperty]
    public partial string UsernameError { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSavedPassword), nameof(ShowPasswordEditor))]
    public partial bool HasSavedPassword { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSavedPassword), nameof(ShowPasswordEditor))]
    public partial bool IsChangingPassword { get; set; }

    /// <summary>Typed password, held only until save or check. Never displayed back.</summary>
    public string Password { get; set; } = "";

    /// <summary>User for statements that change data. Empty: the main user runs everything.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWritePassword))]
    public partial string WriteUsername { get; set; } = "";

    [ObservableProperty]
    public partial string WritePasswordError { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSavedWritePassword), nameof(ShowWritePasswordEditor))]
    public partial bool HasSavedWritePassword { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSavedWritePassword), nameof(ShowWritePasswordEditor))]
    public partial bool IsChangingWritePassword { get; set; }

    /// <summary>Typed password of the user for writes, held only until save or check. Never displayed back.</summary>
    public string WritePassword { get; set; } = "";

    // Rules
    [ObservableProperty]
    public partial double RowLimit { get; set; } = 500;

    [ObservableProperty]
    public partial double TimeoutValue { get; set; } = 30;

    [ObservableProperty]
    public partial double RateLimitValue { get; set; } = 30;

    [ObservableProperty]
    public partial double AffectedLimit { get; set; } = 100;

    [ObservableProperty]
    public partial bool RequireApprovalForReads { get; set; }

    [ObservableProperty]
    public partial bool AssistantAllowed { get; set; }

    [ObservableProperty]
    public partial string AllowedSchemasText { get; set; } = "";

    [ObservableProperty]
    public partial string BlockedTablesText { get; set; } = "";

    [ObservableProperty]
    public partial string MaskedColumnsText { get; set; } = "";

    [ObservableProperty]
    public partial bool MaskCpf { get; set; }

    [ObservableProperty]
    public partial bool MaskCnpj { get; set; }

    [ObservableProperty]
    public partial bool MaskEmail { get; set; }

    [ObservableProperty]
    public partial bool MaskPhone { get; set; }

    // Results of the checks and of the save
    [ObservableProperty]
    public partial bool HasResult { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity ResultSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string ResultText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool IsSqlServer => SelectedKind == DatabaseKind.SqlServer;

    /// <summary>Wallet, tnsnames aliases and descriptors exist only for Oracle.</summary>
    private bool IsOracle => SelectedKind == DatabaseKind.Oracle;

    /// <summary>SQL Server, PostgreSQL and MySQL name the database in a field of its own.</summary>
    public bool ShowDatabase => SelectedKind is DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql;

    private DatabaseKind? SelectedKind => KindIndex >= 0 && KindIndex < _kindOrder.Length ? _kindOrder[KindIndex] : null;

    public bool IsProduction => EnvironmentOrder[EnvironmentIndex] == EnvironmentKind.Production;

    /// <summary>Username and password are hidden for SQL Server with Windows authentication and for an Oracle wallet.</summary>
    public bool ShowCredentials => !(IsSqlServer && UseWindowsAuthentication) && !WalletInUse;

    public bool ShowWalletSwitch => IsOracle;

    public bool ShowWalletWarning => WalletInUse;

    private bool WalletInUse => IsOracle && UseWallet;

    public bool ShowSaveFullAddress => IsOracle && TnsAlias.Length == 0 && AliasFound;

    /// <summary>The wallet is found through the alias, so the full address cannot replace it.</summary>
    public bool CanSaveFullAddress => !UseWallet;

    public bool ShowWalletBlockedHint => ShowSaveFullAddress && UseWallet;

    public bool ShowCopiedFrom => IsOracle && TnsAlias.Length > 0;

    public string CopiedFromText => Loc.Format("Connections", "TnsCopiedFrom", TnsAlias);

    public bool ShowSavedPassword => HasSavedPassword && !IsChangingPassword;

    public bool ShowPasswordEditor => !HasSavedPassword || IsChangingPassword;

    /// <summary>The password of the user for writes is asked only once that user is typed.</summary>
    public bool ShowWritePassword => WriteUsername.Trim().Length > 0;

    public bool ShowSavedWritePassword => HasSavedWritePassword && !IsChangingWritePassword;

    public bool ShowWritePasswordEditor => !HasSavedWritePassword || IsChangingWritePassword;

    public string DataSourcePlaceholder => Loc.Get(
        "Connections",
        SelectedKind switch
        {
            DatabaseKind.SqlServer => "DataSourcePlaceholderSqlServer",
            DatabaseKind.PostgreSql => "DataSourcePlaceholderPostgreSql",
            DatabaseKind.MySql => "DataSourcePlaceholderMySql",
            _ => "DataSourcePlaceholderOracle",
        });

    /// <summary>Loads the editor for an existing connection, or an empty form for a new one.</summary>
    public void Load(Guid? id)
    {
        _loading = true;
        try
        {
            var profile = id is null ? null : _connections.GetById(id.Value);
            _existing = profile;
            _id = profile?.Id ?? Guid.NewGuid();
            IsNew = profile is null;
            Title = profile is null
                ? Loc.Get("Connections", "EditorTitleNew")
                : Loc.Format("Connections", "EditorTitleEdit", profile.Name);

            Name = profile?.Name ?? "";
            Description = profile?.Description ?? "";
            AiInstructions = profile?.AiInstructions ?? "";
            EnvironmentIndex = Array.IndexOf(EnvironmentOrder, profile?.Environment ?? EnvironmentKind.Development);
            KindIndex = Math.Max(0, Array.IndexOf(_kindOrder, profile?.Kind ?? DatabaseKind.Oracle));
            DataSource = profile?.DataSource ?? "";
            Database = profile?.Database ?? "";
            UseWindowsAuthentication = profile?.UseWindowsAuthentication ?? false;
            UseWallet = profile?.UseWallet ?? false;
            TnsAlias = profile?.TnsAlias ?? "";
            _extraOptions = profile?.ExtraOptions ?? "";
            Username = profile?.Username ?? "";
            HasSavedPassword = profile?.EncryptedPassword is not null;
            IsChangingPassword = !HasSavedPassword;
            Password = "";
            WriteUsername = profile?.WriteUsername ?? "";
            HasSavedWritePassword = profile?.EncryptedWritePassword is not null;
            IsChangingWritePassword = !HasSavedWritePassword;
            WritePassword = "";

            var rules = profile?.Rules ?? ConnectionRules.DefaultsFor(EnvironmentOrder[EnvironmentIndex]);
            RowLimit = rules.MaxRows;
            TimeoutValue = rules.TimeoutSeconds;
            RateLimitValue = rules.MaxRequestsPerMinute;
            AffectedLimit = rules.MaxAffectedRows;
            RequireApprovalForReads = rules.RequireApprovalForReads;
            AssistantAllowed = profile?.AllowsAssistant() ?? ConnectionProfile.AssistantDefaultFor(EnvironmentOrder[EnvironmentIndex]);
            AllowedSchemasText = string.Join(LineBreak, rules.AllowedSchemas);
            BlockedTablesText = string.Join(LineBreak, rules.BlockedTables);
            MaskedColumnsText = string.Join(LineBreak, rules.MaskedColumnPatterns);
            MaskCpf = rules.MaskedValueKinds.HasFlag(SensitiveValueKind.Cpf);
            MaskCnpj = rules.MaskedValueKinds.HasFlag(SensitiveValueKind.Cnpj);
            MaskEmail = rules.MaskedValueKinds.HasFlag(SensitiveValueKind.Email);
            MaskPhone = rules.MaskedValueKinds.HasFlag(SensitiveValueKind.Phone);

            NameError = "";
            DataSourceError = "";
            UsernameError = "";
            WritePasswordError = "";
            HasResult = false;
        }
        finally
        {
            _loading = false;
        }

        UpdateAliasFound();
    }

    partial void OnDataSourceChanged(string value)
    {
        if (!_loading)
        {
            UpdateAliasFound();
        }
    }

    partial void OnKindIndexChanged(int value)
    {
        if (!_loading)
        {
            UpdateAliasFound();
        }
    }

    /// <summary>Looks the typed alias up in the tnsnames.ora files, off the UI thread and after a short pause.</summary>
    private void UpdateAliasFound()
    {
        _aliasLookup?.Cancel();
        var source = DataSource.Trim();
        if (!IsOracle || TnsAlias.Length > 0 || !TnsCatalog.IsAlias(source))
        {
            AliasFound = false;
            return;
        }

        var cancellation = _aliasLookup = new CancellationTokenSource();
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, cancellation.Token);
                var found = TnsCatalog.Find(source) is not null;
                void Apply()
                {
                    if (!cancellation.IsCancellationRequested)
                    {
                        AliasFound = found;
                    }
                }

                if (dispatcher is null)
                {
                    Apply();
                }
                else
                {
                    dispatcher.TryEnqueue(Apply);
                }
            }
            catch (OperationCanceledException)
            {
                // A newer keystroke replaced this lookup.
            }
        });
    }

    [RelayCommand]
    private void SaveFullAddress()
    {
        if (TnsCatalog.Find(DataSource.Trim()) is not { } entry)
        {
            AliasFound = false;
            ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "TnsAliasGone"));
            return;
        }

        TnsAlias = entry.Alias;
        DataSource = entry.Descriptor;
        ShowResult(InfoBarSeverity.Success, Loc.Get("Connections", "TnsFullAddressSaved"));
    }

    [RelayCommand]
    private void RefreshFromTns()
    {
        if (TnsCatalog.Find(TnsAlias) is not { } entry)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Format("Connections", "TnsAliasGoneNamed", TnsAlias));
            return;
        }

        if (TnsCatalog.NormalizeDescriptor(DataSource) == entry.Descriptor)
        {
            ShowResult(InfoBarSeverity.Informational, Loc.Get("Connections", "TnsUpToDate"));
            return;
        }

        DataSource = entry.Descriptor;
        ShowResult(InfoBarSeverity.Success, Loc.Get("Connections", "TnsUpdated"));
    }

    [RelayCommand]
    private void BackToAlias()
    {
        var alias = TnsAlias;
        TnsAlias = "";
        DataSource = alias;
        HasResult = false;
    }

    /// <summary>
    /// Fills the form from a pasted connection string. A password in it goes straight to the password box
    /// (<see cref="PasswordFilled"/>); the text itself is never kept or shown. False when it is not recognised.
    /// </summary>
    public bool ApplyConnectionString(string? text)
    {
        var parsed = ConnectionStringParser.Parse(text);
        var index = parsed is null ? -1 : Array.IndexOf(_kindOrder, parsed.Kind);
        if (parsed is null || index < 0)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "PasteUnrecognized"));
            return false;
        }

        KindIndex = index;
        TnsAlias = "";
        DataSource = parsed.DataSource;
        Database = parsed.Database ?? "";
        UseWindowsAuthentication = parsed.UseWindowsAuthentication;
        UseWallet = parsed.UseWallet;
        if (parsed.Username is not null)
        {
            Username = parsed.Username;
        }
        else if (parsed.UseWallet || parsed.UseWindowsAuthentication)
        {
            Username = "";
        }

        _extraOptions = parsed.ExtraOptions;
        DataSourceError = "";
        UsernameError = "";
        var message = Loc.Get("Connections", "PasteApplied");
        if (parsed.Password is not null)
        {
            Password = parsed.Password;
            IsChangingPassword = true;
            PasswordFilled?.Invoke(this, EventArgs.Empty);
            message += " " + Loc.Get("Connections", "PastePasswordFilled");
        }

        if (parsed.IgnoredOptions.Count > 0)
        {
            message += " " + Loc.Format("Connections", "PasteIgnored", parsed.IgnoredOptions.Count);
        }

        ShowResult(InfoBarSeverity.Success, message);
        return true;
    }

    /// <summary>
    /// Choosing Produção on a new connection turns on the approval for reads (PLAN section 7). The assistant always
    /// goes to the default of the new environment, so it never stays allowed by accident when a connection moves.
    /// </summary>
    partial void OnEnvironmentIndexChanged(int value)
    {
        if (!_loading)
        {
            AssistantAllowed = ConnectionProfile.AssistantDefaultFor(EnvironmentOrder[value]);
        }

        if (!_loading && IsNew && EnvironmentOrder[value] == EnvironmentKind.Production)
        {
            RequireApprovalForReads = true;
            MaskCpf = true;
            MaskCnpj = true;
            MaskEmail = true;
            MaskPhone = true;
        }
    }

    [RelayCommand]
    private void StartChangingPassword()
    {
        Password = "";
        IsChangingPassword = true;
    }

    [RelayCommand]
    private void StartChangingWritePassword()
    {
        WritePassword = "";
        IsChangingWritePassword = true;
    }

    [RelayCommand]
    private void RestoreDefaultMaskedColumns() =>
        MaskedColumnsText = string.Join(LineBreak, ConnectionRules.DefaultMaskedColumnPatterns);

    private bool CanCheck() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task TestConnectionAsync()
    {
        if (!ValidateForCheck())
        {
            return;
        }

        // "Testar conexão" checks the main user only.
        var profile = BuildProfile(_existing?.EncryptedPassword, null);
        IsBusy = true;
        try
        {
            var password = _checker.ResolvePassword(profile, Password);
            var outcome = await _checker.TestAsync(profile, password);
            if (outcome.Error is null)
            {
                ShowResult(InfoBarSeverity.Success, Loc.Format("Connections", "TestOk", outcome.Value));
            }
            else
            {
                ShowResult(InfoBarSeverity.Error, outcome.TimedOut ? outcome.Error : Loc.Format("Connections", "TestFailed", outcome.Error));
            }
        }
        catch (CryptographicException)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Format("Connections", "TestFailed", Loc.Get("Connections", "SavedPasswordUnreadable")));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>The main user and, when one is typed, the user for writes (warns when the main user can write).</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckPrivilegesAsync()
    {
        var valid = ValidateForCheck();
        if (!ValidateWriteUser() || !valid)
        {
            return;
        }

        var profile = BuildProfile(_existing?.EncryptedPassword, _existing?.EncryptedWritePassword);
        IsBusy = true;
        try
        {
            var (main, write) = await _checker.PrivilegesOfUsersAsync(profile, Password, WritePassword);
            var (severity, text) = PrivilegeSummary.Describe(main, write);
            ShowResult(severity, text);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Save()
    {
        if (!ValidateForSave())
        {
            return;
        }

        byte[]? encrypted = _existing?.EncryptedPassword;
        if ((IsSqlServer && UseWindowsAuthentication) || WalletInUse)
        {
            encrypted = null;
        }
        else if (!string.IsNullOrEmpty(Password))
        {
            encrypted = _vault.Encrypt(Password);
        }

        // The user for writes always logs in with user and password, whatever the main user does.
        byte[]? encryptedWrite = _existing?.EncryptedWritePassword;
        if (!ShowWritePassword)
        {
            encryptedWrite = null;
        }
        else if (!string.IsNullOrEmpty(WritePassword))
        {
            encryptedWrite = _vault.Encrypt(WritePassword);
        }

        var profile = BuildProfile(encrypted, encryptedWrite);
        try
        {
            _connections.Save(profile);
        }
        catch (InvalidOperationException)
        {
            NameError = Loc.Get("Connections", "NameDuplicate");
            return;
        }
        catch (Exception ex)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Format("Connections", "SaveFailed", ex.Message));
            return;
        }

        _events.Add(IsNew ? AppEventType.ConnectionCreated : AppEventType.ConnectionUpdated, profile.Name);
        Password = "";
        WritePassword = "";
        Saved?.Invoke(this, EventArgs.Empty);
    }

    private SensitiveValueKind ValueKinds() =>
        (MaskCpf ? SensitiveValueKind.Cpf : SensitiveValueKind.None)
        | (MaskCnpj ? SensitiveValueKind.Cnpj : SensitiveValueKind.None)
        | (MaskEmail ? SensitiveValueKind.Email : SensitiveValueKind.None)
        | (MaskPhone ? SensitiveValueKind.Phone : SensitiveValueKind.None);

    private ConnectionProfile BuildProfile(byte[]? encryptedPassword, byte[]? encryptedWritePassword)
    {
        var writeUsername = NullIfBlank(WriteUsername);
        var now = _time.GetUtcNow();
        var environment = EnvironmentOrder[EnvironmentIndex];
        var windowsAuthentication = IsSqlServer && UseWindowsAuthentication;
        var rules = (_existing?.Rules ?? ConnectionRules.DefaultsFor(environment)) with
        {
            MaxRows = ClampToInt(RowLimit, 1, 100_000),
            TimeoutSeconds = ClampToInt(TimeoutValue, 1, 3600),
            MaxRequestsPerMinute = ClampToInt(RateLimitValue, 1, 1000),
            MaxAffectedRows = ClampToInt(AffectedLimit, 0, 1_000_000),
            RequireApprovalForReads = RequireApprovalForReads,
            AllowedSchemas = Lines(AllowedSchemasText),
            BlockedTables = Lines(BlockedTablesText),
            MaskedColumnPatterns = Lines(MaskedColumnsText),
            MaskedValueKinds = ValueKinds(),
        };

        return new ConnectionProfile
        {
            Id = _id,
            Name = Name.Trim(),
            Description = Description.Trim(),
            AiInstructions = AiInstructions.Trim(),
            Kind = _kindOrder[KindIndex],
            Environment = environment,
            DataSource = DataSource.Trim(),
            Database = ShowDatabase ? NullIfBlank(Database) : null,
            Username = windowsAuthentication || WalletInUse ? null : NullIfBlank(Username),
            UseWindowsAuthentication = windowsAuthentication,
            UseWallet = WalletInUse,
            EncryptedPassword = encryptedPassword,

            TnsAlias = !IsOracle || TnsAlias.Length == 0 ? null : TnsAlias,
            ExtraOptions = _extraOptions,

            WriteUsername = writeUsername,
            EncryptedWritePassword = writeUsername is null ? null : encryptedWritePassword,
            IsEnabled = _existing?.IsEnabled ?? false,
            EnabledUntil = _existing?.EnabledUntil,
            LastUsedAt = _existing?.LastUsedAt,
            AssistantAllowed = AssistantAllowed,
            Rules = rules,
            Permissions = _existing?.Permissions ?? PermissionSet.ReadOnly,
            CreatedAt = _existing?.CreatedAt ?? now,
            UpdatedAt = now,
        };
    }

    private bool ValidateForSave()
    {
        var valid = ValidateForCheck();
        valid = ValidateWriteUser() && valid;
        var name = Name.Trim();
        if (name.Length == 0)
        {
            NameError = Loc.Get("Connections", "NameRequired");
            valid = false;
        }
        else
        {
            var other = _connections.GetByName(name);
            if (other is not null && other.Id != _id)
            {
                NameError = Loc.Get("Connections", "NameDuplicate");
                valid = false;
            }
            else
            {
                NameError = "";
            }
        }

        return valid;
    }

    private bool ValidateForCheck()
    {
        var valid = true;
        if (DataSource.Trim().Length == 0)
        {
            DataSourceError = Loc.Get("Connections", "DataSourceRequired");
            valid = false;
        }
        else
        {
            DataSourceError = "";
        }

        if (WalletInUse && valid && OracleProvider.FindTnsFolder(DataSource) is null)
        {
            DataSourceError = Loc.Get("Connections", "WalletAliasRequired");
            valid = false;
        }

        var needsUsername = ShowCredentials;
        if (needsUsername && Username.Trim().Length == 0)
        {
            UsernameError = Loc.Get("Connections", "UsernameRequired");
            valid = false;
        }
        else
        {
            UsernameError = "";
        }

        return valid;
    }

    /// <summary>A user for writes needs its password: typed now or saved before.</summary>
    private bool ValidateWriteUser()
    {
        if (ShowWritePassword && !HasSavedWritePassword && WritePassword.Length == 0)
        {
            WritePasswordError = Loc.Get("Connections", "WritePasswordRequired");
            return false;
        }

        WritePasswordError = "";
        return true;
    }

    private void ShowResult(InfoBarSeverity severity, string text)
    {
        ResultSeverity = severity;
        ResultText = text;
        HasResult = true;
    }

    private static int ClampToInt(double value, int min, int max) =>
        double.IsNaN(value) ? min : (int)Math.Clamp(Math.Round(value), min, max);

    private static IReadOnlyList<string> Lines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
