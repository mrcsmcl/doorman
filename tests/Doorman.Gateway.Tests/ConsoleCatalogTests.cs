namespace Doorman.Gateway.Tests;

using System.Text.RegularExpressions;
using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Doorman.SqlAnalysis.Completion;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

/// <summary>
/// The names behind the suggestions of the Console (phase 4.4): how they load, on which connection, their limits, what stops
/// them, what drops them and what is answered with them.
/// </summary>
public sealed class ConsoleCatalogTests
{
    private static readonly TimeSpan RealLimit = TimeSpan.FromSeconds(20);

    /// <summary>Answers the catalog queries of Oracle like a small database would.</summary>
    private sealed class Fixture : IDisposable
    {
        private static readonly ConsoleCatalogQueries Queries = ConsoleCatalogQueries.For(DatabaseKind.Oracle)!;

        public Fixture()
        {
            Provider = new FakeTransactionalProvider(Plain);
            Service = new ConsoleService(
                Vault,
                Connections,
                new SqlAnalyzer(),
                new FakeProviderFactory(Provider),
                new FakeHistory(),
                new FakeSettings(),
                new Yes(),
                new ConsoleServiceOptions("Console (teste)"),
                Time,
                NullLogger<ConsoleService>.Instance,
                new FakeTransactionPrompt());
            Catalog = new ConsoleCatalog(
                Vault, Connections, new FakeProviderFactory(Provider), Service, Time, NullLogger<ConsoleCatalog>.Instance);
            Catalog.Changed += (_, change) =>
            {
                lock (Changes)
                {
                    Changes.Add(change);
                }
            };
            Plain.OnExecute = AnswerAsync;
            Profile = GatewayFixture.NewProfile(encryptedPassword: Vault.Encrypt("senha-leitura")) with
            {
                Id = Guid.NewGuid(), Name = "VENDAS_DEV", Username = "leitura",
            };
            Connections.Add(Profile);
        }

        public FakeTimeProvider Time { get; } = new(GatewayFixture.Start);

        public FakeVault Vault { get; } = new();

        public FakeConnectionRepository Connections { get; } = new();

        public FakeProvider Plain { get; } = new();

        public FakeTransactionalProvider Provider { get; }

        public ConsoleService Service { get; }

        public ConsoleCatalog Catalog { get; }

        public ConnectionProfile Profile { get; }

        public List<ConsoleCatalogChange> Changes { get; } = [];

        /// <summary>Tables of the schema of the user.</summary>
        public List<string> Tables { get; } = ["CLIENTES", "PEDIDOS"];

        public List<string> OtherTables { get; } = ["PRODUTOS"];

        /// <summary>Names the database itself finds, whatever was loaded.</summary>
        public HashSet<string> Existing { get; } = new(StringComparer.Ordinal);

        public bool IsTruncated { get; set; }

        /// <summary>Awaited before answering, with the first query of the request.</summary>
        public Func<string, CancellationToken, Task>? Before { get; set; }

        public ExecutionRequest[] Requests
        {
            get
            {
                lock (Plain.Requests)
                {
                    return Plain.Requests.ToArray();
                }
            }
        }

        public int NameLoads => Count(sql => sql == Queries.Path);

        public int ShapeLoads => Count(IsShape);

        public int Lookups => Count(IsLookup);

        public static bool IsShape(string sql) => sql.Contains("all_tab_columns", StringComparison.Ordinal);

        public static bool IsLookup(string sql) => sql.Contains("doorman_name", StringComparison.Ordinal);

        public static bool IsSchema(string sql) => !IsLookup(sql) && sql.Contains("= :doorman_schema", StringComparison.Ordinal);

        public int Count(Func<string, bool> query) => Requests.Count(request => query(request.Statements[0].Text));

        public async Task LoadAsync()
        {
            Catalog.Prepare(Profile.Id);
            await WaitFor(ConsoleCatalogState.Loaded);
        }

        public Task WaitFor(ConsoleCatalogState state, int times = 1) => WaitUntil(() =>
        {
            lock (Changes)
            {
                return Changes.Count(change => change.State == state) >= times;
            }
        });

        public Task<SqlCompletionResult> CompleteAsync(string marked, CancellationToken token = default)
        {
            var offset = marked.IndexOf('|', StringComparison.Ordinal);
            return Catalog.CompleteAsync(Profile.Id, marked.Remove(offset, 1), offset, false, token);
        }

        public Task<IReadOnlyList<SqlProblem>> CheckAsync(string sql) => Catalog.CheckAsync(Profile.Id, sql, CancellationToken.None);

        public void Dispose() => Catalog.Dispose();

        private static object?[] Row(params object?[] values) => values;

        private async Task<ExecutionResult> AnswerAsync(ExecutionRequest request, CancellationToken token)
        {
            if (Before is { } before)
            {
                await before(request.Statements[0].Text, token);
            }

            token.ThrowIfCancellationRequested();
            return new ExecutionResult
            {
                Statements = request.Statements.Select((statement, index) => new StatementResult
                {
                    Index = index, Kind = statement.Kind, Result = Answer(statement.Text, request),
                }).ToArray(),
            };
        }

        private QueryResult Answer(string sql, ExecutionRequest request)
        {
            object?[][] rows;
            var truncated = false;
            if (sql == Queries.Path)
            {
                rows = [Row("VENDAS")];
            }
            else if (sql == Queries.Schemas)
            {
                rows = [Row("ESTOQUE"), Row("VENDAS")];
            }
            else if (sql == Queries.PathNames)
            {
                rows = [.. Tables.Select(name => Row("VENDAS", name, "T", null, null)), Row("VENDAS", "PK_VENDAS", "K", null, null)];
            }
            else if (sql == Queries.OtherNames)
            {
                rows = OtherTables.Select(name => Row("ESTOQUE", name, "T", null, null)).ToArray();
                truncated = IsTruncated;
            }
            else if (sql == Queries.Members)
            {
                rows = [Row("VENDAS", "PK_VENDAS", "FECHA_MES")];
            }
            else if (IsLookup(sql))
            {
                rows = Existing.Contains((string)request.Parameters["doorman_name"]!) ? [Row(1L)] : [];
            }
            else if (IsSchema(sql))
            {
                rows = [Row(request.Parameters["doorman_schema"], "LOTES", "T", null, null)];
            }
            else
            {
                var tables = Enumerable.Range(0, request.Parameters.Count / 2)
                    .Select(i => (Schema: request.Parameters[$"doorman_s{i}"], Name: request.Parameters[$"doorman_t{i}"]))
                    .ToArray();
                if (sql.Contains("'R'", StringComparison.Ordinal))
                {
                    rows = tables.Where(table => Equals(table.Name, "PEDIDOS"))
                        .Select(table => Row(table.Schema, table.Name, "FK_1", "CLIENTE_ID", "VENDAS", "CLIENTES", "ID")).ToArray();
                }
                else if (sql.Contains("'P'", StringComparison.Ordinal))
                {
                    rows = tables.Select(table => Row(table.Schema, table.Name, "ID")).ToArray();
                }
                else
                {
                    rows = tables.SelectMany(table => new[]
                    {
                        Row(table.Schema, table.Name, "ID", "NUMBER"), Row(table.Schema, table.Name, "CPF", "VARCHAR2(11)"),
                    }).ToArray();
                }
            }

            return new QueryResult { Rows = rows, Truncated = truncated };
        }

        private sealed class Yes : IConsoleWriteConfirmer
        {
            public Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken) => Task.FromResult(true);
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var limit = DateTime.UtcNow + RealLimit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "Timed out.");
            await Task.Delay(5);
        }
    }

    private static string[] Labels(SqlCompletionResult result) => result.Items.Select(item => item.Label).ToArray();

    [Fact]
    public async Task Names_load_first_read_only_as_the_main_user_and_columns_on_demand()
    {
        using var fx = new Fixture();
        fx.Connections.Add(fx.Profile with { WriteUsername = "escrita", EncryptedWritePassword = fx.Vault.Encrypt("senha-escrita") });
        await fx.LoadAsync();
        Assert.Equal(0, fx.ShapeLoads);
        Assert.Contains("CLIENTES", Labels(await fx.CompleteAsync("SELECT * FROM |")));
        Assert.Contains("PRODUTOS", Labels(await fx.CompleteAsync("SELECT * FROM ESTOQUE.|")));
        Assert.Equal(["FECHA_MES"], Labels(await fx.CompleteAsync("CALL PK_VENDAS.|")));
        Assert.Equal(0, fx.ShapeLoads);

        var columns = await fx.CompleteAsync("SELECT c.| FROM CLIENTES c");
        Assert.Equal(["ID", "CPF"], Labels(columns)); // a masked column shows its name
        Assert.Equal(SqlSuggestionKind.KeyColumn, columns.Items[0].Kind);
        Assert.False(columns.IsIncomplete);
        Assert.Equal(1, fx.ShapeLoads);
        await fx.CompleteAsync("SELECT c.| FROM CLIENTES c");
        Assert.Equal(1, fx.ShapeLoads);

        Assert.Equal("p.CLIENTE_ID = c.ID", (await fx.CompleteAsync("SELECT * FROM CLIENTES c JOIN PEDIDOS p ON |")).Items[0].Insert);
        Assert.Empty(fx.Provider.Opened);
        Assert.All(fx.Requests, request => Assert.True(request.ReadOnly));
        Assert.All(fx.Requests, request => Assert.InRange(request.TimeoutSeconds, 1, 15));
        Assert.All(fx.Requests, request => Assert.InRange(request.MaxRows, 1, 30_000));
        Assert.All(fx.Plain.Calls, call => Assert.Equal(("leitura", "senha-leitura"), (call.Profile.Username, call.Password)));
        Assert.All(fx.Plain.Calls, call => Assert.Null(call.Profile.WriteUsername));
    }

    [Fact]
    public async Task Preparing_twice_loads_once()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        fx.Catalog.Prepare(fx.Profile.Id);
        await fx.CompleteAsync("SELECT * FROM |");
        Assert.Equal(1, fx.NameLoads);
    }

    [Fact]
    public async Task Typing_never_waits_for_the_names()
    {
        using var fx = new Fixture();
        var gate = new TaskCompletionSource();
        fx.Before = (_, token) => gate.Task.WaitAsync(token);
        fx.Catalog.Prepare(fx.Profile.Id);
        await WaitUntil(() => fx.Requests.Length == 1);
        var result = await fx.CompleteAsync("SELECT * FROM CLIENTES wh|").WaitAsync(RealLimit);
        Assert.Contains("where", Labels(result), StringComparer.OrdinalIgnoreCase);
        Assert.True(result.IsIncomplete);
        Assert.Empty(await fx.CheckAsync("SELECT * FROM NADA"));
        Assert.Single(await fx.CheckAsync("SELECT (1 FROM NADA"));
        gate.SetResult();
        await fx.WaitFor(ConsoleCatalogState.Loaded);
    }

    [Fact]
    public async Task Columns_that_take_long_are_not_waited_for()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        var gate = new TaskCompletionSource();
        fx.Before = (_, token) => gate.Task.WaitAsync(token);
        var asked = fx.CompleteAsync("SELECT c.| FROM CLIENTES c");
        await WaitUntil(() => fx.ShapeLoads == 1);
        for (var i = 0; !asked.IsCompleted && i < 10; i++)
        {
            await Task.Delay(50);
            fx.Time.Advance(TimeSpan.FromMilliseconds(500));
        }

        var result = await asked.WaitAsync(RealLimit);
        Assert.Empty(result.Items);
        Assert.True(result.IsIncomplete);

        // The same load serves the next question.
        gate.SetResult();
        Assert.Equal(["ID", "CPF"], Labels(await fx.CompleteAsync("SELECT c.| FROM CLIENTES c")));
        Assert.Equal(1, fx.ShapeLoads);
    }

    [Fact]
    public async Task A_question_can_be_cancelled_without_losing_the_load()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        var gate = new TaskCompletionSource();
        fx.Before = (_, token) => gate.Task.WaitAsync(token);
        using var cancel = new CancellationTokenSource();
        var asked = fx.CompleteAsync("SELECT c.| FROM CLIENTES c", cancel.Token);
        await WaitUntil(() => fx.ShapeLoads == 1);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        gate.SetResult();
        Assert.Equal(["ID", "CPF"], Labels(await fx.CompleteAsync("SELECT c.| FROM CLIENTES c")));
        Assert.Equal(1, fx.ShapeLoads);
    }

    [Fact]
    public async Task The_columns_of_the_text_are_loaded_ahead_in_batches()
    {
        using var fx = new Fixture();
        fx.Tables.AddRange(Enumerable.Range(0, 100).Select(i => $"T{i}"));
        await fx.LoadAsync();
        await fx.CheckAsync("SELECT * FROM " + string.Join(", ", Enumerable.Range(0, 50).Select(i => $"T{i}")));
        await WaitUntil(() => fx.ShapeLoads == 3);
        var sizes = fx.Requests.Where(request => Fixture.IsShape(request.Statements[0].Text)).Select(request => request.Parameters.Count / 2);
        Assert.Equal([10, 20, 20], sizes.Order());
        Assert.Equal(["ID", "CPF"], Labels(await fx.CompleteAsync("SELECT T49.| FROM T49")));
        Assert.Equal(3, fx.ShapeLoads);
    }

    [Fact]
    public async Task A_schema_that_did_not_fit_is_loaded_when_the_text_names_it()
    {
        using var fx = new Fixture { IsTruncated = true };
        await fx.LoadAsync();
        Assert.False(fx.Catalog.Peek(fx.Profile.Id)!.IsComplete("ESTOQUE"));
        Assert.Equal(["LOTES", "PRODUTOS"], Labels(await fx.CompleteAsync("SELECT * FROM ESTOQUE.|")).Order());
        Assert.True(fx.Catalog.Peek(fx.Profile.Id)!.IsComplete("ESTOQUE"));
        await fx.CompleteAsync("SELECT * FROM ESTOQUE.|");
        Assert.Equal(1, fx.Count(Fixture.IsSchema));
    }

    [Fact]
    public async Task Reload_reads_again_and_keeps_the_old_names_until_then()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        fx.Tables.Add("NOVA");
        var gate = new TaskCompletionSource();
        fx.Before = (_, token) => gate.Task.WaitAsync(token);
        fx.Catalog.Reload(fx.Profile.Id);
        await WaitUntil(() => fx.NameLoads == 2);
        var meanwhile = Labels(await fx.CompleteAsync("SELECT * FROM |"));
        Assert.Contains("CLIENTES", meanwhile);
        Assert.DoesNotContain("NOVA", meanwhile);
        gate.SetResult();
        await fx.WaitFor(ConsoleCatalogState.Loaded, 2);
        Assert.Contains("NOVA", Labels(await fx.CompleteAsync("SELECT * FROM |")));
        Assert.Equal([false, true], fx.Changes.Where(change => change.State == ConsoleCatalogState.Loaded).Select(change => change.Asked));
    }

    [Fact]
    public async Task Locking_the_vault_cancels_and_forgets()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        var cancelled = new TaskCompletionSource();
        fx.Before = async (_, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            await Task.Delay(Timeout.Infinite, token);
        };
        var asked = fx.CompleteAsync("SELECT c.| FROM CLIENTES c");
        await WaitUntil(() => fx.ShapeLoads == 1);
        fx.Vault.Lock();
        await cancelled.Task.WaitAsync(RealLimit);
        await asked.WaitAsync(RealLimit);
        Assert.Null(fx.Catalog.Peek(fx.Profile.Id));

        var before = fx.Requests.Length;
        fx.Catalog.Prepare(fx.Profile.Id);
        fx.Catalog.Reload(fx.Profile.Id);
        Assert.Empty((await fx.CompleteAsync("SELECT * FROM |")).Items);
        Assert.Empty(await fx.CheckAsync("SELECT ("));
        await Task.Delay(50);
        Assert.Equal(before, fx.Requests.Length);

        fx.Before = null;
        fx.Vault.State = VaultState.Unlocked;
        fx.Catalog.Prepare(fx.Profile.Id);
        await fx.WaitFor(ConsoleCatalogState.Loaded, 2);
    }

    [Fact]
    public async Task A_late_answer_does_not_bring_the_names_back()
    {
        using var fx = new Fixture();
        var gate = new TaskCompletionSource();
        fx.Before = (_, _) => gate.Task; // a driver that ignores the cancellation
        fx.Catalog.Prepare(fx.Profile.Id);
        await WaitUntil(() => fx.Requests.Length == 1);
        fx.Vault.Lock();
        gate.SetResult();
        await Task.Delay(50);
        Assert.Null(fx.Catalog.Peek(fx.Profile.Id));
        Assert.Empty(fx.Changes);
    }

    [Fact]
    public async Task A_failure_is_told_once_and_not_retried_while_typing()
    {
        using var fx = new Fixture();
        fx.Before = (_, _) => throw new FakeDbException("ORA-01017");
        fx.Catalog.Prepare(fx.Profile.Id);
        await fx.WaitFor(ConsoleCatalogState.Failed);
        fx.Catalog.Prepare(fx.Profile.Id);
        await fx.CompleteAsync("SELECT * FROM |");
        Assert.Empty(await fx.CheckAsync("SELECT * FROM NADA"));
        Assert.Equal(1, fx.NameLoads);
        Assert.Single(fx.Changes);

        // Not even later: a wrong password would lock the user out.
        fx.Time.Advance(TimeSpan.FromHours(1));
        await fx.CompleteAsync("SELECT * FROM |");
        Assert.Equal(1, fx.NameLoads);

        fx.Before = null;
        fx.Catalog.Prepare(fx.Profile.Id);
        await fx.WaitFor(ConsoleCatalogState.Loaded);
        Assert.Equal(2, fx.NameLoads);
    }

    [Fact]
    public async Task A_catalog_that_takes_too_long_is_a_failure()
    {
        using var fx = new Fixture();
        fx.Before = (_, token) => Task.Delay(Timeout.Infinite, token);
        fx.Catalog.Prepare(fx.Profile.Id);
        await WaitUntil(() => fx.Requests.Length == 1);
        fx.Time.Advance(TimeSpan.FromSeconds(21));
        await fx.WaitFor(ConsoleCatalogState.Failed);
    }

    [Fact]
    public async Task Another_address_or_user_starts_over_and_other_changes_do_not()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        fx.Connections.Add(fx.Profile with { Description = "outra", LastUsedAt = fx.Time.GetUtcNow() });
        await fx.CompleteAsync("SELECT * FROM |");
        Assert.Equal(1, fx.NameLoads);
        fx.Connections.Add(fx.Profile with { Username = "outro" });
        fx.Catalog.Prepare(fx.Profile.Id);
        await fx.WaitFor(ConsoleCatalogState.Loaded, 2);
        Assert.Equal(2, fx.NameLoads);
    }

    [Fact]
    public async Task Only_the_last_connections_are_kept()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        for (var i = 0; i < ConsoleCatalog.MaxConnections; i++)
        {
            var other = fx.Profile with { Id = Guid.NewGuid(), Name = $"VENDAS_{i}" };
            fx.Connections.Add(other);
            fx.Catalog.Prepare(other.Id);
            await fx.WaitFor(ConsoleCatalogState.Loaded, i + 2);
        }

        Assert.Null(fx.Catalog.Peek(fx.Profile.Id));
    }

    [Fact]
    public async Task A_missing_table_is_confirmed_by_the_database_before_it_is_marked()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        var problem = Assert.Single(await fx.CheckAsync("SELECT * FROM NADA"));
        Assert.Equal((SqlProblemKind.UnknownTable, 14, 18), (problem.Kind, problem.Start, problem.End));
        Assert.Equal(1, fx.Lookups);
        await fx.CheckAsync("SELECT * FROM NADA ");
        Assert.Equal(1, fx.Lookups);

        // Created by somebody else since the names were read, or a public synonym.
        fx.Existing.Add("OUTRA");
        Assert.Empty(await fx.CheckAsync("SELECT * FROM OUTRA"));
        Assert.Empty(await fx.CheckAsync("SELECT * FROM CLIENTES"));

        // "Does not exist" is not believed for ever.
        fx.Existing.Add("NADA");
        fx.Time.Advance(ConsoleCatalog.RetryAfter);
        Assert.Empty(await fx.CheckAsync("SELECT * FROM NADA"));
    }

    [Fact]
    public async Task No_mark_without_an_answer_or_with_names_missing()
    {
        using var fx = new Fixture { IsTruncated = true };
        await fx.LoadAsync();
        fx.Before = (sql, _) => Fixture.IsLookup(sql) ? throw new FakeDbException("ORA-03113") : Task.CompletedTask;
        Assert.Empty(await fx.CheckAsync("SELECT * FROM NADA"));
        fx.Before = (sql, token) => Fixture.IsSchema(sql) ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        Assert.Empty(await fx.CheckAsync("SELECT * FROM ESTOQUE.NADA"));
    }

    [Fact]
    public async Task A_write_that_another_user_runs_is_not_judged()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        Assert.Single(await fx.CheckAsync("DELETE FROM NADA"));
        fx.Connections.Add(fx.Profile with { WriteUsername = "escrita" });
        fx.Catalog.Prepare(fx.Profile.Id);
        await fx.WaitFor(ConsoleCatalogState.Loaded, 2);
        Assert.Empty(await fx.CheckAsync("DELETE FROM NADA"));
        Assert.Single(await fx.CheckAsync("SELECT * FROM NADA"));
    }

    [Fact]
    public async Task Nothing_is_judged_in_a_transaction_of_the_write_user()
    {
        using var fx = new Fixture();
        fx.Connections.Add(fx.Profile with { WriteUsername = "escrita", EncryptedWritePassword = fx.Vault.Encrypt("senha-escrita") });
        await fx.LoadAsync();
        Assert.Single(await fx.CheckAsync("SELECT * FROM NADA"));
        var ran = await fx.Service.ExecuteAsync(
            new ConsoleRequest { ConnectionId = fx.Profile.Id, Sql = "UPDATE CLIENTES SET ID = 1", Manual = true }, CancellationToken.None);
        Assert.True(ran.IsSuccess);

        Assert.Empty(await fx.CheckAsync("SELECT * FROM NADA"));
        Assert.Single(await fx.CheckAsync("SELECT ( FROM NADA"));

        await fx.Service.RollbackAsync();
        Assert.Single(await fx.CheckAsync("SELECT * FROM NADA"));
    }

    [Fact]
    public async Task Ddl_reloads_the_names()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        fx.Tables.Add("NOVA");
        var ran = await fx.Service.ExecuteAsync(
            new ConsoleRequest { ConnectionId = fx.Profile.Id, Sql = "CREATE TABLE NOVA (ID NUMBER)" }, CancellationToken.None);
        Assert.True(ran.IsSuccess);
        await fx.WaitFor(ConsoleCatalogState.Loaded, 2);
        Assert.Contains("NOVA", Labels(await fx.CompleteAsync("SELECT * FROM |")));
    }

    [Fact]
    public async Task With_ddl_pending_in_the_transaction_the_catalog_is_left_alone()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        var ran = await fx.Service.ExecuteAsync(
            new ConsoleRequest { ConnectionId = fx.Profile.Id, Sql = "CREATE TABLE NOVA (ID NUMBER)", Manual = true }, CancellationToken.None);
        Assert.True(ran.IsSuccess);
        var before = fx.Requests.Length;
        Assert.Empty(await fx.CheckAsync("SELECT * FROM NADA"));
        Assert.True((await fx.CompleteAsync("SELECT c.| FROM CLIENTES c")).IsIncomplete);
        fx.Catalog.Reload(fx.Profile.Id);
        await Task.Delay(50);
        Assert.Equal(before, fx.Requests.Length);

        fx.Tables.Add("NOVA");
        await fx.Service.CommitAsync();
        await WaitUntil(() => fx.Catalog.Peek(fx.Profile.Id)?.Find(["NOVA"]) is not null);

        // The commit can start the names over twice; a check caught in between marks nothing.
        var limit = DateTime.UtcNow + RealLimit;
        while ((await fx.CheckAsync("SELECT * FROM NADA")).Count == 0)
        {
            Assert.True(DateTime.UtcNow < limit, "Timed out.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_check_caught_by_a_reload_marks_nothing_and_does_not_throw()
    {
        using var fx = new Fixture();
        await fx.LoadAsync();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Before = (sql, token) =>
        {
            if (!Fixture.IsLookup(sql))
            {
                return Task.CompletedTask;
            }

            asked.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        };
        var check = fx.CheckAsync("SELECT * FROM NADA");
        await asked.Task.WaitAsync(RealLimit);
        fx.Catalog.Reload(fx.Profile.Id);
        Assert.Empty(await check.WaitAsync(RealLimit));
    }

    [Fact]
    public async Task An_unknown_connection_or_engine_gets_nothing()
    {
        using var fx = new Fixture();
        Assert.Empty((await fx.Catalog.CompleteAsync(Guid.NewGuid(), "SELECT * FROM ", 14, false, CancellationToken.None)).Items);
        fx.Connections.Add(fx.Profile with { Kind = (DatabaseKind)99 });
        Assert.Empty((await fx.CompleteAsync("SELECT * FROM |")).Items);
        Assert.Empty(await fx.CheckAsync("SELECT ("));
        Assert.Empty(fx.Requests);
    }

    [Theory]
    [InlineData(DatabaseKind.Oracle)]
    [InlineData(DatabaseKind.SqlServer)]
    [InlineData(DatabaseKind.PostgreSql)]
    [InlineData(DatabaseKind.MySql)]
    public void Every_catalog_query_is_a_plain_read_with_its_parameters(DatabaseKind kind)
    {
        var queries = ConsoleCatalogQueries.For(kind)!;
        var (shapes, shapeParameters) = queries.Shapes([("A", "B"), ("C", "D")]);
        IReadOnlyDictionary<string, object?> none = new Dictionary<string, object?>();
        var all = new[] { queries.Path, queries.Schemas, queries.PathNames, queries.OtherNames, queries.Members }
            .OfType<string>().Select(sql => (Sql: sql, Parameters: none))
            .Concat(shapes.Select(sql => (sql, shapeParameters)))
            .Append(queries.SchemaNames("A")).Append(queries.Exists(["A", "B"])).Append(queries.Exists(["B"]));
        foreach (var (sql, parameters) in all)
        {
            var analysis = new SqlAnalyzer().Analyze(sql, kind);
            Assert.True(analysis.IsReadOnly && analysis.Statements.Count == 1, sql + analysis.Error);
            var used = Regex.Matches(sql, "[:@](doorman_[a-z0-9]+)").Select(match => match.Groups[1].Value).Distinct();
            Assert.Equal(parameters.Keys.Order(), used.Order());
        }
    }
}
