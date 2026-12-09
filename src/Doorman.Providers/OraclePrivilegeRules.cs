namespace Doorman.Providers;

/// <summary>Decides which Oracle privileges and roles let the user change data or structure.</summary>
internal static class OraclePrivilegeRules
{
    private static readonly string[] WriteVerbs = ["INSERT", "UPDATE", "DELETE", "CREATE", "ALTER", "DROP", "EXECUTE"];
    private static readonly string[] WriteRoles = ["DBA", "RESOURCE"];

    /// <summary>
    /// True for "&lt;VERB&gt; ANY ..." privileges (INSERT ANY TABLE, EXECUTE ANY PROCEDURE...) and for
    /// CREATE TABLE and CREATE PROCEDURE.
    /// </summary>
    public static bool IsWritePrivilege(string privilege)
    {
        var name = privilege.Trim().ToUpperInvariant();
        if (name is "CREATE TABLE" or "CREATE PROCEDURE")
        {
            return true;
        }

        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && words.Contains("ANY") && WriteVerbs.Contains(words[0]);
    }

    /// <summary>True for roles that grant write access in practice (DBA, RESOURCE).</summary>
    public static bool IsWriteRole(string role) => WriteRoles.Contains(role.Trim().ToUpperInvariant());
}
