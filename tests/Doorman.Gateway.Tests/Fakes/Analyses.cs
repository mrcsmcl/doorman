namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>Builders for <see cref="SqlAnalysis"/> values, deriving required permissions the way the analyzer does.</summary>
internal static class Analyses
{
    public static SqlStatement Statement(
        StatementKind kind,
        string text = "",
        bool rowLocking = false,
        bool selectInto = false,
        params string[] objects) =>
        new()
        {
            Text = text.Length == 0 ? kind.ToString() : text,
            Kind = kind,
            HasRowLocking = rowLocking,
            IsSelectInto = selectInto,
            ReferencedObjects = objects,
        };

    /// <summary>A valid analysis; permissions are derived from the statements.</summary>
    public static SqlAnalysis Of(params SqlStatement[] statements) =>
        new()
        {
            Statements = statements,
            RequiredPermissions = RequiredFor(statements),
        };

    /// <summary>A single plain read of the given objects.</summary>
    public static SqlAnalysis Read(string text, params string[] objects) =>
        Of(Statement(StatementKind.Select, text, objects: objects));

    /// <summary>An analysis the gateway must reject at step 7.</summary>
    public static SqlAnalysis Invalid(string error, BlockReason reason) =>
        new() { Error = error, ErrorReason = reason };

    private static IReadOnlySet<SqlPermission> RequiredFor(IReadOnlyList<SqlStatement> statements)
    {
        var permissions = new HashSet<SqlPermission>();
        foreach (var statement in statements)
        {
            switch (statement.Kind)
            {
                case StatementKind.Insert: permissions.Add(SqlPermission.Insert); break;
                case StatementKind.Update: permissions.Add(SqlPermission.Update); break;
                case StatementKind.Delete: permissions.Add(SqlPermission.Delete); break;
                case StatementKind.Merge: permissions.Add(SqlPermission.Merge); break;
                case StatementKind.Ddl: permissions.Add(SqlPermission.Ddl); break;
                case StatementKind.ProceduralBlock:
                case StatementKind.Execute: permissions.Add(SqlPermission.ProceduralCode); break;
            }

            if (statement.IsSelectInto)
            {
                permissions.Add(SqlPermission.Ddl);
            }

            if (statement.HasRowLocking)
            {
                permissions.Add(SqlPermission.RowLocking);
            }
        }

        if (statements.Count > 1)
        {
            permissions.Add(SqlPermission.MultipleStatements);
        }

        return permissions;
    }
}
