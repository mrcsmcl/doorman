using Doorman.Core;

namespace Doorman.Security;

/// <summary>What the person chose in "Exportar JSON".</summary>
/// <param name="ConnectionIds">Connections to write; their saved queries go with them.</param>
/// <param name="IncludeClients">AI clients, without token hash or prefix.</param>
/// <param name="IncludeSettings">The app settings.</param>
/// <param name="IncludePasswords">Plain-text passwords; needs a <see cref="PlaintextGrant"/>.</param>
public sealed record JsonExportRequest(
    IReadOnlyList<Guid> ConnectionIds,
    bool IncludeClients,
    bool IncludeSettings,
    bool IncludePasswords);

/// <summary>The file content and how many connections it holds (for the message and the event, never a value).</summary>
public sealed record JsonExportResult(string Content, int ConnectionCount, bool PasswordsIncluded);

/// <summary>
/// Gathers what goes into a JSON export and writes it with <see cref="JsonExportService"/>. Passwords are decrypted
/// only when the request asks for them and a fresh <see cref="PlaintextGrant"/> comes with it; otherwise the vault is
/// never asked to decrypt a password. Needs an unlocked vault (saved queries are stored encrypted).
/// </summary>
public sealed class JsonExporter
{
    private readonly IConnectionRepository _connections;
    private readonly ISavedQueryRepository _savedQueries;
    private readonly IClientRepository _clients;
    private readonly ISettingsStore _settings;
    private readonly IVault _vault;
    private readonly JsonExportService _format;
    private readonly TimeProvider _time;

    public JsonExporter(
        IConnectionRepository connections,
        ISavedQueryRepository savedQueries,
        IClientRepository clients,
        ISettingsStore settings,
        IVault vault,
        JsonExportService format,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(savedQueries);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(time);
        _connections = connections;
        _savedQueries = savedQueries;
        _clients = clients;
        _settings = settings;
        _vault = vault;
        _format = format;
        _time = time;
    }

    /// <summary>
    /// Builds the file content. Throws <see cref="PlaintextAccessDeniedException"/> when passwords are asked for
    /// without a grant (or with one already used), and <see cref="VaultLockedException"/> when the vault is locked.
    /// Connections that no longer exist are skipped.
    /// </summary>
    public JsonExportResult Export(JsonExportRequest request, PlaintextGrant? grant)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IncludePasswords && (grant is null || !grant.TryUse()))
        {
            throw new PlaintextAccessDeniedException();
        }

        if (_vault.State != VaultState.Unlocked)
        {
            throw new VaultLockedException();
        }

        var items = request.ConnectionIds
            .Distinct()
            .Select(_connections.GetById)
            .OfType<ConnectionProfile>()
            .Select(profile => new ConnectionPackageItem(
                profile with { EncryptedPassword = null, EncryptedWritePassword = null },
                request.IncludePasswords ? Decrypt(profile.EncryptedPassword) : null,
                request.IncludePasswords ? Decrypt(profile.EncryptedWritePassword) : null))
            .ToList();

        var ids = items.Select(item => item.Profile.Id).ToHashSet();
        var queries = _savedQueries.List().Where(query => ids.Contains(query.ConnectionId)).ToList();

        // The token stays out: neither the hash nor its first characters leave the vault.
        IReadOnlyList<AiClient> clients = request.IncludeClients
            ? _clients.GetAll().Select(client => client with { TokenHash = [], TokenPrefix = "", ConfigTargets = [] }).ToList()
            : [];

        var data = new FullBackup(items, clients, queries, _settings.Load(), _time.GetUtcNow());
        string content = _format.Export(
            data,
            new JsonExportOptions(request.IncludePasswords, request.IncludeClients, request.IncludeSettings));
        return new JsonExportResult(content, items.Count, request.IncludePasswords);
    }

    private string? Decrypt(byte[]? encrypted) => encrypted is null ? null : _vault.Decrypt(encrypted);
}
