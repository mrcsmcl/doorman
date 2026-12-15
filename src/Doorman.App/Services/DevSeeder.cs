using Doorman.Core;
using Doorman.Gateway;

namespace Doorman.App.Services;

/// <summary>
/// Development aid ("--dev-seed"): opens a vault without a master password and fills an empty data folder
/// with sample connections, clients, history and events, so every screen has something to show.
/// Never use it with a real data folder.
/// </summary>
internal static class DevSeeder
{
    public static void SeedIfEmpty(AppServices services)
    {
        var vault = services.Get<IVault>();
        if (vault.State == VaultState.NotInitialized)
        {
            vault.Initialize(masterPassword: null);
        }
        else if (vault.State == VaultState.Locked && !vault.TryUnlockWithWindows())
        {
            return;
        }

        var connections = services.Get<IConnectionRepository>();
        if (connections.GetAll().Count > 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var development = new ConnectionProfile
        {
            Name = "VENDAS_DEV",
            Description = "Banco de vendas (desenvolvimento)",
            AiInstructions = "Tabelas de pedidos começam com PED_. Use sempre o filtro de data nas consultas de vendas.",
            Kind = DatabaseKind.Oracle,
            Environment = EnvironmentKind.Development,
            DataSource = "db-dev:1521/VENDAS",
            Username = "IA_LEITURA",
            EncryptedPassword = vault.Encrypt("sample-password"),
            WriteUsername = "IA_ESCRITA",
            EncryptedWritePassword = vault.Encrypt("sample-write-password"),
            IsEnabled = true,
            LastUsedAt = now.AddMinutes(-3),
            Permissions = PermissionSet.ReadOnly
                .With(SqlPermission.Insert, new PermissionRule(true, true))
                .With(SqlPermission.Update, new PermissionRule(true, true))
                .With(SqlPermission.MultipleStatements, new PermissionRule(true, false)),
        };
        var staging = new ConnectionProfile
        {
            Name = "ESTOQUE_HML",
            Description = "Banco de estoque (homologação)",
            Kind = DatabaseKind.SqlServer,
            Environment = EnvironmentKind.Staging,
            DataSource = "sqlhost-hml",
            Database = "ESTOQUE_HML",
            UseWindowsAuthentication = true,
            IsEnabled = true,
            EnabledUntil = now.AddHours(3),
            LastUsedAt = now.AddHours(-2),
        };
        var production = new ConnectionProfile
        {
            Name = "VENDAS_PROD",
            Description = "Produção — só leitura, com aprovação",
            Kind = DatabaseKind.Oracle,
            Environment = EnvironmentKind.Production,
            DataSource = "db-prod:1521/VENDAS",
            Username = "APP_LEITURA",
            EncryptedPassword = vault.Encrypt("sample-password"),
            IsEnabled = false,
            Rules = ConnectionRules.DefaultsFor(EnvironmentKind.Production) with { AllowedSchemas = new[] { "VENDAS" } },
        };
        var wallet = new ConnectionProfile
        {
            Name = "ESTOQUE_WALLET",
            Description = "Estoque (Oracle, credencial na wallet)",
            Kind = DatabaseKind.Oracle,
            Environment = EnvironmentKind.Staging,
            DataSource = "ESTOQUE_HML",
            UseWallet = true,
            IsEnabled = false,
        };
        connections.Save(development);
        connections.Save(wallet);
        connections.Save(staging);
        connections.Save(production);

        var tokens = services.Get<IClientTokenService>();
        var clients = services.Get<IClientRepository>();
        var claudeToken = tokens.Generate();
        var claude = new AiClient
        {
            Name = "Claude Code",
            Kind = AiClientKind.ClaudeCode,
            TokenHash = claudeToken.Hash,
            TokenPrefix = claudeToken.Prefix,
            LastSeenAt = now.AddMinutes(-3),
        };
        var cursorToken = tokens.Generate();
        var cursor = new AiClient
        {
            Name = "Cursor",
            Kind = AiClientKind.Cursor,
            TokenHash = cursorToken.Hash,
            TokenPrefix = cursorToken.Prefix,
            AllowedConnectionIds = new[] { development.Id },
            ReadOnly = true,
            LastSeenAt = now.AddDays(-1),
        };
        clients.Save(claude);
        clients.Save(cursor);

        SeedSavedQueries(services.Get<ISavedQueryRepository>(), development, staging, now);

        SeedHistory(services.Get<IHistoryRepository>(), vault, now, development, staging, claude, cursor);

        var events = services.Get<IEventLog>();
        events.Add(AppEventType.ConnectionCreated, development.Name);
        events.Add(AppEventType.ConnectionCreated, staging.Name);
        events.Add(AppEventType.ConnectionCreated, production.Name);
        events.Add(AppEventType.ClientCreated, claude.Name);
        events.Add(AppEventType.ClientCreated, cursor.Name);
        events.Add(AppEventType.PermissionsChanged, development.Name);
        events.Add(AppEventType.SavedQueryChanged, "PEDIDOS_DO_CLIENTE");
    }

    private static void SeedSavedQueries(
        ISavedQueryRepository queries, ConnectionProfile development, ConnectionProfile staging, DateTimeOffset now)
    {
        const string StockSql = "SELECT PRODUTO, SALDO FROM ESTOQUE WHERE SALDO < @MINIMO ORDER BY SALDO";
        queries.Save(new SavedQuery
        {
            Name = "PEDIDOS_DO_CLIENTE",
            Description = "Pedidos de um cliente a partir de uma data",
            ConnectionId = development.Id,
            Sql = "SELECT ID, DATA_PEDIDO, VALOR FROM PEDIDOS WHERE CLIENTE_ID = :CLIENTE_ID AND DATA_PEDIDO >= :DESDE ORDER BY DATA_PEDIDO DESC",
            Parameters = new[]
            {
                new SavedQueryParameter { Name = "CLIENTE_ID", Type = SavedQueryParameterType.Number },
                new SavedQueryParameter { Name = "DESDE", Type = SavedQueryParameterType.Date, Required = false, DefaultValue = "2026-01-01" },
            },
            CreatedAt = now.AddDays(-3),
            UpdatedAt = now.AddDays(-3),
        });
        queries.Save(new SavedQuery
        {
            Name = "ESTOQUE_BAIXO",
            Description = "Produtos abaixo do estoque mínimo",
            ConnectionId = staging.Id,
            Sql = StockSql,
            Parameters = new[] { new SavedQueryParameter { Name = "MINIMO", Type = SavedQueryParameterType.Number, DefaultValue = "10" } },
            SkipApproval = true,
            ApprovedSqlHash = SavedQueryBinder.HashSql(StockSql),
            CreatedAt = now.AddDays(-1),
            UpdatedAt = now.AddDays(-1),
        });
    }

    private static void SeedHistory(
        IHistoryRepository history, IVault vault, DateTimeOffset now,
        ConnectionProfile development, ConnectionProfile staging, AiClient claude, AiClient cursor)
    {
        var samples = new (string Tool, string Sql, string Operations, RequestOutcome Outcome, BlockReason? Reason, string? Detail)[]
        {
            ("run_query", "SELECT ID, NOME, CPF FROM CLIENTES WHERE ROWNUM <= 20", "Select", RequestOutcome.Executed, null, null),
            ("describe_table", "", "", RequestOutcome.Executed, null, null),
            ("run_query", "SELECT COUNT(*) FROM PEDIDOS WHERE DATA_PEDIDO >= SYSDATE - 30", "Select", RequestOutcome.Executed, null, null),
            ("execute_sql", "DELETE FROM LOG_TEMP WHERE DATA < SYSDATE - 90", "Delete", RequestOutcome.Blocked, BlockReason.PermissionDenied, "Delete"),
            ("execute_sql", "UPDATE PARAMETROS SET VALOR = 'S' WHERE CHAVE = 'X'", "Update", RequestOutcome.Denied, BlockReason.ApprovalDenied, null),
            ("run_query", "SELECT * FROM PRODUTOS FOR UPDATE", "Select", RequestOutcome.Blocked, BlockReason.RunQueryRequiresSingleSelect, null),
            ("run_query", "SELECT * FROM TABELA_INEXISTENTE", "Select", RequestOutcome.Failed, BlockReason.DatabaseError, null),
            ("list_tables", "", "", RequestOutcome.Executed, null, null),
        };

        var random = new Random(42);
        // Oldest first, so ids follow time like real use (the screens list newest id first).
        var timestamps = Enumerable.Range(0, 80)
            .Select(_ => now.AddMinutes(-random.Next(0, 24 * 60)))
            .Order()
            .ToArray();
        foreach (var timestamp in timestamps)
        {
            var sample = samples[random.Next(samples.Length)];
            var useStaging = random.Next(4) == 0;
            var client = random.Next(5) == 0 ? cursor : claude;
            var executed = sample.Outcome == RequestOutcome.Executed;
            history.Add(new HistoryEntry
            {
                Timestamp = timestamp,
                ClientId = client.Id,
                ClientName = client.Name,
                ConnectionId = useStaging ? staging.Id : development.Id,
                ConnectionName = useStaging ? staging.Name : development.Name,
                Tool = sample.Tool,
                Operations = sample.Operations,
                EncryptedSql = sample.Sql.Length > 0 ? vault.Encrypt(sample.Sql) : null,
                DurationMs = executed ? random.Next(8, 900) : null,
                RowCount = executed && sample.Tool == "run_query" ? random.Next(0, 500) : null,
                Outcome = sample.Outcome,
                Reason = sample.Reason,
                ReasonDetail = sample.Detail,
                EncryptedError = sample.Outcome == RequestOutcome.Failed
                    ? vault.Encrypt("ORA-00942: table or view does not exist")
                    : null,
            });
        }
    }
}
