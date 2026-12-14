using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Doorman.Mcp;

/// <summary>
/// The ten MCP tools of Doorman (docs/PLAN.md section 6). Every call is built into a
/// <see cref="ClientContext"/>, recorded by the activity monitor and then decided by <see cref="IQueryGateway"/>.
/// </summary>
[McpServerToolType]
public sealed class DoormanTools
{
    private readonly IQueryGateway _gateway;
    private readonly IActivityMonitor _activity;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the tool set. Resolved from the MCP server's dependency injection container.</summary>
    public DoormanTools(
        IQueryGateway gateway,
        IActivityMonitor activity,
        IHttpContextAccessor httpContextAccessor,
        TimeProvider timeProvider)
    {
        _gateway = gateway;
        _activity = activity;
        _httpContextAccessor = httpContextAccessor;
        _timeProvider = timeProvider;
    }

    /// <summary>Lists the connections this client may use.</summary>
    [McpServerTool(Name = "list_connections", Title = "List connections", ReadOnly = true)]
    [Description(
        "Lists the database connections this client may use in Doorman. Use the returned 'name' as the " +
        "'connection' argument of the other tools. Hosts, users and passwords are never returned. " +
        "'allowedOperations' lists what execute_sql may do on that connection. 'approvalRequired' lists " +
        "operations that wait for the user's approval in Doorman, which can take up to a few minutes. " +
        "'instructions' holds the user's notes about that connection; read them and follow them when you use it.")]
    public Task<CallToolResult> ListConnectionsAsync(McpServer server, CancellationToken cancellationToken) =>
        InvokeAsync(
            server,
            context => _gateway.ListConnectionsAsync(context, cancellationToken),
            (connections, _) => ResultShaper.Connections(connections));

    /// <summary>Lists tables and views of a connection.</summary>
    [McpServerTool(Name = "list_tables", Title = "List tables", ReadOnly = true)]
    [Description(
        "Lists tables and views of one connection, with schema, name, type and comment. Only schemas and " +
        "tables the user allowed in Doorman are shown. Returns at most 500 items.")]
    public Task<CallToolResult> ListTablesAsync(
        McpServer server,
        [Description("Connection name, as returned by list_connections.")] string connection,
        [Description("Optional schema (owner) name to restrict the list to.")] string? schema = null,
        [Description("Optional table name filter using SQL LIKE syntax, where % matches any text (for example 'CUST%').")]
        string? nameFilter = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.ListTablesAsync(context, connection, schema, nameFilter, cancellationToken),
            (tables, _) => ResultShaper.Tables(tables));

    /// <summary>Describes one table or view.</summary>
    [McpServerTool(Name = "describe_table", Title = "Describe table", ReadOnly = true)]
    [Description(
        "Describes one table or view: columns (type, length, nullability, comment), primary key, foreign " +
        "keys and indexes. Call it before writing SQL against a table.")]
    public Task<CallToolResult> DescribeTableAsync(
        McpServer server,
        [Description("Connection name, as returned by list_connections.")] string connection,
        [Description("Table or view name, either TABLE or SCHEMA.TABLE.")] string table,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.DescribeTableAsync(context, connection, table, cancellationToken),
            (description, _) => ResultShaper.Table(description));

    /// <summary>Finds columns by name.</summary>
    [McpServerTool(Name = "find_columns", Title = "Find columns", ReadOnly = true)]
    [Description(
        "Finds columns whose name matches a pattern, across the tables and views of one connection, with " +
        "schema, table, column and data type. Use it to locate where a piece of data lives before describe_table. " +
        "Only schemas and tables the user allowed in Doorman are shown. Returns at most 200 items; " +
        "'truncated' is true when there may be more, so use a more specific pattern or a schema.")]
    public Task<CallToolResult> FindColumnsAsync(
        McpServer server,
        [Description("Connection name, as returned by list_connections.")] string connection,
        [Description(
            "Column name pattern using SQL LIKE syntax, where % matches any text (for example '%CPF%'). " +
            "It needs at least 3 characters besides the %.")]
        string pattern,
        [Description("Optional schema (owner) name to restrict the search to.")] string? schema = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.FindColumnsAsync(context, connection, pattern, schema, cancellationToken),
            (columns, _) => ResultShaper.Columns(columns));

    /// <summary>Reads the source of a view, procedure, function, package or trigger.</summary>
    [McpServerTool(Name = "get_source", Title = "Get source", ReadOnly = true)]
    [Description(
        "Reads the source code of a view, procedure, function, package (specification and body) or trigger. " +
        "Returns at most 400 lines per call with 'totalLines'; when 'nextStartLine' is present, call again " +
        "with it as startLine to read on. Encrypted or wrapped code is reported with 'isEncrypted' and has no " +
        "lines. Objects in schemas or tables the user blocked in Doorman are refused.")]
    public Task<CallToolResult> GetSourceAsync(
        McpServer server,
        [Description("Connection name, as returned by list_connections.")] string connection,
        [Description("Object name, either NAME or SCHEMA.NAME.")] string @object,
        [Description("Optional first line to return, starting at 1. Default 1.")] int? startLine = null,
        [Description("Optional number of lines to return, from 1 to 400. Default 400.")] int? maxLines = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.GetSourceAsync(
                context, connection, @object, startLine ?? 1, maxLines ?? 400, cancellationToken),
            (source, _) => ResultShaper.Source(source));

    /// <summary>Runs exactly one read-only SELECT.</summary>
    [McpServerTool(Name = "run_query", Title = "Run query", ReadOnly = true)]
    [Description(
        "Runs exactly one read-only SELECT (or WITH ... SELECT) statement and returns the rows as JSON. " +
        "Any other statement is refused: use execute_sql for changes. Results may be truncated at the row " +
        "limit, and some columns are masked by Doorman (listed in 'maskedColumns'); do not guess masked " +
        "values. Reads can wait for the user's approval, which can take up to a few minutes.")]
    public Task<CallToolResult> RunQueryAsync(
        McpServer server,
        [Description("Connection name, as returned by list_connections.")] string connection,
        [Description("One SELECT or WITH query. Do not send a second statement.")] string sql,
        [Description("Optional row limit for this result. Doorman's own limit for the connection still applies.")]
        int? maxRows = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.RunQueryAsync(context, connection, sql, maxRows, cancellationToken),
            ResultShaper.QueryOutput);

    /// <summary>Returns the execution plan of one SELECT without running it.</summary>
    [McpServerTool(Name = "explain_query", Title = "Explain query", ReadOnly = true)]
    [Description(
        "Returns the execution plan of exactly one SELECT (or WITH ... SELECT) statement as text lines, " +
        "without running it. Same rules as run_query: other statements and blocked tables are refused. " +
        "It does not wait for approval. Use it to check indexes and join order before running a heavy query.")]
    public Task<CallToolResult> ExplainQueryAsync(
        McpServer server,
        [Description("Connection name, as returned by list_connections.")] string connection,
        [Description("One SELECT or WITH query. Do not send a second statement.")] string sql,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.ExplainQueryAsync(context, connection, sql, cancellationToken),
            ResultShaper.PlanOutput);

    /// <summary>Runs the statements the user allowed for the connection.</summary>
    [McpServerTool(Name = "execute_sql", Title = "Execute SQL", Destructive = true)]
    [Description(
        "Runs one or more SQL statements (SELECT, INSERT, UPDATE, DELETE, MERGE, DDL or procedural code) " +
        "on the connection, but only the operations the user allowed in Doorman for that connection. A " +
        "multi-statement batch runs in one transaction that is committed only if every statement succeeds. " +
        "Some operations wait for the user's approval, which can take up to a few minutes; the call is " +
        "refused if the user denies it or does not answer in time. Results may be truncated and some " +
        "columns masked.")]
    public Task<CallToolResult> ExecuteSqlAsync(
        McpServer server,
        [Description("Connection name, as returned by list_connections.")] string connection,
        [Description("The SQL statement or batch to run.")] string sql,
        [Description("Optional row limit for each result set returned by a SELECT.")] int? maxRows = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.ExecuteSqlAsync(context, connection, sql, maxRows, cancellationToken),
            (result, _) => ResultShaper.Execution(result));

    /// <summary>Lists the saved queries this client may run.</summary>
    [McpServerTool(Name = "list_saved_queries", Title = "List saved queries", ReadOnly = true)]
    [Description(
        "Lists the saved queries the user prepared in Doorman, with name, description, connection and " +
        "parameters (name, type text, number or date, whether required, default). Run one with " +
        "run_saved_query. The SQL itself is not shown. Only queries on connections this client may use are listed.")]
    public Task<CallToolResult> ListSavedQueriesAsync(
        McpServer server,
        [Description("Optional connection name, as returned by list_connections, to list only its saved queries.")]
        string? connection = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.ListSavedQueriesAsync(context, connection, cancellationToken),
            (queries, _) => ResultShaper.SavedQueries(queries));

    /// <summary>Runs a saved query by name with parameters.</summary>
    [McpServerTool(Name = "run_saved_query", Title = "Run saved query", Destructive = true)]
    [Description(
        "Runs a saved query by name, binding the parameters you pass (values are never pasted into the SQL). " +
        "The same rules as execute_sql apply: the connection's permissions, a read-only client and the user's " +
        "approval, which can take up to a few minutes unless the user switched it off for that query. " +
        "Results may be truncated and some columns masked. Numbers may be JSON numbers; dates are text as " +
        "yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss. A missing required parameter or a value of the wrong type is refused. " +
        "You cannot create or change saved queries.")]
    public Task<CallToolResult> RunSavedQueryAsync(
        McpServer server,
        [Description("Saved query name, as returned by list_saved_queries.")] string name,
        [Description("Values by parameter name, for example {\"CLIENT_ID\": 42}. Omit it when the query has no parameters.")]
        Dictionary<string, JsonElement>? parameters = null,
        CancellationToken cancellationToken = default) =>
        InvokeAsync(
            server,
            context => _gateway.RunSavedQueryAsync(
                context, name, ResultShaper.ToParameterValues(parameters), cancellationToken),
            (result, _) => ResultShaper.Execution(result));

    private async Task<CallToolResult> InvokeAsync<T>(
        McpServer server,
        Func<ClientContext, Task<GatewayResult<T>>> call,
        Func<T, long, JsonObject> shape)
    {
        var context = CreateContext(server);
        if (context is null)
        {
            // Fail closed: a call that cannot be tied to a client must never reach the gateway.
            return ResultShaper.Failure(
                "Blocked",
                nameof(BlockReason.ClientNotAllowed),
                null,
                "The request could not be matched to a client, so nothing was run.");
        }

        _activity.RecordClientActivity(context);

        var started = _timeProvider.GetTimestamp();
        GatewayResult<T> result;
        try
        {
            result = await call(context).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Driver messages can contain SQL or connection details, so only a generic message leaves the app.
            return ResultShaper.Failure(
                "Failed",
                null,
                null,
                "The database operation failed. The technical details are kept inside Doorman.");
        }

        var elapsedMs = (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
        return result.IsSuccess && result.Value is not null
            ? ResultShaper.Success(shape(result.Value, elapsedMs))
            : ResultShaper.Refused(result);
    }

    private ClientContext? CreateContext(McpServer server)
    {
        var http = _httpContextAccessor.HttpContext;
        if (http is null || http.Items[RequestCaller.ItemKey] is not RequestCaller caller)
        {
            return null;
        }

        var agent = server.ClientInfo;
        var registered = caller.Client;
        var sessionId = http.Request.Headers["Mcp-Session-Id"].ToString();

        return new ClientContext
        {
            ClientId = registered?.Id,
            Name = registered?.Name ?? agent?.Name ?? "Anonymous",
            AgentName = agent?.Name,
            AgentVersion = agent?.Version,
            SessionId = sessionId.Length == 0 ? null : sessionId,
            AllowedConnectionIds = registered?.AllowedConnectionIds ?? Array.Empty<Guid>(),
            ReadOnly = registered?.ReadOnly ?? false,
        };
    }
}
