namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>English messages addressed to the AI. They say what the user has to enable in Doorman.</summary>
internal static class GatewayMessages
{
    public const string VaultLocked = "Doorman is locked. Ask the user to unlock it.";

    public const string Paused = "Doorman is paused by the user. Ask the user to resume it.";

    public const string NoStatement = "No SQL statement was found in the text sent.";

    public const string RunQuerySingleSelect =
        "run_query accepts exactly one plain SELECT or WITH statement. " + CallsCountAsCode + " Use execute_sql for other statements; " +
        "the user may need to enable the matching permissions in Doorman.";

    public const string ExplainQuerySingleSelect =
        "explain_query accepts exactly one plain SELECT or WITH statement. The plan of other statements is not available. " +
        CallsCountAsCode;

    public const string DdlMustBeAlone =
        "DDL statements (CREATE, ALTER, DROP, TRUNCATE, RENAME, GRANT, REVOKE, COMMENT) must be sent alone, " +
        "in their own execute_sql call.";

    public const string ApprovalCancelled = "The request was cancelled while waiting for the user's approval.";

    public const string Cancelled = "The request was cancelled.";

    public const string Unexpected =
        "Doorman could not complete the request because of an internal error. The user can read the Doorman log.";

    public const string ClientReadOnly =
        "This client is read-only in Doorman: only plain SELECT or WITH statements are allowed. " +
        CallsCountAsCode + " The user can change it in Doorman, screen Clientes de IA.";

    public static string UnknownConnection(string name) =>
        $"No connection named '{name}' exists in Doorman. Call list_connections to see the connections you can use.";

    public static string ConnectionDisabled(string connection) =>
        $"Connection '{connection}' is disabled in Doorman. The user can enable it in Doorman.";

    public static string ClientNotAllowed(string connection) =>
        $"This client is not allowed to use connection '{connection}'. The user can allow it in Doorman.";

    public static string RateLimited(string connection, int maxPerMinute) =>
        $"Connection '{connection}' accepts at most {maxPerMinute} requests per minute. Wait a minute before trying again.";

    public static string ParseError(string? analysisError) =>
        string.IsNullOrWhiteSpace(analysisError) ? "The SQL could not be read." : analysisError;

    public static string StatementNotAllowed(StatementKind kind) =>
        $"Statements of kind '{kind}' are never allowed. Doorman manages transactions itself: " +
        "COMMIT, ROLLBACK, SAVEPOINT, SET TRANSACTION and ALTER SESSION are refused.";

    public static string SchemaNotAllowed(string connection, string objectName) =>
        $"The schema of '{objectName}' is not allowed on connection '{connection}'. " +
        "The user can change the allowed schemas in Doorman.";

    public static string TableBlocked(string connection, string objectName) =>
        $"Table '{objectName}' is blocked on connection '{connection}'. The user can change the blocked tables in Doorman.";

    /// <summary>The name is refused because a part is missing: a blocked table has that name in some schema (or database).</summary>
    public static string TableMayBeBlocked(string connection, string objectName)
    {
        var parts = objectName.Split('.');
        var (missing, form) = parts.Length < 2 || parts[^2].Length == 0
            ? ("schema", "SCHEMA.TABLE")
            : ("database", "DATABASE.SCHEMA.TABLE");
        return $"'{objectName}' does not say its {missing}, and a table with that name is blocked on connection '{connection}'. " +
            $"Write it as {form}: it runs if that table is not the blocked one. The user can change the blocked tables in Doorman.";
    }

    public static string PermissionDenied(string connection, SqlPermission permission) =>
        $"{OperationName(permission)} is not allowed on connection '{connection}'. " +
        (permission == SqlPermission.ProceduralCode ? CallsCountAsCode + " " : string.Empty) +
        "The user can enable it in Doorman, screen Permissões.";

    private const string CallsCountAsCode =
        "A statement that calls a package or a function that Doorman does not know to be harmless counts as code.";

    public static string ApprovalDenied(string connection) =>
        $"The user denied this request for connection '{connection}' in Doorman. " +
        "Do not retry it unless the user asks you to.";

    public static string ApprovalExpired(string connection) =>
        $"The approval request for connection '{connection}' expired without an answer. " +
        "Ask the user to approve it in Doorman, then try again.";

    public static string ApprovalDeniedAfterPreview(string connection) =>
        $"The user denied this request for connection '{connection}' in Doorman. Nothing was changed. " +
        "Do not retry it unless the user asks you to.";

    public static string ApprovalExpiredAfterPreview(string connection) =>
        $"The approval request for connection '{connection}' expired without an answer. Nothing was changed. " +
        "Ask the user to approve it in Doorman, then try again.";

    public const string ApprovalCancelledAfterPreview = "The request was cancelled while waiting for the user's approval. Nothing was changed.";

    public static string Timeout(string connection, int seconds) =>
        $"The query on connection '{connection}' did not finish within {seconds} seconds and was stopped. " +
        "The user can raise the timeout in Doorman.";

    public static string AffectedRowsLimitExceeded(string connection, int actual, int limit) =>
        $"The statements would affect {actual} rows, above the limit of {limit} for connection '{connection}'. " +
        "Everything was rolled back. The user can raise the limit in Doorman.";

    public static string DatabaseError(string connection, string databaseMessage) =>
        $"The database returned an error on connection '{connection}': {databaseMessage}";

    public const string ObjectNameRequired = "get_source needs the name of a view, procedure, function, package or trigger.";

    public static string ColumnPatternTooShort(int minimum) =>
        $"The pattern is too short. Use at least {minimum} characters besides '%' so the search is not too broad.";

    public static string ObjectNotFound(string objectName) =>
        $"No view, procedure, function, package or trigger named '{objectName}' was found, or it is not visible to the database user.";

    public static string SavedQueryNotFound(string name) =>
        $"No saved query named '{name}' is available to this client. Call list_saved_queries to see the saved queries you can run.";

    public static string SavedQueryConnectionMissing(string name) =>
        $"The connection of saved query '{name}' no longer exists in Doorman. The user can fix it in Doorman, screen Consultas salvas.";

    public static string SavedQueryMissingParameter(string query, string parameter) =>
        $"Saved query '{query}' needs the parameter '{parameter}'. Call list_saved_queries to see its parameters.";

    public static string SavedQueryUnknownParameter(string query, string parameter) =>
        $"Saved query '{query}' has no parameter named '{parameter}'. Call list_saved_queries to see its parameters.";

    public static string SavedQueryWrongType(string query, string parameter, SavedQueryParameterType type) =>
        $"Parameter '{parameter}' of saved query '{query}' must be {TypeDescription(type)}.";

    private static string TypeDescription(SavedQueryParameterType type) => type switch
    {
        SavedQueryParameterType.Number => "a number",
        SavedQueryParameterType.Date => "a date in the format yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss",
        _ => "text",
    };

    public static string TableNotFound(string table) =>
        $"Table '{table}' was not found or is not visible to the database user.";

    /// <summary>Upper snake case name of a permission, as used in the list_connections operations.</summary>
    public static string OperationName(SqlPermission permission)
    {
        var name = permission.ToString();
        var chars = new List<char>(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]))
            {
                chars.Add('_');
            }

            chars.Add(char.ToUpperInvariant(name[i]));
        }

        return new string(chars.ToArray());
    }
}
