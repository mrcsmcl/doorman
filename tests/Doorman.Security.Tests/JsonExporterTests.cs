using System.Text.Json.Nodes;
using Doorman.Core;

namespace Doorman.Security.Tests;

/// <summary>What goes into a JSON export, and that passwords need a fresh grant.</summary>
public sealed class JsonExporterTests
{
    private const string MasterPassword = "senha-mestra-forte";

    private readonly CountingVault _vault = new(JsonExportServiceTests.UnlockedVault());
    private readonly InMemoryConnectionRepository _connections = new();
    private readonly InMemorySavedQueryRepository _queries = new();
    private readonly InMemoryClientRepository _clients = new();
    private readonly ConnectionProfile _sales;
    private readonly ConnectionProfile _stock;
    private readonly JsonExporter _exporter;

    public JsonExporterTests()
    {
        _sales = new ConnectionProfile
        {
            Name = "VENDAS_DEV",
            DataSource = "db.local:1521/vendas",
            Username = "IA_LEITURA",
            EncryptedPassword = _vault.Encrypt("senha-leitura"),
            WriteUsername = "IA_ESCRITA",
            EncryptedWritePassword = _vault.Encrypt("senha-escrita"),
        };
        _stock = new ConnectionProfile { Name = "ESTOQUE_HML", DataSource = "db.local:1521/estoque", EncryptedPassword = _vault.Encrypt("outra") };
        _connections.Save(_sales);
        _connections.Save(_stock);
        _queries.Save(new SavedQuery { Name = "pedidos", Sql = "SELECT 1 FROM PEDIDOS", ConnectionId = _sales.Id });
        _queries.Save(new SavedQuery { Name = "saldos", Sql = "SELECT 1 FROM SALDOS", ConnectionId = _stock.Id });
        _clients.Save(new AiClient { Name = "Claude Code", TokenHash = [9, 9, 9], TokenPrefix = "dmn_ab12" });
        _exporter = new JsonExporter(
            _connections,
            _queries,
            _clients,
            new InMemorySettingsStore(new AppSettings { Port = 7499 }),
            _vault,
            new JsonExportService(),
            TimeProvider.System);
    }

    private PlaintextAccessGuard Guard => new(_vault);

    [Fact]
    public void Passwords_without_a_grant_are_refused_and_nothing_is_decrypted()
    {
        Assert.Throws<PlaintextAccessDeniedException>(() => _exporter.Export(Request(includePasswords: true), grant: null));
        Assert.Equal(0, _vault.Decryptions);
    }

    [Fact]
    public void A_wrong_master_password_blocks_the_export_with_passwords()
    {
        var grant = Guard.WithMasterPassword("senha-errada");

        Assert.Null(grant);
        Assert.Throws<PlaintextAccessDeniedException>(() => _exporter.Export(Request(includePasswords: true), grant));
        Assert.Equal(0, _vault.Decryptions);
    }

    [Fact]
    public void A_grant_opens_one_export_only()
    {
        var grant = Guard.WithMasterPassword(MasterPassword);

        _exporter.Export(Request(includePasswords: true), grant);

        Assert.Throws<PlaintextAccessDeniedException>(() => _exporter.Export(Request(includePasswords: true), grant));
    }

    [Fact]
    public void With_the_master_password_the_file_has_the_plain_passwords()
    {
        var result = _exporter.Export(Request(includePasswords: true), Guard.WithMasterPassword(MasterPassword));

        var connection = JsonNode.Parse(result.Content)!["connections"]![0]!;
        Assert.Equal("senha-leitura", connection["password"]!.GetValue<string>());
        Assert.Equal("senha-escrita", connection["writePassword"]!.GetValue<string>());
        Assert.True(result.PasswordsIncluded);
        Assert.Equal(1, result.ConnectionCount);
    }

    [Fact]
    public void Without_passwords_the_vault_never_decrypts_a_password()
    {
        var result = _exporter.Export(Request(includePasswords: false), grant: null);

        Assert.Equal(0, _vault.Decryptions);
        Assert.DoesNotContain("senha-leitura", result.Content);
        Assert.DoesNotContain("\"password\"", result.Content);
        Assert.False(result.PasswordsIncluded);
    }

    [Fact]
    public void Only_the_chosen_connections_go_with_their_saved_queries()
    {
        var result = _exporter.Export(Request(includePasswords: false), grant: null);

        Assert.Contains("VENDAS_DEV", result.Content);
        Assert.Contains("PEDIDOS", result.Content);
        Assert.DoesNotContain("ESTOQUE_HML", result.Content);
        Assert.DoesNotContain("SALDOS", result.Content);
    }

    [Fact]
    public void Clients_go_without_their_token_and_settings_only_when_asked_for()
    {
        var bare = JsonNode.Parse(_exporter.Export(Request(includePasswords: false), grant: null).Content)!.AsObject();
        var full = _exporter.Export(
            new JsonExportRequest([_sales.Id], IncludeClients: true, IncludeSettings: true, IncludePasswords: false),
            grant: null).Content;

        Assert.False(bare.ContainsKey("clients"));
        Assert.False(bare.ContainsKey("settings"));
        Assert.Contains("Claude Code", full);
        Assert.Contains("7499", full);
        Assert.DoesNotContain("dmn_ab12", full);
        Assert.DoesNotContain(Convert.ToBase64String(new byte[] { 9, 9, 9 }), full);
    }

    [Fact]
    public void A_locked_vault_is_refused()
    {
        _vault.Lock();

        Assert.Throws<VaultLockedException>(() => _exporter.Export(Request(includePasswords: false), grant: null));
    }

    private JsonExportRequest Request(bool includePasswords) =>
        new([_sales.Id], IncludeClients: false, IncludeSettings: false, includePasswords);
}
