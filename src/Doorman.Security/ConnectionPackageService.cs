using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Doorman.Core;

namespace Doorman.Security;

/// <summary>
/// Exports and reads ".doorman" files (docs/PLAN.md section 19). Passwords are optional; when included they are
/// re-encrypted under a key derived from a password chosen for the file, never from the vault's master password.
/// Stateless apart from its dependencies, so it is thread-safe.
/// </summary>
/// <remarks>
/// Error contract: <see cref="ArgumentException"/> for an export password shorter than 8 characters;
/// <see cref="PackagePasswordException"/> for a missing or wrong file password (also when the protection check
/// block is damaged, since it cannot be told apart from a wrong password); <see cref="InvalidDataException"/> for
/// anything else that is not a valid package (not JSON, not a Doorman file, other version, too large, too many
/// connections, bad fields, a damaged password blob).
/// </remarks>
public sealed class ConnectionPackageService : IConnectionPackageService
{
    internal const string FormatName = "doorman-connections";
    internal const int FormatVersion = 1;
    internal const string KdfName = "PBKDF2-SHA256";
    internal const string CheckText = "doorman-connections";

    private const int MinimumPasswordLength = 8;
    private const int MaximumIterations = 10_000_000;
    private const int MaximumFileBytes = 5 * 1024 * 1024;
    private const int MaximumConnections = 1000;

    /// <summary>
    /// Kinds this version can import: the ones with a registered provider. Files with other kinds are refused with
    /// a clear message instead of creating connections that no screen can edit or run.
    /// </summary>
    private static readonly DatabaseKind[] ImportableKinds =
        [DatabaseKind.Oracle, DatabaseKind.SqlServer, DatabaseKind.PostgreSql, DatabaseKind.MySql];

    private static readonly byte[] CheckBytes = Encoding.UTF8.GetBytes(CheckText);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly IVault _vault;
    private readonly TimeProvider _timeProvider;
    private readonly int _iterations;

    /// <param name="vault">Decrypts stored passwords on export and is not used on read.</param>
    /// <param name="timeProvider">Clock for <c>exportedAt</c> and for new timestamps on import.</param>
    /// <param name="iterations">PBKDF2 iterations for new files (docs/PLAN.md: 600,000).</param>
    public ConnectionPackageService(IVault vault, TimeProvider? timeProvider = null, int iterations = 600_000)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaximumIterations);

        _vault = vault;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _iterations = iterations;
    }

    /// <inheritdoc />
    public string Export(IReadOnlyList<ConnectionProfile> profiles, string? packagePassword)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (packagePassword is not null && packagePassword.Length < MinimumPasswordLength)
        {
            throw new ArgumentException(
                $"The file password must have at least {MinimumPasswordLength} characters.", nameof(packagePassword));
        }

        if (profiles.Count > MaximumConnections)
        {
            throw new ArgumentException(
                $"A file can hold at most {MaximumConnections} connections.", nameof(profiles));
        }

        var file = new PackageFileDto
        {
            Format = FormatName,
            Version = FormatVersion,
            ExportedAt = FormatTimestamp(_timeProvider.GetUtcNow()),
        };

        if (packagePassword is null)
        {
            file.Connections = profiles.Select(profile => ToDto(profile, null, null)).ToList();
        }
        else
        {
            byte[] salt = RandomNumberGenerator.GetBytes(PackageCrypto.SaltSize);
            byte[] key = PackageCrypto.DeriveKey(packagePassword, salt, _iterations);
            try
            {
                file.Protection = new PackageProtectionDto
                {
                    Kdf = KdfName,
                    Iterations = _iterations,
                    Salt = Convert.ToBase64String(salt),
                    Check = Convert.ToBase64String(PackageCrypto.Seal(key, CheckBytes)),
                };
                file.Connections = profiles
                    .Select(profile => ToDto(
                        profile,
                        ProtectPassword(profile.EncryptedPassword, key),
                        ProtectPassword(profile.EncryptedWritePassword, key)))
                    .ToList();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        return JsonSerializer.Serialize(file, WriteOptions);
    }

    /// <inheritdoc />
    public bool RequiresPassword(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        using JsonDocument document = ParseDocument(content);
        return ValidateHeader(document.RootElement);
    }

    /// <inheritdoc />
    public ConnectionPackage Read(string content, string? packagePassword)
    {
        ArgumentNullException.ThrowIfNull(content);
        using JsonDocument document = ParseDocument(content);
        JsonElement root = document.RootElement;
        bool isProtected = ValidateHeader(root);
        PackageBodyDto body = DeserializeBody(root);

        if (body.Connections is null)
        {
            throw new InvalidDataException("The file has no connections list.");
        }

        if (body.Connections.Count > MaximumConnections)
        {
            throw new InvalidDataException($"The file has more than {MaximumConnections} connections.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset exportedAt = ParseExportedAt(body.ExportedAt) ?? now;

        if (!isProtected)
        {
            var plainItems = new List<ConnectionPackageItem>(body.Connections.Count);
            for (int i = 0; i < body.Connections.Count; i++)
            {
                ConnectionDto dto = body.Connections[i];
                if (dto.Password is not null || dto.WritePassword is not null)
                {
                    throw new InvalidDataException(
                        $"Connection {i + 1} has a password, but the file has no password protection.");
                }

                plainItems.Add(new ConnectionPackageItem(MapProfile(dto, i, now), null));
            }

            return new ConnectionPackage(plainItems, false, exportedAt);
        }

        if (packagePassword is null)
        {
            throw new PackagePasswordException();
        }

        PackageProtectionDto protection = body.Protection
            ?? throw new InvalidDataException("The file protection section is missing.");
        if (protection.Kdf != KdfName)
        {
            throw new InvalidDataException("The file uses an unsupported key derivation.");
        }

        if (protection.Iterations is not { } iterations || iterations < 1 || iterations > MaximumIterations)
        {
            throw new InvalidDataException("The file has an invalid iteration count.");
        }

        byte[] salt = DecodeBase64(protection.Salt, "salt");
        if (salt.Length != PackageCrypto.SaltSize)
        {
            throw new InvalidDataException("The file salt has an invalid size.");
        }

        byte[] check = DecodeBase64(protection.Check, "protection check");
        byte[] key = PackageCrypto.DeriveKey(packagePassword, salt, iterations);
        try
        {
            VerifyFileKey(key, check);

            var items = new List<ConnectionPackageItem>(body.Connections.Count);
            for (int i = 0; i < body.Connections.Count; i++)
            {
                ConnectionDto dto = body.Connections[i];
                items.Add(new ConnectionPackageItem(
                    MapProfile(dto, i, now),
                    RecoverPassword(dto.Password, key, i),
                    RecoverPassword(dto.WritePassword, key, i)));
            }

            return new ConnectionPackage(items, true, exportedAt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseExportedAt(string? value) =>
        value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private static JsonDocument ParseDocument(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaximumFileBytes)
        {
            throw new InvalidDataException("The file is larger than 5 MB.");
        }

        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The file is not valid JSON.");
        }
    }

    /// <summary>Checks format and version, and returns whether the file is protected by a password.</summary>
    private static bool ValidateHeader(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("format", out JsonElement format)
            || format.ValueKind != JsonValueKind.String
            || format.GetString() != FormatName)
        {
            throw new InvalidDataException("This is not a Doorman connections file.");
        }

        if (!root.TryGetProperty("version", out JsonElement version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out int versionNumber))
        {
            throw new InvalidDataException("This file has no valid version.");
        }

        if (versionNumber > FormatVersion)
        {
            throw new InvalidDataException("This file was made by a newer version of Doorman.");
        }

        if (versionNumber != FormatVersion)
        {
            throw new InvalidDataException($"This file has an unsupported version ({versionNumber}).");
        }

        if (!root.TryGetProperty("protection", out JsonElement protection) || protection.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        if (protection.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The file protection section is invalid.");
        }

        return true;
    }

    private static PackageBodyDto DeserializeBody(JsonElement root)
    {
        try
        {
            return JsonSerializer.Deserialize<PackageBodyDto>(root, ReadOptions)
                ?? throw new InvalidDataException("The file has no content.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The file structure is invalid: {ex.Message}", ex);
        }
    }

    /// <summary>Throws <see cref="PackagePasswordException"/> unless the key opens the check block to the known text.</summary>
    private static void VerifyFileKey(byte[] key, byte[] check)
    {
        byte[] plain;
        try
        {
            plain = PackageCrypto.Open(key, check);
        }
        catch (CryptographicException)
        {
            throw new PackagePasswordException();
        }

        try
        {
            if (!CryptographicOperations.FixedTimeEquals(plain, CheckBytes))
            {
                throw new PackagePasswordException();
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private string? ProtectPassword(byte[]? encryptedPassword, byte[] key)
    {
        if (encryptedPassword is null)
        {
            return null;
        }

        string plaintext = _vault.Decrypt(encryptedPassword);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            return Convert.ToBase64String(PackageCrypto.Seal(key, plainBytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static string? RecoverPassword(string? encoded, byte[] key, int index)
    {
        if (encoded is null)
        {
            return null;
        }

        byte[] blob = DecodeBase64(encoded, $"password of connection {index + 1}");
        byte[] plain;
        try
        {
            plain = PackageCrypto.Open(key, blob);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException($"The password of connection {index + 1} is damaged.", ex);
        }

        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] DecodeBase64(string? value, string description)
    {
        if (value is null)
        {
            throw new InvalidDataException($"The file has no {description}.");
        }

        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"The {description} in the file is not valid base64.", ex);
        }
    }

    private static ConnectionDto ToDto(ConnectionProfile profile, string? password, string? writePassword) => new()
    {
        Name = profile.Name,
        Description = profile.Description,
        Kind = profile.Kind.ToString(),
        Environment = profile.Environment.ToString(),
        DataSource = profile.DataSource,
        Database = profile.Database,
        Username = profile.Username,
        UseWindowsAuthentication = profile.UseWindowsAuthentication,
        AiInstructions = profile.AiInstructions,
        UseWallet = profile.UseWallet,
        TnsAlias = profile.TnsAlias,
        ExtraOptions = profile.ExtraOptions,
        WriteUsername = profile.WriteUsername,
        AssistantAllowed = profile.AssistantAllowed,
        Rules = ToRulesDto(profile.Rules),
        Permissions = ToPermissionsDto(profile.Permissions),
        Password = password,
        WritePassword = writePassword,
    };

    /// <summary>The rules as written in a file. Shared with the JSON export, so both formats spell them the same way.</summary>
    internal static RulesDto ToRulesDto(ConnectionRules rules) => new()
    {
        MaxRows = rules.MaxRows,
        TimeoutSeconds = rules.TimeoutSeconds,
        MaxRequestsPerMinute = rules.MaxRequestsPerMinute,
        MaxAffectedRows = rules.MaxAffectedRows,
        RequireApprovalForReads = rules.RequireApprovalForReads,
        PreviewWritesBeforeApproval = rules.PreviewWritesBeforeApproval,
        AllowedSchemas = rules.AllowedSchemas.ToList(),
        BlockedTables = rules.BlockedTables.ToList(),
        MaskedColumnPatterns = rules.MaskedColumnPatterns.ToList(),
        MaskedValueKinds = Enum.GetValues<SensitiveValueKind>()
            .Where(kind => kind != SensitiveValueKind.None && rules.MaskedValueKinds.HasFlag(kind))
            .Select(kind => kind.ToString())
            .ToList(),
        MaxEstimatedRows = rules.MaxEstimatedRows,
        EstimateFailureAction = rules.EstimateFailureAction.ToString(),
    };

    /// <summary>The permissions as written in a file, in enum order. Shared with the JSON export.</summary>
    internal static Dictionary<string, PermissionDto?> ToPermissionsDto(PermissionSet permissions) =>
        permissions.Rules
            .OrderBy(entry => entry.Key)
            .ToDictionary(
                entry => entry.Key.ToString(),
                entry => (PermissionDto?)new PermissionDto
                {
                    IsAllowed = entry.Value.IsAllowed,
                    RequiresApproval = entry.Value.RequiresApproval,
                });

    /// <summary>
    /// Builds a new, disabled profile from a file entry. Missing optional values take the defaults. Shared with the
    /// JSON import, so both formats accept the same kinds and values.
    /// </summary>
    internal static ConnectionProfile MapProfile(ConnectionDto dto, int index, DateTimeOffset now)
    {
        string name = RequireText(dto.Name, "name", index);
        string kind = RequireText(dto.Kind, "kind", index);
        string dataSource = RequireText(dto.DataSource, "dataSource", index);

        return new ConnectionProfile
        {
            Id = Guid.NewGuid(),
            Name = name,
            Description = dto.Description ?? "",
            Kind = ParseKind(kind, index),
            Environment = dto.Environment is null
                ? EnvironmentKind.Development
                : ParseEnum<EnvironmentKind>(dto.Environment, "environment", index),
            DataSource = dataSource,
            Database = dto.Database,
            Username = dto.Username,
            UseWindowsAuthentication = dto.UseWindowsAuthentication,
            AiInstructions = dto.AiInstructions ?? "",
            UseWallet = dto.UseWallet ?? false,
            TnsAlias = dto.TnsAlias,
            ExtraOptions = dto.ExtraOptions ?? "",
            WriteUsername = dto.WriteUsername,
            AssistantAllowed = dto.AssistantAllowed,
            EncryptedPassword = null,
            EncryptedWritePassword = null,
            IsEnabled = false,
            EnabledUntil = null,
            LastUsedAt = null,
            Rules = MapRules(dto.Rules, index),
            Permissions = MapPermissions(dto.Permissions),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static string RequireText(string? value, string field, int index)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException($"Connection {index + 1} has no {field}.");
        }

        return value;
    }

    private static T ParseEnum<T>(string value, string field, int index) where T : struct, Enum
    {
        if (!Enum.TryParse(value, ignoreCase: false, out T result) || !Enum.IsDefined(result))
        {
            throw new InvalidDataException($"Connection {index + 1} has an unknown {field} '{value}'.");
        }

        return result;
    }

    /// <summary>Known kinds without a provider yet (and unknown names) are refused with a readable message.</summary>
    private static DatabaseKind ParseKind(string value, int index)
    {
        DatabaseKind kind = ParseEnum<DatabaseKind>(value, "kind", index);
        if (!ImportableKinds.Contains(kind))
        {
            throw new InvalidDataException(
                $"Connection {index + 1} uses the database type '{value}', which this version of Doorman does not support yet.");
        }

        return kind;
    }

    private static SensitiveValueKind MapValueKinds(List<string>? names, SensitiveValueKind fallback)
    {
        if (names is null)
        {
            return fallback;
        }

        SensitiveValueKind kinds = SensitiveValueKind.None;
        foreach (string name in names)
        {
            // Unknown names come from a newer version: ignore them like any unknown field.
            if (name is not null && Enum.TryParse(name, ignoreCase: false, out SensitiveValueKind kind)
                && Enum.IsDefined(kind) && kind != SensitiveValueKind.None)
            {
                kinds |= kind;
            }
        }

        return kinds;
    }

    private static ConnectionRules MapRules(RulesDto? dto, int index)
    {
        ConnectionRules defaults = new();
        if (dto is null)
        {
            return defaults;
        }

        return new ConnectionRules
        {
            MaxRows = NonNegative(dto.MaxRows, defaults.MaxRows, "maxRows", index),
            TimeoutSeconds = NonNegative(dto.TimeoutSeconds, defaults.TimeoutSeconds, "timeoutSeconds", index),
            MaxRequestsPerMinute = NonNegative(dto.MaxRequestsPerMinute, defaults.MaxRequestsPerMinute, "maxRequestsPerMinute", index),
            MaxAffectedRows = NonNegative(dto.MaxAffectedRows, defaults.MaxAffectedRows, "maxAffectedRows", index),
            RequireApprovalForReads = dto.RequireApprovalForReads ?? defaults.RequireApprovalForReads,
            PreviewWritesBeforeApproval = dto.PreviewWritesBeforeApproval ?? defaults.PreviewWritesBeforeApproval,
            AllowedSchemas = TextList(dto.AllowedSchemas, defaults.AllowedSchemas, "allowedSchemas", index),
            BlockedTables = TextList(dto.BlockedTables, defaults.BlockedTables, "blockedTables", index),
            MaskedColumnPatterns = TextList(dto.MaskedColumnPatterns, defaults.MaskedColumnPatterns, "maskedColumnPatterns", index),
            MaskedValueKinds = MapValueKinds(dto.MaskedValueKinds, defaults.MaskedValueKinds),
            MaxEstimatedRows = dto.MaxEstimatedRows is < 0
                ? throw new InvalidDataException($"Connection {index + 1} has a negative maxEstimatedRows.")
                : dto.MaxEstimatedRows ?? defaults.MaxEstimatedRows,
            EstimateFailureAction = dto.EstimateFailureAction is null
                ? defaults.EstimateFailureAction
                : ParseEnum<EstimateFailureAction>(dto.EstimateFailureAction, "estimateFailureAction", index),
        };
    }

    private static int NonNegative(int? value, int fallback, string field, int index)
    {
        if (value is null)
        {
            return fallback;
        }

        if (value < 0)
        {
            throw new InvalidDataException($"Connection {index + 1} has a negative {field}.");
        }

        return value.Value;
    }

    private static IReadOnlyList<string> TextList(List<string>? values, IReadOnlyList<string> fallback, string field, int index)
    {
        if (values is null)
        {
            return fallback;
        }

        if (values.Any(value => value is null))
        {
            throw new InvalidDataException($"Connection {index + 1} has an empty entry in {field}.");
        }

        return values;
    }

    /// <summary>Keeps only known permissions. Missing ones are denied; a missing requiresApproval means true.</summary>
    private static PermissionSet MapPermissions(Dictionary<string, PermissionDto?>? entries)
    {
        if (entries is null)
        {
            return PermissionSet.ReadOnly;
        }

        var rules = new Dictionary<SqlPermission, PermissionRule>();
        foreach (var (key, value) in entries)
        {
            if (value is null || !Enum.TryParse(key, ignoreCase: true, out SqlPermission permission) || !Enum.IsDefined(permission))
            {
                continue;
            }

            rules[permission] = new PermissionRule(value.IsAllowed ?? false, value.RequiresApproval ?? true);
        }

        return new PermissionSet { Rules = rules };
    }
}
