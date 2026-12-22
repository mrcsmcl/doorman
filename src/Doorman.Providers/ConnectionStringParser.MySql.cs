using System.Globalization;
using System.Text.RegularExpressions;
using Doorman.Core;
using MySqlConnector;

namespace Doorman.Providers;

/// <summary>MySQL and MariaDB forms: URI (mysql://, mariadb://), JDBC and ADO.NET (MySqlConnector, Connector/NET).</summary>
public static partial class ConnectionStringParser
{
    private static readonly Regex MySqlUri = new(
        @"^(?<jdbc>jdbc:)?(?:mysql|mariadb)://(?<rest>[^(]*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>Keys that only the MySQL ADO.NET drivers have (blanks removed): they make an ADO.NET string a MySQL one.</summary>
    private static readonly HashSet<string> MySqlOnlyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "AllowPublicKeyRetrieval", "AllowUserVariables", "AllowZeroDateTime", "ConvertZeroDateTime", "AllowLoadLocalInfile", "CharSet",
        "CharacterSet", "TreatTinyAsBoolean", "UseAffectedRows", "GuidFormat", "OldGuids", "SslCa", "CACertificateFile",
        "NoBackslashEscapes", "AllowBatch", "UseCompression",
    };

    /// <summary>PostgreSQL keys that MySQL strings also have: they do not tell the two apart.</summary>
    private static readonly HashSet<string> SharedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "port", "ssl mode", "sslmode",
    };

    /// <summary>URI and JDBC properties → MySqlConnector keyword. Times in milliseconds and SSL are handled apart.</summary>
    private static readonly Dictionary<string, string> MySqlOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ssl-ca"] = "SSL CA",
        ["ssl_ca"] = "SSL CA",
        ["ssl-cert"] = "SSL Cert",
        ["ssl_cert"] = "SSL Cert",
        ["ssl-key"] = "SSL Key",
        ["ssl_key"] = "SSL Key",
        ["allowPublicKeyRetrieval"] = "Allow Public Key Retrieval",
        ["get-server-public-key"] = "Allow Public Key Retrieval",
        ["useCompression"] = "Use Compression",
        ["connect-timeout"] = "Connection Timeout",
        ["connect_timeout"] = "Connection Timeout",
    };

    /// <summary>mysql://[user[:password]@]host[:port][,host...][/database][?key=value&amp;...], percent-encoded; JDBC alike.</summary>
    private static ParsedConnection ParseMySqlUri(string rest, bool jdbc)
    {
        var questionMark = rest.IndexOf('?');
        var query = questionMark < 0 ? string.Empty : rest[(questionMark + 1)..];
        rest = questionMark < 0 ? rest : rest[..questionMark];

        var slash = rest.IndexOf('/');
        var authority = slash < 0 ? rest : rest[..slash];
        var database = slash < 0 ? null : Decode(rest[(slash + 1)..]);

        string? user = null;
        string? password = null;
        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            var userInfo = authority[..at];
            authority = authority[(at + 1)..];
            var colon = userInfo.IndexOf(':');
            user = Decode(colon < 0 ? userInfo : userInfo[..colon]);
            password = colon < 0 ? null : Decode(userInfo[(colon + 1)..]);
        }

        var candidates = new List<KeyValuePair<string, string>>();
        var ignored = new List<string>();
        string? sslMode = null;
        string? useSsl = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var key = Decode(equals < 0 ? pair : pair[..equals]) ?? string.Empty;
            var value = equals < 0 ? string.Empty : Decode(pair[(equals + 1)..]) ?? string.Empty;
            switch (key.ToLowerInvariant())
            {
                case "user":
                    user = value;
                    break;
                case "password":
                    password = value;
                    break;
                case "ssl-mode" or "sslmode" or "ssl_mode":
                    sslMode = MySqlSslModeOf(value);
                    if (sslMode is null)
                    {
                        ignored.Add(key);
                    }

                    break;
                case "usessl" or "requiressl" or "ssl":
                    useSsl = IsTrue(value) || value == "1" ? "Required" : "None";
                    break;
                case "connecttimeout" when jdbc
                    && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) && milliseconds > 0:
                    candidates.Add(new("Connection Timeout", Math.Max(1, milliseconds / 1000).ToString(CultureInfo.InvariantCulture)));
                    break;
                default:
                    if (MySqlOptions.TryGetValue(key, out var option))
                    {
                        candidates.Add(new(option, value));
                    }
                    else
                    {
                        ignored.Add(key);
                    }

                    break;
            }
        }

        if ((sslMode ?? useSsl) is { } mode)
        {
            candidates.Add(new("SSL Mode", mode));
        }

        return MySql(JoinHosts(SplitHosts(authority), null), database, user, password, candidates, ignored);
    }

    private static string? MySqlSslModeOf(string value) =>
        value.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant() switch
        {
            "disabled" or "disable" or "none" => "None",
            "preferred" or "prefer" => "Preferred",
            "required" or "require" or "trust" => "Required",
            "verifyca" => "VerifyCA",
            "verifyidentity" or "verifyfull" => "VerifyFull",
            _ => null,
        };

    /// <summary>
    /// An ADO.NET string of a MySQL driver: a key only they have, the port 3306, or "Server" with a separate port that is not
    /// PostgreSQL's (SQL Server and Oracle write the port in the server). "Server=x;Database=y;Uid=z;Pwd=w" alone is also a
    /// valid SQL Server string and stays one.
    /// </summary>
    private static bool IsMySqlAdo(Dictionary<string, string> values)
    {
        if (values.Keys.Any(key => MySqlOnlyKeys.Contains(key.Replace(" ", string.Empty, StringComparison.Ordinal))))
        {
            return true;
        }

        if (values.Keys.Any(key => PostgreSqlOnlyKeys.Contains(key) && !SharedKeys.Contains(key))
            || !values.TryGetValue("port", out var port))
        {
            return false;
        }

        return port.Trim() == "3306" || (values.ContainsKey("server") && port.Trim() != "5432");
    }

    private static ParsedConnection? ParseMySqlAdo(Dictionary<string, string> values)
    {
        string[] hostKeys = ["server", "host", "data source", "datasource", "address", "addr", "network address"];
        string[] portKeys = ["port"];
        string[] databaseKeys = ["database", "initial catalog"];
        string[] userKeys = ["user id", "userid", "username", "uid", "user name", "user"];
        string[] passwordKeys = ["password", "pwd"];

        var host = First(values, hostKeys);
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        var consumed = hostKeys.Concat(portKeys).Concat(databaseKeys).Concat(userKeys).Concat(passwordKeys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return MySql(
            JoinHosts(SplitHosts(host), First(values, portKeys)),
            First(values, databaseKeys),
            First(values, userKeys),
            First(values, passwordKeys),
            values.Where(pair => !consumed.Contains(pair.Key)).ToList(),
            []);
    }

    private static ParsedConnection MySql(
        string dataSource,
        string? database,
        string? user,
        string? password,
        List<KeyValuePair<string, string>> candidates,
        IReadOnlyList<string> alreadyIgnored)
    {
        var ignored = new List<string>(alreadyIgnored);
        var extras = ConnectionOptions.Filter<MySqlConnectionStringBuilder>(
            candidates, ignored, MySqlProvider.OwnFields, MySqlProvider.NotAllowed);
        return new ParsedConnection(
            DatabaseKind.MySql,
            dataSource,
            NullIfBlank(database),
            NullIfBlank(user),
            NullIfEmpty(password),
            false,
            false,
            extras,
            ignored);
    }
}
