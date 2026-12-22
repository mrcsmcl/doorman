using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Doorman.Core;
using Microsoft.Data.SqlClient;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers;

/// <summary>What a pasted connection string says, ready to fill the connection form.</summary>
/// <param name="Kind">Oracle, SQL Server, PostgreSQL or MySQL, detected from the format.</param>
/// <param name="DataSource">
/// Oracle: EZConnect, descriptor or alias. SQL Server: "server", "server\instance" or "server,port".
/// PostgreSQL and MySQL: "host", "host:port" or a comma-separated list of them.
/// </param>
/// <param name="Database">SQL Server initial catalog, PostgreSQL or MySQL database.</param>
/// <param name="Username">User, when the string has one.</param>
/// <param name="Password">Password, when the string has one. Goes straight to the password box; never shown or logged.</param>
/// <param name="UseWindowsAuthentication">SQL Server integrated security.</param>
/// <param name="UseWallet">Oracle "User Id=/": the credential comes from the wallet.</param>
/// <param name="ExtraOptions">Options without a field of their own ("key=value;...").</param>
/// <param name="IgnoredOptions">Names (never values) of options the provider does not know.</param>
public sealed record ParsedConnection(
    DatabaseKind Kind,
    string DataSource,
    string? Database,
    string? Username,
    string? Password,
    bool UseWindowsAuthentication,
    bool UseWallet,
    string ExtraOptions,
    IReadOnlyList<string> IgnoredOptions)
{
    // The generated ToString would print the password: print the harmless members only.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind).Append(", DataSource = ").Append(DataSource);
        return true;
    }
}

/// <summary>
/// Reads the connection strings people copy from other tools: Oracle EZConnect and descriptor, ADO.NET (Oracle,
/// SQL Server, Npgsql and MySQL), JDBC (Oracle, SQL Server, PostgreSQL, MySQL), the PostgreSQL and MySQL URIs
/// (postgresql://, mysql://) and PostgreSQL's keyword (host=... dbname=...) form. Pure text work: nothing is connected, logged or stored.
/// </summary>
public static partial class ConnectionStringParser
{
    private static readonly Regex EzConnect = new(
        @"^(?://)?(?<host>\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9_.\-]+)(?::(?<port>\d{1,5}))?/(?<service>[A-Za-z0-9_.$#\-]+)(?:[:/?].*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JdbcOracle = new(
        @"^jdbc:oracle:(?:thin|oci|oci8):(?<credentials>[^@]*)@(?<rest>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex JdbcOracleSid = new(
        @"^(?<host>\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9_.\-]+):(?<port>\d{1,5}):(?<sid>[A-Za-z0-9_.$#\-]+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JdbcSqlServer = new(
        @"^jdbc:sqlserver://(?<server>[^;]*)(?:;(?<properties>.*))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex AdoKey = new(
        @"^[A-Za-z][A-Za-z0-9 _.\-]*=", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SqlServerOnlyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "initial catalog", "database", "integrated security", "trusted_connection", "trusted connection", "encrypt",
        "trustservercertificate", "multipleactiveresultsets", "application name", "server", "attachdbfilename",
        "applicationintent", "multisubnetfailover", "workstation id",
    };

    private static readonly HashSet<string> OracleOnlyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "dba privilege", "statement cache size", "min pool size", "tns_admin", "wallet_location",
    };

    private static readonly string[] DataSourceKeys = ["data source", "server", "address", "addr", "network address"];
    private static readonly string[] UserKeys = ["user id", "uid", "user", "username"];
    private static readonly string[] PasswordKeys = ["password", "pwd"];
    private static readonly string[] DatabaseKeys = ["initial catalog", "database"];
    private static readonly string[] IntegratedKeys = ["integrated security", "trusted_connection", "trusted connection"];

    /// <summary>JDBC SQL Server property → ADO.NET keyword, for the options that have an equivalent.</summary>
    private static readonly Dictionary<string, string> JdbcSqlServerOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["encrypt"] = "Encrypt",
        ["trustServerCertificate"] = "TrustServerCertificate",
        ["applicationName"] = "Application Name",
        ["loginTimeout"] = "Connect Timeout",
        ["multiSubnetFailover"] = "MultiSubnetFailover",
        ["applicationIntent"] = "ApplicationIntent",
        ["hostNameInCertificate"] = "HostNameInCertificate",
    };

    /// <summary>Null when the text is not a connection string in one of the supported formats.</summary>
    public static ParsedConnection? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (PostgreSqlUri.Match(trimmed) is { Success: true } uri)
        {
            return ParsePostgreSqlUri(uri.Groups["rest"].Value, jdbc: uri.Groups["jdbc"].Success);
        }

        if (MySqlUri.Match(trimmed) is { Success: true } mySqlUri)
        {
            return ParseMySqlUri(mySqlUri.Groups["rest"].Value, jdbc: mySqlUri.Groups["jdbc"].Success);
        }

        if (trimmed.StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase))
        {
            return ParseJdbc(trimmed);
        }

        if (trimmed[0] == '(')
        {
            return Descriptor(trimmed);
        }

        if (!trimmed.Contains(';') && ParsePostgreSqlKeywords(trimmed) is { } keywords)
        {
            return keywords;
        }

        if (AdoKey.IsMatch(trimmed))
        {
            return ParseAdo(trimmed);
        }

        var ez = EzConnect.Match(trimmed);
        return ez.Success ? Oracle(EzText(ez)) : null;
    }

    private static ParsedConnection? Descriptor(string text) =>
        TnsCatalog.NormalizeDescriptor(text) is { } descriptor ? Oracle(descriptor) : null;

    private static ParsedConnection Oracle(
        string dataSource, string? user = null, string? password = null, bool wallet = false, string extras = "", IReadOnlyList<string>? ignored = null) =>
        new(DatabaseKind.Oracle, dataSource, null, user, password, false, wallet, extras, ignored ?? []);

    private static string EzText(Match ez)
    {
        var port = ez.Groups["port"].Success ? ":" + ez.Groups["port"].Value : "";
        return ez.Groups["host"].Value + port + "/" + ez.Groups["service"].Value;
    }

    // ----- JDBC -----

    private static ParsedConnection? ParseJdbc(string text)
    {
        var oracle = JdbcOracle.Match(text);
        if (oracle.Success)
        {
            return ParseJdbcOracle(oracle.Groups["credentials"].Value.Trim(), oracle.Groups["rest"].Value.Trim());
        }

        var sqlServer = JdbcSqlServer.Match(text);
        return sqlServer.Success
            ? ParseJdbcSqlServer(sqlServer.Groups["server"].Value.Trim(), sqlServer.Groups["properties"].Value)
            : null;
    }

    private static ParsedConnection? ParseJdbcOracle(string credentials, string rest)
    {
        string? user = null;
        string? password = null;
        var wallet = false;
        if (credentials == "/")
        {
            wallet = true;
        }
        else if (credentials.Length > 0)
        {
            var slash = credentials.IndexOf('/');
            user = slash < 0 ? credentials : credentials[..slash];
            password = slash < 0 || slash == credentials.Length - 1 ? null : credentials[(slash + 1)..];
            user = user.Length == 0 ? null : user;
        }

        string? dataSource = null;
        if (rest[0] == '(')
        {
            dataSource = TnsCatalog.NormalizeDescriptor(rest);
        }
        else
        {
            var ez = EzConnect.Match(rest);
            var sid = JdbcOracleSid.Match(rest);
            if (ez.Success)
            {
                dataSource = EzText(ez);
            }
            else if (sid.Success)
            {
                dataSource = SidDescriptor(sid.Groups["host"].Value, sid.Groups["port"].Value, sid.Groups["sid"].Value);
            }
            else if (TnsLocator.IsAlias(rest))
            {
                dataSource = rest;
            }
        }

        return dataSource is null ? null : Oracle(dataSource, user, password, wallet);
    }

    private static string SidDescriptor(string host, string port, string sid) =>
        $"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST={host})(PORT={port}))(CONNECT_DATA=(SID={sid})))";

    private static ParsedConnection? ParseJdbcSqlServer(string server, string properties)
    {
        if (server.Length == 0)
        {
            return null;
        }

        string? port = null;
        var colon = server.LastIndexOf(':');
        if (colon > 0 && server[(colon + 1)..].All(char.IsAsciiDigit) && colon < server.Length - 1)
        {
            port = server[(colon + 1)..];
            server = server[..colon];
        }

        var dataSource = port is null ? server : server + "," + port;
        string? database = null;
        string? user = null;
        string? password = null;
        var windows = false;
        var candidates = new List<KeyValuePair<string, string>>();
        var ignored = new List<string>();
        foreach (var (key, value) in SplitProperties(properties))
        {
            switch (key.ToLowerInvariant())
            {
                case "databasename" or "database":
                    database = value;
                    break;
                case "user" or "username":
                    user = value;
                    break;
                case "password":
                    password = value;
                    break;
                case "integratedsecurity":
                    windows = IsTrue(value);
                    break;
                case "servername":
                    break;
                default:
                    if (JdbcSqlServerOptions.TryGetValue(key, out var ado))
                    {
                        candidates.Add(new(ado, value));
                    }
                    else
                    {
                        ignored.Add(key);
                    }

                    break;
            }
        }

        var extras = ConnectionOptions.Filter<SqlConnectionStringBuilder>(candidates, ignored);
        return SqlServer(dataSource, database, user, password, windows, extras, ignored);
    }

    private static ParsedConnection SqlServer(
        string dataSource, string? database, string? user, string? password, bool windows, string extras, IReadOnlyList<string> ignored) =>
        new(
            DatabaseKind.SqlServer,
            dataSource,
            string.IsNullOrWhiteSpace(database) ? null : database,
            windows ? null : user,
            windows ? null : password,
            windows,
            false,
            extras,
            ignored);

    // ----- ADO.NET -----

    private static ParsedConnection? ParseAdo(string text)
    {
        var parsed = new DbConnectionStringBuilder();
        try
        {
            parsed.ConnectionString = text;
        }
        catch (ArgumentException)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in parsed.Keys)
        {
            values[key] = Convert.ToString(parsed[key], CultureInfo.InvariantCulture) ?? "";
        }

        if (IsMySqlAdo(values))
        {
            return ParseMySqlAdo(values);
        }

        var dataSource = First(values, DataSourceKeys);
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            return values.Keys.Any(PostgreSqlOnlyKeys.Contains) ? ParsePostgreSqlAdo(values) : null;
        }

        var user = First(values, UserKeys);
        var password = First(values, PasswordKeys);
        var database = First(values, DatabaseKeys);
        var integrated = First(values, IntegratedKeys);
        var consumed = DataSourceKeys.Concat(UserKeys).Concat(PasswordKeys).Concat(DatabaseKeys).Concat(IntegratedKeys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remaining = values
            .Where(pair => !consumed.Contains(pair.Key))
            .Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value))
            .ToList();

        if (values.Keys.Any(PostgreSqlOnlyKeys.Contains))
        {
            return ParsePostgreSqlAdo(values);
        }

        var kind = DetectKind(values, dataSource, integrated);
        var ignored = new List<string>();
        if (kind == DatabaseKind.SqlServer)
        {
            var windows = IsTrue(integrated) || string.Equals(integrated, "sspi", StringComparison.OrdinalIgnoreCase);
            var extras = ConnectionOptions.Filter<SqlConnectionStringBuilder>(remaining, ignored);
            return SqlServer(dataSource.Trim(), database, NullIfBlank(user), NullIfEmpty(password), windows, extras, ignored);
        }

        string? oracleSource;
        var wallet = user is "/";
        var trimmedSource = dataSource.Trim();
        if (trimmedSource.StartsWith('('))
        {
            oracleSource = TnsCatalog.NormalizeDescriptor(trimmedSource);
        }
        else
        {
            var ez = EzConnect.Match(trimmedSource);
            oracleSource = ez.Success ? EzText(ez) : trimmedSource;
        }

        if (oracleSource is null)
        {
            return null;
        }

        var oracleExtras = ConnectionOptions.Filter<OracleConnectionStringBuilder>(remaining, ignored);
        return Oracle(
            oracleSource,
            wallet ? null : NullIfBlank(user),
            wallet ? null : NullIfEmpty(password),
            wallet,
            oracleExtras,
            ignored);
    }

    private static DatabaseKind DetectKind(Dictionary<string, string> values, string dataSource, string? integrated)
    {
        if (values.Keys.Any(OracleOnlyKeys.Contains))
        {
            return DatabaseKind.Oracle;
        }

        if (values.Keys.Any(SqlServerOnlyKeys.Contains) || string.Equals(integrated, "sspi", StringComparison.OrdinalIgnoreCase))
        {
            return DatabaseKind.SqlServer;
        }

        var source = dataSource.Trim();
        if (source.StartsWith('(') || source.Contains('/'))
        {
            return DatabaseKind.Oracle;
        }

        return source.Contains('\\') || source.Contains(',') || source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)
            ? DatabaseKind.SqlServer
            : DatabaseKind.Oracle;
    }

    // ----- helpers -----

    private static IEnumerable<KeyValuePair<string, string>> SplitProperties(string properties)
    {
        foreach (var part in SplitOutsideBraces(properties))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var value = part[(equals + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '{' && value[^1] == '}')
            {
                value = value[1..^1];
            }

            yield return new(part[..equals].Trim(), value);
        }
    }

    /// <summary>Splits on ';' except inside "{...}" (JDBC values with a semicolon).</summary>
    private static IEnumerable<string> SplitOutsideBraces(string text)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{')
            {
                depth++;
            }
            else if (text[i] == '}' && depth > 0)
            {
                depth--;
            }
            else if (text[i] == ';' && depth == 0)
            {
                if (i > start)
                {
                    yield return text[start..i].Trim();
                }

                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            yield return text[start..].Trim();
        }
    }

    private static string? First(Dictionary<string, string> values, string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool IsTrue(string? value) =>
        value is not null && (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("sspi", StringComparison.OrdinalIgnoreCase));

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
