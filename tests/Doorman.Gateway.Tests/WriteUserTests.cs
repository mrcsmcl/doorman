namespace Doorman.Gateway.Tests;

using System.Data.Common;
using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;

/// <summary>
/// Separate user for writes (phase 3.10): which credentials the provider gets on every path. Reads always as the
/// main user; writes, the preview and saved queries that write as the write user, and only after permission and
/// approval; without a write user, everything as before.
/// </summary>
public sealed class WriteUserTests
{
    private const string ReadSql = "SELECT * FROM T";
    private const string UpdateSql = "UPDATE T SET A = 1";
    private const string MainUser = "user";
    private const string MainPassword = "senha-leitura";
    private const string WriteUser = "IA_ESCRITA";
    private const string WritePassword = "senha-escrita";

    private static PermissionSet AllAllowed(bool requiresApproval = false) =>
        GatewayFixture.Permissions(Enum.GetValues<SqlPermission>().Select(permission => (permission, requiresApproval)).ToArray());

    /// <summary>A connection with a main user and, unless told otherwise, a write user; both passwords saved.</summary>
    private static ConnectionProfile AddConnection(
        GatewayFixture fx,
        DatabaseKind kind = DatabaseKind.Oracle,
        PermissionSet? permissions = null,
        ConnectionRules? rules = null,
        string? writeUser = WriteUser) =>
        fx.AddConnection(GatewayFixture.NewProfile(
            permissions: permissions ?? AllAllowed(),
            rules: rules,
            encryptedPassword: fx.Vault.Encrypt(MainPassword)) with
        {
            Kind = kind,
            WriteUsername = writeUser,
            EncryptedWritePassword = writeUser is null ? null : fx.Vault.Encrypt(WritePassword),
        });

    private static void AssertMainUser((string Method, ConnectionProfile Profile, string? Password) call)
    {
        Assert.Equal(MainUser, call.Profile.Username);
        Assert.Equal(MainPassword, call.Password);
        Assert.Null(call.Profile.WriteUsername);
        Assert.Null(call.Profile.EncryptedWritePassword);
    }

    private static void AssertWriteUser((string Method, ConnectionProfile Profile, string? Password) call)
    {
        Assert.Equal(WriteUser, call.Profile.Username);
        Assert.Equal(WritePassword, call.Password);
        Assert.False(call.Profile.UseWallet);
        Assert.False(call.Profile.UseWindowsAuthentication);
        Assert.Null(call.Profile.WriteUsername);
        Assert.Null(call.Profile.EncryptedWritePassword);
    }

    [Theory]
    [InlineData(DatabaseKind.Oracle)]
    [InlineData(DatabaseKind.SqlServer)]
    public async Task Reads_run_as_the_main_user_and_writes_as_the_write_user(DatabaseKind kind)
    {
        var fx = new GatewayFixture();
        var profile = AddConnection(fx, kind);
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        Assert.True((await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default)).IsSuccess);
        Assert.True((await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default)).IsSuccess);
        Assert.True((await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default)).IsSuccess);

        Assert.Equal(3, fx.Provider.Calls.Count);
        AssertMainUser(fx.Provider.Calls[0]);
        AssertMainUser(fx.Provider.Calls[1]);
        AssertWriteUser(fx.Provider.Calls[2]);
        Assert.All(fx.Provider.Calls, call =>
        {
            Assert.Equal(kind, call.Profile.Kind);
            Assert.Equal(profile.DataSource, call.Profile.DataSource);
            Assert.Equal(profile.Id, call.Profile.Id);
        });
        Assert.True(fx.Provider.Requests[1].ReadOnly);
        Assert.False(fx.Provider.Requests[2].ReadOnly);
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("delete")]
    [InlineData("merge")]
    [InlineData("ddl")]
    [InlineData("block")]
    [InlineData("exec")]
    [InlineData("select-for-update")]
    [InlineData("select-into")]
    [InlineData("select-then-update")]
    public async Task Anything_but_a_plain_read_runs_as_the_write_user(string shape)
    {
        var fx = new GatewayFixture();
        AddConnection(fx);
        var sql = "SQL " + shape;
        var analysis = shape switch
        {
            "insert" => Analyses.Of(Analyses.Statement(StatementKind.Insert, sql, objects: "T")),
            "delete" => Analyses.Of(Analyses.Statement(StatementKind.Delete, sql, objects: "T")),
            "merge" => Analyses.Of(Analyses.Statement(StatementKind.Merge, sql, objects: "T")),
            "ddl" => Analyses.Of(Analyses.Statement(StatementKind.Ddl, sql, objects: "T")),
            "block" => Analyses.Of(Analyses.Statement(StatementKind.ProceduralBlock, sql)),
            "exec" => Analyses.Of(Analyses.Statement(StatementKind.Execute, sql)),
            "select-for-update" => Analyses.Of(Analyses.Statement(StatementKind.Select, sql, rowLocking: true, objects: "T")),
            "select-into" => Analyses.Of(Analyses.Statement(StatementKind.Select, sql, selectInto: true, objects: "T")),
            _ => Analyses.Of(
                Analyses.Statement(StatementKind.Select, "SELECT 1", objects: "T"),
                Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")),
        };
        fx.Analyzer.Register(sql, analysis);

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", sql, null, default);

        Assert.True(result.IsSuccess);
        AssertWriteUser(Assert.Single(fx.Provider.Calls));
        Assert.False(Assert.Single(fx.Provider.Requests).ReadOnly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Without_a_write_user_writes_keep_the_main_user(string? writeUser)
    {
        var fx = new GatewayFixture();
        AddConnection(fx, writeUser: writeUser);
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);

        Assert.True(result.IsSuccess);
        var call = Assert.Single(fx.Provider.Calls);
        Assert.Equal(MainUser, call.Profile.Username);
        Assert.Equal(MainPassword, call.Password);
    }

    [Fact]
    public async Task The_write_password_is_decrypted_only_after_approval_and_never_after_a_denial()
    {
        var fx = new GatewayFixture();
        AddConnection(fx, permissions: AllAllowed(requiresApproval: true));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        var requested = GatewayFixture.WaitForRequest(fx.Approvals);
        var denied = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);
        var first = await requested;
        Assert.Equal(0, fx.Vault.DecryptCalls);
        fx.Approvals.Resolve(first.Id, approved: false);
        Assert.Equal(BlockReason.ApprovalDenied, (await denied).Reason);
        Assert.Equal(0, fx.Vault.DecryptCalls);
        Assert.Empty(fx.Provider.Calls);

        requested = GatewayFixture.WaitForRequest(fx.Approvals);
        var approved = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);
        var second = await requested;
        Assert.Equal(0, fx.Vault.DecryptCalls);
        fx.Approvals.Resolve(second.Id, approved: true);

        Assert.True((await approved).IsSuccess);
        Assert.Equal(1, fx.Vault.DecryptCalls);
        AssertWriteUser(Assert.Single(fx.Provider.Calls));
    }

    [Fact]
    public async Task Approved_reads_stay_with_the_main_user()
    {
        var fx = new GatewayFixture();
        AddConnection(fx, rules: new ConnectionRules { RequireApprovalForReads = true });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));

        var requested = GatewayFixture.WaitForRequest(fx.Approvals);
        var pending = fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);
        fx.Approvals.Resolve((await requested).Id, approved: true);

        Assert.True((await pending).IsSuccess);
        AssertMainUser(Assert.Single(fx.Provider.Calls));
    }

    [Fact]
    public async Task The_write_preview_runs_as_the_write_user()
    {
        var fx = new GatewayFixture();
        AddConnection(
            fx,
            permissions: AllAllowed(requiresApproval: true),
            rules: new ConnectionRules { PreviewWritesBeforeApproval = true });
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        fx.Provider.Result = new ExecutionResult
        {
            Statements = [new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = 2 }],
        };

        var requested = GatewayFixture.WaitForRequest(fx.Approvals);
        var pending = fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);
        var request = await requested;
        Assert.Equal(2, request.PreviewAffectedRows);
        fx.Approvals.Resolve(request.Id, approved: true);

        Assert.True((await pending).Value!.Committed);
        var preview = fx.Provider.Calls.First(call => call.Method == nameof(IDatabaseProvider.ExecuteWithConfirmationAsync));
        AssertWriteUser(preview);
        Assert.All(fx.Provider.Calls, AssertWriteUser);
    }

    [Theory]
    [InlineData(StatementKind.Select, false, false)]
    [InlineData(StatementKind.Update, false, true)]
    [InlineData(StatementKind.Update, true, true)]
    public async Task Saved_queries_read_as_the_main_user_and_write_as_the_write_user(
        StatementKind kind, bool skipApproval, bool expectWriteUser)
    {
        var fx = new GatewayFixture();
        var profile = AddConnection(fx, permissions: AllAllowed(requiresApproval: skipApproval));
        var sql = kind == StatementKind.Select ? "SELECT * FROM T WHERE ID = :ID" : "UPDATE T SET A = 0 WHERE ID = :ID";
        fx.Analyzer.Register(sql, Analyses.Of(Analyses.Statement(kind, sql, objects: "T")));
        fx.SavedQueries.Save(new SavedQuery
        {
            Name = "CONSULTA",
            ConnectionId = profile.Id,
            Sql = sql,
            Parameters = [new SavedQueryParameter { Name = "ID", Type = SavedQueryParameterType.Number }],
            SkipApproval = skipApproval,
            ApprovedSqlHash = skipApproval ? SavedQueryBinder.HashSql(sql) : null,
        });

        var result = await fx.Gateway.RunSavedQueryAsync(
            GatewayFixture.NewClient(), "CONSULTA", new Dictionary<string, object?> { ["ID"] = 7L }, default);

        Assert.True(result.IsSuccess);
        Assert.Empty(fx.Approvals.Pending);
        var call = Assert.Single(fx.Provider.Calls);
        if (expectWriteUser)
        {
            AssertWriteUser(call);
        }
        else
        {
            AssertMainUser(call);
        }
    }

    [Fact]
    public async Task Explain_and_the_catalog_tools_use_the_main_user_only()
    {
        var fx = new GatewayFixture();
        AddConnection(fx);
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        var client = GatewayFixture.NewClient();

        await fx.Gateway.ExplainQueryAsync(client, "VENDAS_DEV", ReadSql, default);
        await fx.Gateway.ListTablesAsync(client, "VENDAS_DEV", null, null, default);
        await fx.Gateway.DescribeTableAsync(client, "VENDAS_DEV", "T", default);
        await fx.Gateway.FindColumnsAsync(client, "VENDAS_DEV", "%CPF%", null, default);
        await fx.Gateway.GetSourceAsync(client, "VENDAS_DEV", "PROC_X", 1, 100, default);

        Assert.Equal(
            [
                nameof(IDatabaseProvider.ExplainAsync),
                nameof(IDatabaseProvider.ListTablesAsync),
                nameof(IDatabaseProvider.DescribeTableAsync),
                nameof(IDatabaseProvider.FindColumnsAsync),
                nameof(IDatabaseProvider.GetSourceAsync),
            ],
            fx.Provider.Calls.Select(call => call.Method));
        Assert.All(fx.Provider.Calls, AssertMainUser);
    }

    [Fact]
    public async Task A_read_only_client_never_reaches_the_write_user()
    {
        var fx = new GatewayFixture();
        AddConnection(fx);
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        var result = await fx.Gateway.ExecuteSqlAsync(
            GatewayFixture.NewClient("Cursor") with { ReadOnly = true }, "VENDAS_DEV", UpdateSql, null, default);

        Assert.Equal(BlockReason.ClientReadOnly, result.Reason);
        Assert.Empty(fx.Provider.Calls);
        Assert.Equal(0, fx.Vault.DecryptCalls);
    }

    [Fact]
    public async Task A_write_without_permission_never_reaches_the_write_user()
    {
        var fx = new GatewayFixture();
        AddConnection(fx, permissions: PermissionSet.ReadOnly);
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);

        Assert.Equal(BlockReason.PermissionDenied, result.Reason);
        Assert.Empty(fx.Provider.Calls);
        Assert.Equal(0, fx.Vault.DecryptCalls);
    }

    [Fact]
    public async Task Wallet_main_user_reads_with_the_wallet_and_writes_with_the_write_password()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: AllAllowed(), useWallet: true) with
        {
            DataSource = "ESTOQUE_HML",
            WriteUsername = WriteUser,
            EncryptedWritePassword = fx.Vault.Encrypt(WritePassword),
        });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);
        await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);

        var read = fx.Provider.Calls[0];
        Assert.True(read.Profile.UseWallet);
        Assert.Null(read.Password);
        Assert.Null(read.Profile.EncryptedWritePassword);
        var write = fx.Provider.Calls[1];
        AssertWriteUser(write);
        Assert.Equal("ESTOQUE_HML", write.Profile.DataSource);
    }

    [Fact]
    public async Task Windows_login_main_user_writes_with_the_write_login()
    {
        var fx = new GatewayFixture();
        fx.AddConnection(GatewayFixture.NewProfile(permissions: AllAllowed()) with
        {
            Kind = DatabaseKind.SqlServer,
            DataSource = "sqlhost",
            Database = "ESTOQUE",
            Username = null,
            UseWindowsAuthentication = true,
            WriteUsername = WriteUser,
            EncryptedWritePassword = fx.Vault.Encrypt(WritePassword),
        });
        fx.Analyzer.Register(ReadSql, Analyses.Read(ReadSql, "T"));
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));

        await fx.Gateway.RunQueryAsync(GatewayFixture.NewClient(), "VENDAS_DEV", ReadSql, null, default);
        await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);

        var read = fx.Provider.Calls[0];
        Assert.True(read.Profile.UseWindowsAuthentication);
        Assert.Null(read.Profile.Username);
        Assert.Null(read.Password);
        var write = fx.Provider.Calls[1];
        AssertWriteUser(write);
        Assert.Equal("ESTOQUE", write.Profile.Database);
    }

    /// <summary>
    /// What Doorman itself adds never names the write user nor carries its password. The database message is passed
    /// on as it is (as for the main user), so a real login error can still name the login: this one does not.
    /// </summary>
    [Fact]
    public async Task Doorman_adds_neither_the_write_user_nor_its_password_to_history_or_tool_output()
    {
        var fx = new GatewayFixture();
        AddConnection(fx);
        fx.Analyzer.Register(UpdateSql, Analyses.Of(Analyses.Statement(StatementKind.Update, UpdateSql, objects: "T")));
        fx.Provider.OnExecute = (_, _) => throw new FakeDbException("ORA-01031: insufficient privileges");

        var result = await fx.Gateway.ExecuteSqlAsync(GatewayFixture.NewClient(), "VENDAS_DEV", UpdateSql, null, default);

        Assert.Equal(BlockReason.DatabaseError, result.Reason);
        Assert.DoesNotContain(WritePassword, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(WriteUser, result.Message, StringComparison.Ordinal);
        var entry = Assert.Single(fx.History.Entries);
        var stored = string.Join(
            "|",
            entry.ConnectionName,
            entry.ReasonDetail,
            entry.EncryptedSql is null ? "" : fx.Vault.Decrypt(entry.EncryptedSql),
            entry.EncryptedError is null ? "" : fx.Vault.Decrypt(entry.EncryptedError));
        Assert.DoesNotContain(WritePassword, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(WriteUser, stored, StringComparison.Ordinal);
    }

    [Fact]
    public void Effective_profiles_keep_everything_but_the_credentials()
    {
        var profile = new ConnectionProfile
        {
            Name = "VENDAS_DEV",
            Kind = DatabaseKind.Oracle,
            DataSource = "ESTOQUE_HML",
            ExtraOptions = "Statement Cache Size=10",
            Username = null,
            UseWallet = true,
            WriteUsername = "  " + WriteUser + " ",
            EncryptedWritePassword = [1, 2, 3],
            Rules = new ConnectionRules { MaxRows = 7 },
        };

        var reads = ConnectionCredentials.ForReads(profile);
        var writes = ConnectionCredentials.ForWrites(profile);

        Assert.Equal(profile with { WriteUsername = null, EncryptedWritePassword = null }, reads);
        Assert.Equal(WriteUser, writes.Username);
        Assert.Equal(new byte[] { 1, 2, 3 }, writes.EncryptedPassword);
        Assert.False(writes.UseWallet);
        Assert.Equal(profile.Id, writes.Id);
        Assert.Equal("ESTOQUE_HML", writes.DataSource);
        Assert.Equal("Statement Cache Size=10", writes.ExtraOptions);
        Assert.Equal(7, writes.Rules.MaxRows);
        Assert.Same(reads, ConnectionCredentials.For(reads, readOnly: false));
        Assert.True(ConnectionCredentials.HasWriteUser(profile));
        Assert.False(ConnectionCredentials.HasWriteUser(reads));
    }

    private sealed class FakeDbException(string message) : DbException(message);
}
