using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;

namespace Doorman.Security.Tests;

/// <summary>
/// The plain JSON file: a reflection guard against format drift, no secret without passwords, the same import rules
/// as the ".doorman" file, and files that are not this format.
/// </summary>
public sealed class JsonExportServiceTests
{
    private const int TestIterations = 1000;
    private const string FormatHint = "JsonExportService (JsonExportFormat.cs)";

    /// <summary>
    /// Properties that intentionally do not travel in the JSON file. Everything else of ConnectionProfile,
    /// ConnectionRules, SavedQuery, AiClient and AppSettings must survive an export and a read unchanged. The file is
    /// plain text, so a new property is not written until it is mapped in JsonExportFormat.cs: map it, or add it here
    /// with the reason.
    /// </summary>
    private static readonly Dictionary<string, string> Exclusions = new()
    {
        ["ConnectionProfile.Id"] = "A new id is made on import; the id in the file only links clients to connections.",
        ["ConnectionProfile.IsEnabled"] = "Local state: imported connections always start disabled.",
        ["ConnectionProfile.EnabledUntil"] = "Local state: imported connections always start disabled.",
        ["ConnectionProfile.LastUsedAt"] = "Local state: not exported.",
        ["ConnectionProfile.CreatedAt"] = "Set to the import time.",
        ["ConnectionProfile.UpdatedAt"] = "Set to the import time.",
        ["ConnectionProfile.EncryptedPassword"] = "Vault ciphertext is never written. The plain password goes in \"password\", only when asked for.",
        ["ConnectionProfile.EncryptedWritePassword"] = "Vault ciphertext is never written. The plain password goes in \"writePassword\", only when asked for.",
        ["SavedQuery.Id"] = "A new id is made on import; nothing in the file refers to it.",
        ["SavedQuery.ConnectionId"] = "Given by nesting: the query sits inside its connection and takes the connection's new id.",
        ["SavedQuery.SkipApproval"] = "Approval is local: the file is editable plain text, so an imported query must be approved again.",
        ["SavedQuery.ApprovedSqlHash"] = "Approval is local: anyone can recompute the hash of an edited SQL.",
        ["SavedQuery.CreatedAt"] = "Set to the import time.",
        ["SavedQuery.UpdatedAt"] = "Set to the import time.",
        ["AiClient.Id"] = "A new id is made on read; clients are never imported.",
        ["AiClient.TokenHash"] = "Secret: the token never leaves the vault (clients need a new token).",
        ["AiClient.TokenPrefix"] = "Part of the token: never leaves the vault.",
        ["AiClient.ConfigTargets"] = "Files of this machine.",
    };

    private static readonly HashSet<string> Excluded = Exclusions.Keys.ToHashSet();

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 30, 0, TimeSpan.Zero);

    private static readonly JsonExportService Service = new(new FixedClock(Now));

    [Fact]
    public void Every_property_of_the_exported_types_survives_an_export_and_a_read()
    {
        var profile = (ConnectionProfile)FormatSamples.Mutated(typeof(ConnectionProfile), Excluded) with { Name = "VENDAS_DEV" };
        var query = (SavedQuery)FormatSamples.Mutated(typeof(SavedQuery), Excluded) with { ConnectionId = profile.Id };
        var client = (AiClient)FormatSamples.Mutated(typeof(AiClient), Excluded);
        var settings = (AppSettings)FormatSamples.Mutated(typeof(AppSettings), Excluded);
        var original = new FullBackup(
            [new ConnectionPackageItem(profile, "senha-leitura", "senha-escrita")],
            [client],
            [query],
            settings,
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

        var read = Service.Read(Service.Export(original, includePasswords: true));

        var item = Assert.Single(read.Connections);
        Assert.Equal("senha-leitura", item.Password);
        Assert.Equal("senha-escrita", item.WritePassword);
        FormatSamples.AssertSurvives(profile, item.Profile, Excluded, FormatHint);
        FormatSamples.AssertSurvives(profile.Rules, item.Profile.Rules, Excluded, FormatHint);
        var readQuery = Assert.Single(read.SavedQueries);
        FormatSamples.AssertSurvives(query, readQuery, Excluded, FormatHint);
        Assert.Equal(item.Profile.Id, readQuery.ConnectionId);
        FormatSamples.AssertSurvives(client, Assert.Single(read.Clients), Excluded, FormatHint);
        FormatSamples.AssertSurvives(settings, read.Settings, Excluded, FormatHint);
        Assert.Equal(original.CreatedAt, read.CreatedAt);
    }

    /// <summary>
    /// The drift test fills saved query parameters by hand, so it cannot see a new property of SavedQueryParameter.
    /// When this fails, map the new property in JsonQueryParameterDto (and in FormatSamples), then update the list.
    /// </summary>
    [Fact]
    public void Saved_query_parameters_have_the_properties_the_format_knows()
    {
        var names = typeof(SavedQueryParameter).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .Order()
            .ToList();

        Assert.Equal(new[] { "DefaultValue", "Name", "Required", "Type" }, names);
    }

    [Fact]
    public void A_client_without_a_name_is_skipped_because_clients_are_never_imported()
    {
        const string content = """
            { "format": "doorman-json", "version": 1,
              "connections": [ { "name": "VENDAS_DEV", "kind": "Oracle", "dataSource": "db.local:1521/vendas" } ],
              "clients": [ null, { "kind": "Cursor" }, { "name": "Claude Code", "kind": "SomethingNew" } ] }
            """;

        var read = Service.Read(content);

        Assert.Single(read.Connections);
        var client = Assert.Single(read.Clients);
        Assert.Equal(AiClientKind.Other, client.Kind);
    }

    [Fact]
    public void The_exclusion_list_only_names_existing_properties()
    {
        foreach (var entry in Exclusions.Keys)
        {
            var parts = entry.Split('.');
            var type = typeof(FullBackup).Assembly.GetType($"Doorman.Core.{parts[0]}")!;
            Assert.NotNull(type.GetProperty(parts[1]));
        }
    }

    [Fact]
    public void Without_passwords_the_file_has_no_password_key_and_no_secret()
    {
        var vault = UnlockedVault();
        var encrypted = vault.Encrypt("senha-leitura");
        var encryptedWrite = vault.Encrypt("senha-escrita");
        var profile = Profile("VENDAS_DEV") with
        {
            WriteUsername = "IA_ESCRITA",
            EncryptedPassword = encrypted,
            EncryptedWritePassword = encryptedWrite,
        };
        var tokenHash = new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 };
        var client = new AiClient
        {
            Name = "Claude Code",
            TokenHash = tokenHash,
            TokenPrefix = "dmn_ab12",
            ConfigTargets = [new ClientConfigTarget("Claude Code", @"C:\Temp\cliente.json", Now)],
        };
        var query = new SavedQuery
        {
            Name = "pedidos",
            Sql = "SELECT * FROM PEDIDOS",
            ConnectionId = profile.Id,
            SkipApproval = true,
            ApprovedSqlHash = [1, 2, 3, 4],
        };

        // The items carry passwords on purpose: without the option they must still stay out.
        var data = new FullBackup(
            [new ConnectionPackageItem(profile, "senha-leitura", "senha-escrita")], [client], [query], new AppSettings(), Now);
        var content = Service.Export(data, includePasswords: false);

        foreach (var secret in new[]
        {
            "senha-leitura", "senha-escrita", "dmn_ab12", Convert.ToBase64String(encrypted),
            Convert.ToBase64String(encryptedWrite), Convert.ToBase64String(tokenHash), Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),
        })
        {
            Assert.DoesNotContain(secret, content);
        }

        var keys = AllKeys(content);
        Assert.DoesNotContain(keys, key => key.Contains("password", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(keys, key => key.StartsWith("token", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(keys, key => key.Contains("hash", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(keys, key => key.StartsWith("encrypted", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("configTargets", keys);

        // No byte[] of the exported types (vault ciphertext, hashes) has a key in the file, now or when one is added.
        foreach (var name in BinaryPropertyNames())
        {
            Assert.DoesNotContain(JsonNamingPolicy.CamelCase.ConvertName(name), keys);
        }

        var item = Assert.Single(Service.Read(content).Connections);
        Assert.Null(item.Password);
        Assert.Null(item.WritePassword);
        Assert.Equal("IA_ESCRITA", item.Profile.WriteUsername);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_assistant_key_never_reaches_the_file_not_even_with_passwords(bool includePasswords)
    {
        var data = new FullBackup(
            [new ConnectionPackageItem(Profile("VENDAS_DEV"), "senha-leitura", null)], [], [],
            new AppSettings { AssistantEnabled = true, AssistantModel = "modelo-local" }, Now)
        {
            AssistantKey = new AssistantKey(AssistantProvider.Anthropic, "https://api.anthropic.com", "chave-do-assistente"),
        };

        var content = Service.Export(data, includePasswords);

        Assert.Contains("modelo-local", content);
        Assert.DoesNotContain("chave-do-assistente", content);
        Assert.DoesNotContain("assistantKey", AllKeys(content));
        Assert.Null(Service.Read(content).AssistantKey);
    }

    [Fact]
    public void With_passwords_only_connections_that_have_one_get_the_keys()
    {
        var data = new FullBackup(
            [
                new ConnectionPackageItem(Profile("VENDAS_DEV"), "senha-leitura", null),
                new ConnectionPackageItem(Profile("ESTOQUE_HML") with { UseWallet = true }, null, null),
            ],
            [],
            [],
            new AppSettings(),
            Now);

        var root = JsonNode.Parse(Service.Export(data, includePasswords: true))!;

        var connections = root["connections"]!.AsArray();
        Assert.Equal("senha-leitura", connections[0]!["password"]!.GetValue<string>());
        Assert.False(connections[0]!.AsObject().ContainsKey("writePassword"));
        Assert.False(connections[1]!.AsObject().ContainsKey("password"));
        Assert.Equal("doorman-json", root["format"]!.GetValue<string>());
        Assert.Equal(1, root["version"]!.GetValue<int>());
    }

    [Fact]
    public void Clients_and_settings_are_written_only_when_asked_for()
    {
        var client = new AiClient { Name = "Cursor", TokenHash = [1], TokenPrefix = "dmn_cd34" };
        var data = new FullBackup(
            [new ConnectionPackageItem(Profile("VENDAS_DEV"), null, null)],
            [client],
            [],
            new AppSettings { Port = 7499 },
            Now);

        var bare = JsonNode.Parse(Service.Export(data, new JsonExportOptions()))!.AsObject();
        var full = JsonNode.Parse(Service.Export(data, new JsonExportOptions(IncludeClients: true, IncludeSettings: true)))!.AsObject();

        Assert.False(bare.ContainsKey("clients"));
        Assert.False(bare.ContainsKey("settings"));
        Assert.Equal("Cursor", full["clients"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(7499, full["settings"]!["port"]!.GetValue<int>());
        var read = Service.Read(bare.ToJsonString());
        Assert.Empty(read.Clients);
        Assert.Equal(new AppSettings(), read.Settings);
    }

    [Fact]
    public void Saved_queries_go_inside_their_connection_and_others_stay_out()
    {
        var sales = Profile("VENDAS_DEV");
        var stock = Profile("ESTOQUE_HML");
        var data = new FullBackup(
            [new ConnectionPackageItem(sales, null, null)],
            [],
            [
                new SavedQuery { Name = "pedidos", Sql = "SELECT 1 FROM PEDIDOS", ConnectionId = sales.Id },
                new SavedQuery { Name = "saldos", Sql = "SELECT 1 FROM SALDOS", ConnectionId = stock.Id },
            ],
            new AppSettings(),
            Now);

        var root = JsonNode.Parse(Service.Export(data, includePasswords: false))!;

        var queries = root["connections"]![0]!["savedQueries"]!.AsArray();
        Assert.Equal("pedidos", Assert.Single(queries)!["name"]!.GetValue<string>());
        Assert.DoesNotContain("SALDOS", root.ToJsonString());
    }

    [Fact]
    public void Reading_follows_the_import_rules_and_never_brings_approval_or_local_state()
    {
        var fileId = Guid.NewGuid();
        var content = $$"""
            {
              "format": "doorman-json", "version": 1, "exportedAt": "2026-12-01T10:00:00Z", "somethingNew": { "a": 1 },
              "connections": [ {
                "id": "{{fileId}}", "name": "VENDAS_DEV", "kind": "Oracle", "dataSource": "db.local:1521/vendas",
                "isEnabled": true, "enabledUntil": "2030-01-01T00:00:00Z", "encryptedPassword": "AQID", "unknown": [1, 2],
                "savedQueries": [ {
                  "name": "pedidos", "sql": "DELETE FROM PEDIDOS", "skipApproval": true, "approvedSqlHash": "AQID",
                  "connectionId": "{{Guid.NewGuid()}}", "parameters": [ { "name": "dia", "type": "Date", "required": false } ]
                } ]
              } ]
            }
            """;

        var read = Service.Read(content);

        var item = Assert.Single(read.Connections);
        Assert.False(item.Profile.IsEnabled);
        Assert.Null(item.Profile.EnabledUntil);
        Assert.Null(item.Profile.EncryptedPassword);
        Assert.NotEqual(fileId, item.Profile.Id);
        Assert.Equal(Now, item.Profile.CreatedAt);
        Assert.Null(item.Password);
        var query = Assert.Single(read.SavedQueries);
        Assert.False(query.SkipApproval);
        Assert.Null(query.ApprovedSqlHash);
        Assert.Equal(item.Profile.Id, query.ConnectionId);
        var parameter = Assert.Single(query.Parameters);
        Assert.Equal(SavedQueryParameterType.Date, parameter.Type);
        Assert.False(parameter.Required);
    }

    [Fact]
    public void A_file_with_plain_passwords_reads_them_for_the_importer_to_encrypt()
    {
        const string content = """
            { "format": "doorman-json", "version": 1, "connections": [
              { "name": "VENDAS_DEV", "kind": "SqlServer", "dataSource": "db.local", "username": "ia",
                "password": "senha-leitura", "writeUsername": "ia_escrita", "writePassword": "senha-escrita" } ] }
            """;

        var item = Assert.Single(Service.Read(content).Connections);

        Assert.Equal("senha-leitura", item.Password);
        Assert.Equal("senha-escrita", item.WritePassword);
        Assert.Null(item.Profile.EncryptedPassword);
        Assert.Null(item.Profile.EncryptedWritePassword);
    }

    [Fact]
    public void A_minimal_file_from_another_tool_reads_with_defaults()
    {
        const string content = """
            { "format": "doorman-json", "version": 1,
              "connections": [ { "name": "VENDAS_DEV", "kind": "Oracle", "dataSource": "db.local:1521/vendas" } ] }
            """;

        var read = Service.Read(content);

        var profile = Assert.Single(read.Connections).Profile;
        Assert.Equal(EnvironmentKind.Development, profile.Environment);
        Assert.Equal(new ConnectionRules().MaxRows, profile.Rules.MaxRows);
        Assert.Equal(ConnectionRules.DefaultMaskedColumnPatterns, profile.Rules.MaskedColumnPatterns);
        Assert.Empty(profile.Permissions.Rules);
        Assert.Empty(read.SavedQueries);
        Assert.Empty(read.Clients);
        Assert.Equal(Now, read.CreatedAt);
    }

    [Fact]
    public void Client_references_move_to_the_new_connection_ids()
    {
        var sales = Profile("VENDAS_DEV");
        var elsewhere = Guid.NewGuid();
        var client = new AiClient { Name = "Cursor", TokenHash = [1], TokenPrefix = "x", AllowedConnectionIds = [sales.Id, elsewhere] };
        var data = new FullBackup([new ConnectionPackageItem(sales, null, null)], [client], [], new AppSettings(), Now);

        var read = Service.Read(Service.Export(data, new JsonExportOptions(IncludeClients: true)));

        var allowed = Assert.Single(read.Clients).AllowedConnectionIds;
        Assert.Equal(new[] { Assert.Single(read.Connections).Profile.Id, elsewhere }, allowed);
        Assert.Empty(Assert.Single(read.Clients).TokenHash);
    }

    [Theory]
    [InlineData("MySql")]
    [InlineData("Db2")]
    public void Kinds_without_a_provider_are_refused_with_a_clear_message(string kind)
    {
        var content = "{\"format\": \"doorman-json\", \"version\": 1, " +
            $"\"connections\": [{{\"name\": \"X\", \"kind\": \"{kind}\", \"dataSource\": \"db.local\"}}]}}";

        var error = Assert.Throws<InvalidDataException>(() => Service.Read(content));

        Assert.Contains(kind, error.Message);
    }

    [Fact]
    public void A_connections_file_and_a_backup_are_not_a_json_export()
    {
        const string connections = "{\"format\": \"doorman-connections\", \"version\": 1, \"protection\": null, \"connections\": []}";
        var backup = new BackupService(TestIterations).Create(
            new FullBackup([], [], [], new AppSettings(), Now), "senha-do-arquivo");

        Assert.Contains("not a Doorman JSON", Assert.Throws<InvalidDataException>(() => Service.Read(connections)).Message);
        Assert.Contains("not a Doorman JSON", Assert.Throws<InvalidDataException>(() => Service.Read(backup)).Message);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{\"format\": \"doorman-json\"}")]
    [InlineData("{\"format\": \"doorman-json\", \"version\": 1}")]
    [InlineData("{\"format\": \"doorman-json\", \"version\": 1, \"connections\": [null]}")]
    [InlineData("{\"format\": \"doorman-json\", \"version\": 1, \"connections\": [{\"name\": \"X\", \"kind\": \"Oracle\"}]}")]
    [InlineData("{\"format\": \"doorman-json\", \"version\": 1, \"connections\": [{\"name\": \"X\", \"kind\": \"Oracle\", \"dataSource\": \"d\", \"password\": 5}]}")]
    [InlineData("{\"format\": \"doorman-json\", \"version\": 1, \"connections\": [{\"name\": \"X\", \"kind\": \"Oracle\", \"dataSource\": \"d\", \"savedQueries\": [{\"name\": \"q\"}]}]}")]
    [InlineData("{\"format\": \"doorman-json\", \"version\": 1, \"connections\": [{\"name\": \"X\", \"kind\": \"Oracle\", \"dataSource\": \"d\", \"savedQueries\": [{\"name\": \"q\", \"sql\": \"SELECT 1\", \"parameters\": [{\"name\": \"p\", \"type\": \"Blob\"}]}]}]}")]
    public void Malformed_files_are_refused(string content)
    {
        Assert.Throws<InvalidDataException>(() => Service.Read(content));
    }

    [Fact]
    public void A_newer_version_is_refused_with_a_clear_message()
    {
        var node = JsonNode.Parse(Service.Export(new FullBackup([], [], [], new AppSettings(), Now), includePasswords: false))!;
        node["version"] = 2;

        var error = Assert.Throws<InvalidDataException>(() => Service.Read(node.ToJsonString()));

        Assert.Contains("newer version", error.Message);
    }

    [Fact]
    public void Two_connections_with_the_same_id_are_refused()
    {
        var id = Guid.NewGuid();
        var content = "{\"format\": \"doorman-json\", \"version\": 1, \"connections\": [" +
            $"{{\"id\": \"{id}\", \"name\": \"A\", \"kind\": \"Oracle\", \"dataSource\": \"d\"}}," +
            $"{{\"id\": \"{id}\", \"name\": \"B\", \"kind\": \"Oracle\", \"dataSource\": \"d\"}}]}}";

        Assert.Throws<InvalidDataException>(() => Service.Read(content));
    }

    internal static Vault UnlockedVault()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-mestra-forte");
        return vault;
    }

    private static ConnectionProfile Profile(string name) => new() { Name = name, DataSource = "db.local:1521/svc" };

    private static List<string> AllKeys(string content)
    {
        var keys = new List<string>();
        Collect(JsonNode.Parse(content));
        return keys;

        void Collect(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        keys.Add(key);
                        Collect(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var value in array)
                    {
                        Collect(value);
                    }

                    break;
            }
        }
    }

    /// <summary>Names of every byte[] property of the types the file is made from.</summary>
    private static IEnumerable<string> BinaryPropertyNames() =>
        new[]
        {
            typeof(ConnectionProfile), typeof(ConnectionRules), typeof(SavedQuery), typeof(SavedQueryParameter),
            typeof(AiClient), typeof(ClientConfigTarget), typeof(AppSettings), typeof(PermissionSet),
        }
        .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        .Where(property => property.PropertyType == typeof(byte[]))
        .Select(property => property.Name);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
