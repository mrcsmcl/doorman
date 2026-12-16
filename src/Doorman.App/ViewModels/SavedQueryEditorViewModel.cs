using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Gateway;
using Doorman.Providers;

namespace Doorman.App.ViewModels;

/// <summary>What the saved-query dialog returns when the user confirms it.</summary>
public sealed record SavedQueryEditorResult(
    string Name,
    string Description,
    Guid ConnectionId,
    string Sql,
    IReadOnlyList<SavedQueryParameter> Parameters,
    bool SkipApproval);

/// <summary>One parameter line of the saved-query dialog.</summary>
public sealed partial class SavedQueryParameterRow : ObservableObject
{
    private readonly SavedQueryEditorViewModel _owner;

    internal SavedQueryParameterRow(SavedQueryEditorViewModel owner, SavedQueryParameter? parameter)
    {
        _owner = owner;
        Name = parameter?.Name ?? "";
        TypeIndex = Array.IndexOf(SavedQueryEditorViewModel.TypeOrder, parameter?.Type ?? SavedQueryParameterType.Text);
        Required = parameter?.Required ?? true;
        DefaultValue = parameter?.DefaultValue ?? "";
    }

    public IReadOnlyList<string> TypeLabels => SavedQueryEditorViewModel.TypeLabels;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial int TypeIndex { get; set; }

    [ObservableProperty]
    public partial bool Required { get; set; }

    [ObservableProperty]
    public partial string DefaultValue { get; set; } = "";

    public SavedQueryParameterType Type => SavedQueryEditorViewModel.TypeOrder[Math.Max(0, TypeIndex)];

    [RelayCommand]
    private void Remove() => _owner.RemoveParameter(this);
}

/// <summary>Form state of the "Nova consulta" and "Editar consulta" dialog.</summary>
public sealed partial class SavedQueryEditorViewModel : ObservableObject
{
    internal static readonly SavedQueryParameterType[] TypeOrder =
    [
        SavedQueryParameterType.Text,
        SavedQueryParameterType.Number,
        SavedQueryParameterType.Date,
    ];

    internal static IReadOnlyList<string> TypeLabels { get; } = TypeOrder.Select(type => Loc.Enum(type)).ToArray();

    private static readonly Regex QueryName = new("^[A-Za-z][A-Za-z0-9_]{0,59}$", RegexOptions.CultureInvariant);

    private static readonly Regex ParameterName = new("^[A-Za-z][A-Za-z0-9_]{0,29}$", RegexOptions.CultureInvariant);

    /// <summary>True when a saved query may declare a parameter of this name.</summary>
    internal static bool IsValidParameterName(string name) => ParameterName.IsMatch(name);

    private readonly IReadOnlyList<ConnectionProfile> _connections;
    private readonly IReadOnlyCollection<string> _takenNames;

    // What the waiver covers: it is switched off as soon as the SQL or the connection stops being this.
    private string _approvedSql = "";
    private int _approvedConnectionIndex = -1;

    public SavedQueryEditorViewModel(
        IReadOnlyList<ConnectionProfile> connections,
        SavedQuery? existing,
        IReadOnlyCollection<string> takenNames)
    {
        _connections = connections;
        _takenNames = takenNames;
        ConnectionNames = connections.Select(profile => profile.Name).ToArray();

        Name = existing?.Name ?? "";
        Description = existing?.Description ?? "";
        ConnectionIndex = existing is null
            ? (connections.Count > 0 ? 0 : -1)
            : connections.ToList().FindIndex(profile => profile.Id == existing.ConnectionId);
        Sql = existing?.Sql ?? "";
        foreach (var parameter in existing?.Parameters ?? [])
        {
            Parameters.Add(new SavedQueryParameterRow(this, parameter));
        }

        // A waiver that no longer matches the stored SQL starts switched off.
        SkipApproval = existing is not null && SavedQueryBinder.SkipsApproval(existing);
    }

    public IReadOnlyList<string> ConnectionNames { get; }

    public ObservableCollection<SavedQueryParameterRow> Parameters { get; } = [];

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Description { get; set; } = "";

    [ObservableProperty]
    public partial int ConnectionIndex { get; set; } = -1;

    [ObservableProperty]
    public partial string Sql { get; set; } = "";

    [ObservableProperty]
    public partial bool SkipApproval { get; set; }

    /// <summary>True after the SQL or the connection changed while approval was skipped: the switch went off.</summary>
    [ObservableProperty]
    public partial bool ApprovalWasReset { get; set; }

    [ObservableProperty]
    public partial string NameError { get; set; } = "";

    [ObservableProperty]
    public partial string ConnectionError { get; set; } = "";

    [ObservableProperty]
    public partial string SqlError { get; set; } = "";

    [ObservableProperty]
    public partial string ParametersError { get; set; } = "";

    partial void OnSqlChanged(string value) => ResetApprovalWhenChanged();

    partial void OnConnectionIndexChanged(int value) => ResetApprovalWhenChanged();

    partial void OnSkipApprovalChanged(bool value)
    {
        if (value)
        {
            _approvedSql = Sql;
            _approvedConnectionIndex = ConnectionIndex;
            ApprovalWasReset = false;
        }
    }

    private void ResetApprovalWhenChanged()
    {
        if (SkipApproval && (Sql != _approvedSql || ConnectionIndex != _approvedConnectionIndex))
        {
            SkipApproval = false;
            ApprovalWasReset = true;
        }
    }

    [RelayCommand]
    private void AddParameter() => Parameters.Add(new SavedQueryParameterRow(this, null));

    internal void RemoveParameter(SavedQueryParameterRow row) => Parameters.Remove(row);

    /// <summary>Checks the form; shows the errors next to the fields and returns false when something is wrong.</summary>
    public bool Validate()
    {
        var name = Name.Trim();
        NameError = name.Length == 0
            ? Loc.Get("SavedQueries", "NameRequired")
            : !QueryName.IsMatch(name)
                ? Loc.Get("SavedQueries", "NameInvalid")
                : _takenNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                    ? Loc.Get("SavedQueries", "NameTaken")
                    : "";

        ConnectionError = ConnectionIndex < 0 ? Loc.Get("SavedQueries", "ConnectionRequired") : "";
        SqlError = Sql.Trim().Length == 0 ? Loc.Get("SavedQueries", "SqlRequired") : "";
        ParametersError = CheckParameters(sqlKnown: SqlError.Length == 0 && ConnectionError.Length == 0);

        return NameError.Length == 0 && ConnectionError.Length == 0 && SqlError.Length == 0 && ParametersError.Length == 0;
    }

    public SavedQueryEditorResult ToResult() => new(
        Name.Trim(),
        Description.Trim(),
        _connections[ConnectionIndex].Id,
        Sql.Trim(),
        Parameters.Select(row => new SavedQueryParameter
        {
            Name = row.Name.Trim(),
            Type = row.Type,
            Required = row.Required,
            DefaultValue = row.DefaultValue.Trim().Length == 0 ? null : row.DefaultValue.Trim(),
        }).ToArray(),
        SkipApproval);

    private string CheckParameters(bool sqlKnown = true)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Parameters)
        {
            var name = row.Name.Trim();
            if (!ParameterName.IsMatch(name))
            {
                return Loc.Format("SavedQueries", "ParameterNameInvalid", name);
            }

            if (!seen.Add(name))
            {
                return Loc.Format("SavedQueries", "ParameterDuplicate", name);
            }

            var text = row.DefaultValue.Trim();
            if (text.Length > 0 && !SavedQueryBinder.IsValidText(row.Type, text))
            {
                return Loc.Format("SavedQueries", "ParameterDefaultInvalid", name);
            }
        }

        if (!sqlKnown)
        {
            return "";
        }

        // A parameter the SQL uses but the list lacks would fail in the database on every run.
        var kind = _connections[ConnectionIndex].Kind;
        var undeclared = SqlParameterScanner.FindReferenced(Sql, kind).Where(name => !seen.Contains(name)).ToArray();
        return undeclared.Length == 0
            ? ""
            : Loc.Format("SavedQueries", "ParametersUndeclared", string.Join(", ", undeclared));
    }
}
