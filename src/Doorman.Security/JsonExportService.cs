using System.Globalization;
using System.Text;
using System.Text.Json;
using Doorman.Core;

namespace Doorman.Security;

/// <summary>What goes into a JSON file besides the connections and their saved queries.</summary>
/// <param name="IncludePasswords">Plain-text passwords. The caller must have re-authenticated the person first.</param>
/// <param name="IncludeClients">AI clients, without token hash or prefix.</param>
/// <param name="IncludeSettings">The app settings.</param>
public sealed record JsonExportOptions(bool IncludePasswords = false, bool IncludeClients = false, bool IncludeSettings = false);

/// <summary>
/// Writes and reads the plain JSON file ("doorman-json", version 1; see docs/PLAN.md section 19), meant to be read by
/// other tools. Nothing in it is encrypted: without passwords there is no <c>password</c> key at all, and with them
/// the passwords are plain text. Connections carry their rules, permissions, AI instructions and saved queries;
/// clients (without token) and settings are optional. Stateless apart from the clock, so it is thread-safe.
/// </summary>
/// <remarks>
/// Reading follows the ".doorman" import: only kinds with a provider, new ids, connections disabled, timestamps set
/// to now. Saved queries come back without their approval (an edited file could otherwise mark any SQL as approved).
/// Error contract: <see cref="ArgumentException"/> for more than 1,000 connections on export;
/// <see cref="InvalidDataException"/> for anything that is not a valid file on read.
/// </remarks>
public sealed class JsonExportService : IJsonExportService
{
    internal const string FormatName = "doorman-json";
    internal const int FormatVersion = 1;

    private const int MaximumFileBytes = 16 * 1024 * 1024;
    private const int MaximumConnections = 1000;
    private const int MaximumItems = 10_000;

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

    private readonly TimeProvider _timeProvider;

    /// <param name="timeProvider">Clock for the timestamps of what is read.</param>
    public JsonExportService(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    /// <remarks>Clients and settings are written as they come in <paramref name="data"/>.</remarks>
    public string Export(FullBackup data, bool includePasswords) =>
        Export(data, new JsonExportOptions(includePasswords, IncludeClients: true, IncludeSettings: true));

    /// <summary>
    /// Builds the file content. Saved queries whose connection is not in <paramref name="data"/> are left out.
    /// Passwords in <paramref name="data"/> are written only with <see cref="JsonExportOptions.IncludePasswords"/>.
    /// </summary>
    public string Export(FullBackup data, JsonExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(options);
        if (data.Connections.Count > MaximumConnections)
        {
            throw new ArgumentException($"A file can hold at most {MaximumConnections} connections.", nameof(data));
        }

        var queries = data.SavedQueries.ToLookup(query => query.ConnectionId);
        var file = new JsonFileDto
        {
            Format = FormatName,
            Version = FormatVersion,
            ExportedAt = data.CreatedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Connections = data.Connections
                .Select(item => (JsonConnectionDto?)ToDto(item, queries[item.Profile.Id], options.IncludePasswords))
                .ToList(),
            Clients = options.IncludeClients ? data.Clients.Select(client => (JsonClientDto?)ToDto(client)).ToList() : null,
            Settings = options.IncludeSettings ? ToDto(data.Settings) : null,
        };

        return JsonSerializer.Serialize(file, WriteOptions);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Profiles have new ids, are disabled and have no encrypted password (the caller encrypts the plain ones with its
    /// vault). Saved queries point to their connection's new id. Clients have no token hash; their allowed connection
    /// ids are moved to the new ids of the connections in the file. Settings missing from the file are the defaults.
    /// </remarks>
    public FullBackup Read(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        JsonFileDto file = Parse(content);
        if (file.Connections is null)
        {
            throw new InvalidDataException("The file has no connections list.");
        }

        if (file.Connections.Count > MaximumConnections)
        {
            throw new InvalidDataException($"The file has more than {MaximumConnections} connections.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        var connections = new List<ConnectionPackageItem>(file.Connections.Count);
        var queries = new List<SavedQuery>();
        var newIds = new Dictionary<Guid, Guid>();
        for (int i = 0; i < file.Connections.Count; i++)
        {
            JsonConnectionDto dto = file.Connections[i] ?? throw new InvalidDataException($"Connection {i + 1} is empty.");
            ConnectionProfile profile = ConnectionPackageService.MapProfile(ToPackageDto(dto), i, now);
            if (dto.Id is { } fileId && !newIds.TryAdd(fileId, profile.Id))
            {
                throw new InvalidDataException($"Connection {i + 1} repeats the id of another connection.");
            }

            connections.Add(new ConnectionPackageItem(profile, dto.Password, dto.WritePassword));
            queries.AddRange(MapQueries(dto.SavedQueries, profile, i, now));
            if (queries.Count > MaximumItems)
            {
                throw new InvalidDataException($"The file has more than {MaximumItems} saved queries.");
            }
        }

        List<AiClient> clients = MapClients(file.Clients, newIds, now);
        AppSettings settings = file.Settings is null ? new AppSettings() : MapSettings(file.Settings);
        DateTimeOffset exportedAt = file.ExportedAt is not null
            && DateTimeOffset.TryParse(file.ExportedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.ToUniversalTime()
                : now;
        return new FullBackup(connections, clients, queries, settings, exportedAt);
    }

    private static JsonFileDto Parse(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaximumFileBytes)
        {
            throw new InvalidDataException("The file is larger than 16 MB.");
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
                throw new InvalidDataException("This is not a Doorman JSON file.");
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
                return JsonSerializer.Deserialize<JsonFileDto>(root, ReadOptions)
                    ?? throw new InvalidDataException("The file has no content.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"The file structure is invalid: {ex.Message}", ex);
            }
        }
    }

    private static JsonConnectionDto ToDto(ConnectionPackageItem item, IEnumerable<SavedQuery> queries, bool includePasswords)
    {
        ConnectionProfile profile = item.Profile;
        return new JsonConnectionDto
        {
            Id = profile.Id,
            Name = profile.Name,
            Description = profile.Description,
            AiInstructions = profile.AiInstructions,
            Kind = profile.Kind.ToString(),
            Environment = profile.Environment.ToString(),
            DataSource = profile.DataSource,
            Database = profile.Database,
            TnsAlias = profile.TnsAlias,
            ExtraOptions = profile.ExtraOptions,
            Username = profile.Username,
            WriteUsername = profile.WriteUsername,
            UseWindowsAuthentication = profile.UseWindowsAuthentication,
            UseWallet = profile.UseWallet,
            AssistantAllowed = profile.AssistantAllowed,
            Rules = ConnectionPackageService.ToRulesDto(profile.Rules),
            Permissions = ConnectionPackageService.ToPermissionsDto(profile.Permissions),
            SavedQueries = queries.OrderBy(query => query.Name, StringComparer.OrdinalIgnoreCase)
                .Select(query => (JsonSavedQueryDto?)new JsonSavedQueryDto
                {
                    Name = query.Name,
                    Description = query.Description,
                    Sql = query.Sql,
                    Parameters = query.Parameters
                        .Select(parameter => (JsonQueryParameterDto?)new JsonQueryParameterDto
                        {
                            Name = parameter.Name,
                            Type = parameter.Type.ToString(),
                            Required = parameter.Required,
                            DefaultValue = parameter.DefaultValue,
                        })
                        .ToList(),
                })
                .ToList(),
            Password = includePasswords ? item.Password : null,
            WritePassword = includePasswords ? item.WritePassword : null,
        };
    }

    private static JsonClientDto ToDto(AiClient client) => new()
    {
        Name = client.Name,
        Kind = client.Kind.ToString(),
        IsEnabled = client.IsEnabled,
        ReadOnly = client.ReadOnly,
        AllowedConnectionIds = client.AllowedConnectionIds.ToList(),
        CreatedAt = client.CreatedAt,
        LastSeenAt = client.LastSeenAt,
    };

    private static JsonSettingsDto ToDto(AppSettings settings) => new()
    {
        Port = settings.Port,
        StartServerWithApp = settings.StartServerWithApp,
        RequireClientToken = settings.RequireClientToken,
        AutoLockMinutes = settings.AutoLockMinutes,
        LockWithWindows = settings.LockWithWindows,
        HistoryRetentionDays = settings.HistoryRetentionDays,
        ApprovalTimeoutSeconds = settings.ApprovalTimeoutSeconds,
        Theme = settings.Theme.ToString(),
        StartWithWindows = settings.StartWithWindows,
        StartMinimized = settings.StartMinimized,
        CloseToTray = settings.CloseToTray,
        CheckForUpdates = settings.CheckForUpdates,
        NotifyBlockedRequests = settings.NotifyBlockedRequests,
        AutoBackupEnabled = settings.AutoBackupEnabled,
        AutoBackupFolder = settings.AutoBackupFolder,
        AutoBackupKeep = settings.AutoBackupKeep,
        LastAutoBackupAt = settings.LastAutoBackupAt,
        GrantMinutes = settings.GrantMinutes,
        Language = settings.Language.ToString(),
        ConsoleMaxRows = settings.ConsoleMaxRows,
        ConsoleTimeoutSeconds = settings.ConsoleTimeoutSeconds,
        AssistantEnabled = settings.AssistantEnabled,
        AssistantProvider = settings.AssistantProvider.ToString(),
        AssistantAddress = settings.AssistantAddress,
        AssistantModel = settings.AssistantModel,
        AssistantFastModel = settings.AssistantFastModel,
        AssistantDailyLimit = settings.AssistantDailyLimit,
        AssistantSendSamples = settings.AssistantSendSamples,
    };

    /// <summary>The same entry in the ".doorman" shape, so both imports share one validation.</summary>
    private static ConnectionDto ToPackageDto(JsonConnectionDto dto) => new()
    {
        Name = dto.Name,
        Description = dto.Description,
        Kind = dto.Kind,
        Environment = dto.Environment,
        DataSource = dto.DataSource,
        Database = dto.Database,
        Username = dto.Username,
        UseWindowsAuthentication = dto.UseWindowsAuthentication ?? false,
        AiInstructions = dto.AiInstructions,
        UseWallet = dto.UseWallet,
        TnsAlias = dto.TnsAlias,
        ExtraOptions = dto.ExtraOptions,
        WriteUsername = dto.WriteUsername,
        AssistantAllowed = dto.AssistantAllowed,
        Rules = dto.Rules,
        Permissions = dto.Permissions,
    };

    /// <summary>New ids, the connection's new id, no approval and timestamps set to now.</summary>
    private static IEnumerable<SavedQuery> MapQueries(
        List<JsonSavedQueryDto?>? entries, ConnectionProfile profile, int index, DateTimeOffset now)
    {
        if (entries is null)
        {
            yield break;
        }

        foreach (JsonSavedQueryDto? dto in entries)
        {
            if (dto is null || string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Sql))
            {
                throw new InvalidDataException($"A saved query of connection {index + 1} has no name or SQL.");
            }

            yield return new SavedQuery
            {
                Id = Guid.NewGuid(),
                Name = dto.Name,
                Description = dto.Description ?? "",
                ConnectionId = profile.Id,
                Sql = dto.Sql,
                Parameters = MapParameters(dto, index),
                SkipApproval = false,
                ApprovedSqlHash = null,
                CreatedAt = now,
                UpdatedAt = now,
            };
        }
    }

    private static List<SavedQueryParameter> MapParameters(JsonSavedQueryDto query, int index)
    {
        var parameters = new List<SavedQueryParameter>();
        foreach (JsonQueryParameterDto? dto in query.Parameters ?? [])
        {
            if (dto is null || string.IsNullOrWhiteSpace(dto.Name))
            {
                throw new InvalidDataException($"A parameter of the saved query '{query.Name}' (connection {index + 1}) has no name.");
            }

            SavedQueryParameterType type = SavedQueryParameterType.Text;
            if (dto.Type is not null
                && (!Enum.TryParse(dto.Type, ignoreCase: false, out type) || !Enum.IsDefined(type)))
            {
                throw new InvalidDataException($"The parameter '{dto.Name}' of the saved query '{query.Name}' has an unknown type '{dto.Type}'.");
            }

            parameters.Add(new SavedQueryParameter
            {
                Name = dto.Name,
                Type = type,
                Required = dto.Required ?? true,
                DefaultValue = dto.DefaultValue,
            });
        }

        return parameters;
    }

    /// <summary>
    /// Clients are only read back for other tools: the importer ignores them (they need a new token), so an entry
    /// without a name is skipped instead of refusing the whole file.
    /// </summary>
    private static List<AiClient> MapClients(List<JsonClientDto?>? entries, Dictionary<Guid, Guid> newIds, DateTimeOffset now)
    {
        if (entries is null)
        {
            return [];
        }

        if (entries.Count > MaximumConnections)
        {
            throw new InvalidDataException($"The file has more than {MaximumConnections} AI clients.");
        }

        var clients = new List<AiClient>(entries.Count);
        foreach (JsonClientDto? dto in entries)
        {
            if (dto is null || string.IsNullOrWhiteSpace(dto.Name))
            {
                continue;
            }

            clients.Add(new AiClient
            {
                Id = Guid.NewGuid(),
                Name = dto.Name,
                Kind = EnumOrDefault(dto.Kind, AiClientKind.Other),
                TokenHash = [],
                TokenPrefix = "",
                IsEnabled = dto.IsEnabled ?? true,
                ReadOnly = dto.ReadOnly ?? false,
                AllowedConnectionIds = (dto.AllowedConnectionIds ?? [])
                    .Select(id => newIds.TryGetValue(id, out Guid moved) ? moved : id)
                    .ToList(),
                CreatedAt = dto.CreatedAt?.ToUniversalTime() ?? now,
                LastSeenAt = dto.LastSeenAt?.ToUniversalTime(),
            });
        }

        return clients;
    }

    /// <summary>Settings are only read back for other tools: the importer ignores them. Bad values fall back to defaults.</summary>
    private static AppSettings MapSettings(JsonSettingsDto dto)
    {
        AppSettings defaults = new();
        return new AppSettings
        {
            Port = dto.Port ?? defaults.Port,
            StartServerWithApp = dto.StartServerWithApp ?? defaults.StartServerWithApp,
            RequireClientToken = dto.RequireClientToken ?? defaults.RequireClientToken,
            AutoLockMinutes = dto.AutoLockMinutes ?? defaults.AutoLockMinutes,
            LockWithWindows = dto.LockWithWindows ?? defaults.LockWithWindows,
            HistoryRetentionDays = dto.HistoryRetentionDays ?? defaults.HistoryRetentionDays,
            ApprovalTimeoutSeconds = dto.ApprovalTimeoutSeconds ?? defaults.ApprovalTimeoutSeconds,
            Theme = EnumOrDefault(dto.Theme, defaults.Theme),
            StartWithWindows = dto.StartWithWindows ?? defaults.StartWithWindows,
            StartMinimized = dto.StartMinimized ?? defaults.StartMinimized,
            CloseToTray = dto.CloseToTray ?? defaults.CloseToTray,
            CheckForUpdates = dto.CheckForUpdates ?? defaults.CheckForUpdates,
            NotifyBlockedRequests = dto.NotifyBlockedRequests ?? defaults.NotifyBlockedRequests,
            AutoBackupEnabled = dto.AutoBackupEnabled ?? defaults.AutoBackupEnabled,
            AutoBackupFolder = dto.AutoBackupFolder ?? defaults.AutoBackupFolder,
            AutoBackupKeep = dto.AutoBackupKeep ?? defaults.AutoBackupKeep,
            LastAutoBackupAt = dto.LastAutoBackupAt?.ToUniversalTime() ?? defaults.LastAutoBackupAt,
            GrantMinutes = dto.GrantMinutes ?? defaults.GrantMinutes,
            Language = EnumOrDefault(dto.Language, defaults.Language),
            ConsoleMaxRows = dto.ConsoleMaxRows is int rows and > 0 ? rows : defaults.ConsoleMaxRows,
            ConsoleTimeoutSeconds = dto.ConsoleTimeoutSeconds is int seconds and > 0 ? seconds : defaults.ConsoleTimeoutSeconds,
            AssistantEnabled = dto.AssistantEnabled ?? defaults.AssistantEnabled,
            AssistantProvider = EnumOrDefault(dto.AssistantProvider, defaults.AssistantProvider),
            AssistantAddress = dto.AssistantAddress ?? defaults.AssistantAddress,
            AssistantModel = dto.AssistantModel ?? defaults.AssistantModel,
            AssistantFastModel = dto.AssistantFastModel ?? defaults.AssistantFastModel,
            AssistantDailyLimit = dto.AssistantDailyLimit is int calls and > 0 ? calls : defaults.AssistantDailyLimit,
            AssistantSendSamples = dto.AssistantSendSamples ?? defaults.AssistantSendSamples,
        };
    }

    private static T EnumOrDefault<T>(string? value, T fallback) where T : struct, Enum =>
        value is not null && Enum.TryParse(value, ignoreCase: false, out T parsed) && Enum.IsDefined(parsed)
            ? parsed
            : fallback;
}
