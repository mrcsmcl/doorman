using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Doorman.Core;

namespace Doorman.Security;

/// <summary>
/// Writes and reads the full backup file ("doorman-backup", version 1; see docs/PLAN.md section 19). Unlike the
/// ".doorman" connections file, nothing but the header is readable: the whole body (connections with their passwords,
/// AI clients with token hashes and permissions, saved queries, settings, assistant key) is one AES-256-GCM blob under a key derived
/// from the file password with PBKDF2-SHA256, so no part of it can be edited without the password. Same derivation
/// and cipher as <see cref="ConnectionPackageService"/>. Stateless, hence thread-safe.
/// </summary>
/// <remarks>
/// Error contract: <see cref="ArgumentException"/> for a file password shorter than 8 characters on create;
/// <see cref="PackagePasswordException"/> when the password is wrong (also when the header's protection block was
/// altered, which cannot be told apart); <see cref="InvalidDataException"/> for anything else: not JSON, not a backup
/// (including a ".doorman" connections file), newer or unknown version, too large, or a body that fails authentication
/// (the file was changed after it was written).
/// </remarks>
public sealed class BackupService : IBackupService
{
    internal const string FormatName = "doorman-backup";
    internal const int FormatVersion = 1;
    internal const string KdfName = "PBKDF2-SHA256";
    internal const string CheckText = "doorman-backup";

    private const int MinimumPasswordLength = 8;
    private const int MaximumIterations = 10_000_000;
    private const int MaximumFileBytes = 64 * 1024 * 1024;
    private const int MaximumItems = 10_000;

    /// <summary>Kinds this version can restore: the ones with a registered provider.</summary>
    private static readonly DatabaseKind[] RestorableKinds =
        [DatabaseKind.Oracle, DatabaseKind.SqlServer, DatabaseKind.PostgreSql, DatabaseKind.MySql];

    private static readonly byte[] CheckBytes = Encoding.UTF8.GetBytes(CheckText);

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// The body is the Core records themselves, so a new property travels without touching this class. Three things
    /// stay out: the vault-encrypted blobs (useless under another key; the plain passwords travel instead) and the
    /// client configuration files (they belong to the machine).
    /// </summary>
    private static readonly JsonSerializerOptions BodyOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                type =>
                {
                    if (type.Type == typeof(ConnectionProfile))
                    {
                        Remove(type, nameof(ConnectionProfile.EncryptedPassword), nameof(ConnectionProfile.EncryptedWritePassword));
                    }
                    else if (type.Type == typeof(AiClient))
                    {
                        Remove(type, nameof(AiClient.ConfigTargets));
                    }
                    else if (type.Type == typeof(PermissionSet))
                    {
                        Remove(type, nameof(PermissionSet.Allowed));
                    }
                },
            },
        },
    };

    private readonly int _iterations;

    /// <param name="iterations">PBKDF2 iterations for new files (docs/PLAN.md: 600,000).</param>
    public BackupService(int iterations = 600_000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaximumIterations);
        _iterations = iterations;
    }

    /// <inheritdoc />
    public string Create(FullBackup backup, string filePassword)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(filePassword);
        if (filePassword.Length < MinimumPasswordLength)
        {
            throw new ArgumentException(
                $"The file password must have at least {MinimumPasswordLength} characters.", nameof(filePassword));
        }

        var body = new BackupBody
        {
            CreatedAt = backup.CreatedAt,
            Connections = backup.Connections.ToList(),
            Clients = backup.Clients.ToList(),
            SavedQueries = backup.SavedQueries.ToList(),
            Settings = backup.Settings,
            AssistantKey = backup.AssistantKey,
        };
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(body, BodyOptions);
        byte[] salt = RandomNumberGenerator.GetBytes(PackageCrypto.SaltSize);
        byte[] key = PackageCrypto.DeriveKey(filePassword, salt, _iterations);
        try
        {
            var file = new BackupFileDto
            {
                Format = FormatName,
                Version = FormatVersion,
                Protection = new BackupProtectionDto
                {
                    Kdf = KdfName,
                    Iterations = _iterations,
                    Salt = Convert.ToBase64String(salt),
                    Check = Convert.ToBase64String(PackageCrypto.Seal(key, CheckBytes)),
                },
                Data = Convert.ToBase64String(PackageCrypto.Seal(key, plain)),
            };
            return JsonSerializer.Serialize(file, FileOptions);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <inheritdoc />
    public FullBackup Read(string content, string filePassword)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(filePassword);

        BackupFileDto file = ParseHeader(content);
        BackupProtectionDto protection = file.Protection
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
        byte[] data = DecodeBase64(file.Data, "data");

        byte[] key = PackageCrypto.DeriveKey(filePassword, salt, iterations);
        byte[] plain = [];
        try
        {
            VerifyFileKey(key, check);

            // The key is right, so a failure here means the data was changed or cut.
            try
            {
                plain = PackageCrypto.Open(key, data);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidDataException("The backup data is damaged or was changed.", ex);
            }

            return MapBody(Deserialize(plain));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static void Remove(JsonTypeInfo type, params string[] propertyNames)
    {
        for (int i = type.Properties.Count - 1; i >= 0; i--)
        {
            if (propertyNames.Any(name => string.Equals(name, type.Properties[i].Name, StringComparison.OrdinalIgnoreCase)))
            {
                type.Properties.RemoveAt(i);
            }
        }
    }

    private static BackupFileDto ParseHeader(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaximumFileBytes)
        {
            throw new InvalidDataException("The file is larger than 64 MB.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The file is not valid JSON.");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out JsonElement format)
                || format.ValueKind != JsonValueKind.String
                || format.GetString() != FormatName)
            {
                throw new InvalidDataException("This is not a Doorman backup file.");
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

            try
            {
                return JsonSerializer.Deserialize<BackupFileDto>(root, FileOptions)
                    ?? throw new InvalidDataException("The file has no content.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"The file structure is invalid: {ex.Message}", ex);
            }
        }
    }

    private static BackupBody Deserialize(byte[] plain)
    {
        try
        {
            return JsonSerializer.Deserialize<BackupBody>(plain, BodyOptions)
                ?? throw new InvalidDataException("The backup has no content.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The backup content is invalid: {ex.Message}", ex);
        }
    }

    private static FullBackup MapBody(BackupBody body)
    {
        List<ConnectionPackageItem> connections = body.Connections ?? [];
        List<AiClient> clients = body.Clients ?? [];
        List<SavedQuery> queries = body.SavedQueries ?? [];
        if (connections.Count > MaximumItems || clients.Count > MaximumItems || queries.Count > MaximumItems)
        {
            throw new InvalidDataException($"The backup has more than {MaximumItems} items of one kind.");
        }

        var connectionIds = new HashSet<Guid>();
        var connectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < connections.Count; i++)
        {
            ConnectionProfile profile = connections[i]?.Profile
                ?? throw new InvalidDataException($"Connection {i + 1} is empty.");
            if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.DataSource))
            {
                throw new InvalidDataException($"Connection {i + 1} has no name or data source.");
            }

            if (!RestorableKinds.Contains(profile.Kind))
            {
                throw new InvalidDataException(
                    $"Connection {i + 1} uses {profile.Kind}, which this version of Doorman does not support yet.");
            }

            if (!connectionIds.Add(profile.Id) || !connectionNames.Add(profile.Name))
            {
                throw new InvalidDataException($"Connection {i + 1} repeats an id or a name.");
            }
        }

        var clientIds = new HashSet<Guid>();
        foreach (AiClient client in clients)
        {
            if (client is null || string.IsNullOrWhiteSpace(client.Name) || client.TokenHash is not { Length: > 0 }
                || !clientIds.Add(client.Id))
            {
                throw new InvalidDataException("An AI client in the backup is invalid or repeated.");
            }
        }

        var queryIds = new HashSet<Guid>();
        var queryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SavedQuery query in queries)
        {
            if (query is null || string.IsNullOrWhiteSpace(query.Name) || !queryIds.Add(query.Id) || !queryNames.Add(query.Name))
            {
                throw new InvalidDataException("A saved query in the backup is invalid or repeated.");
            }
        }

        DateTimeOffset createdAt = body.CreatedAt == default
            ? DateTimeOffset.UtcNow.ToUniversalTime()
            : body.CreatedAt.ToUniversalTime();
        return new FullBackup(connections, clients, queries, body.Settings ?? new AppSettings(), createdAt)
        {
            AssistantKey = body.AssistantKey is { Origin.Length: > 0, Key.Length: > 0 } key ? key : null,
        };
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

    /// <summary>Root object of the file: everything but <see cref="Data"/> is readable.</summary>
    private sealed class BackupFileDto
    {
        public string Format { get; set; } = "";
        public int Version { get; set; }
        public BackupProtectionDto? Protection { get; set; }

        /// <summary>Base64 of the AES-GCM blob that holds <see cref="BackupBody"/>.</summary>
        public string? Data { get; set; }
    }

    private sealed class BackupProtectionDto
    {
        public string? Kdf { get; set; }
        public int? Iterations { get; set; }
        public string? Salt { get; set; }
        public string? Check { get; set; }
    }

    /// <summary>What is encrypted. Passwords are plain text here, inside the blob.</summary>
    private sealed class BackupBody
    {
        public DateTimeOffset CreatedAt { get; set; }
        public List<ConnectionPackageItem>? Connections { get; set; }
        public List<AiClient>? Clients { get; set; }
        public List<SavedQuery>? SavedQueries { get; set; }
        public AssistantKey? AssistantKey { get; set; }
        public AppSettings? Settings { get; set; }
    }
}
