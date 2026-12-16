using System.Text;
using System.Text.RegularExpressions;
using Doorman.Core;
using Npgsql;

namespace Doorman.Providers;

/// <summary>PostgreSQL forms: URI (postgresql://, postgres://, jdbc:postgresql://), libpq keywords and Npgsql ADO.NET.</summary>
public static partial class ConnectionStringParser
{
    private static readonly Regex PostgreSqlUri = new(
        @"^(?<jdbc>jdbc:)?postgres(?:ql)?://(?<rest>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>Npgsql keys that no Oracle or SQL Server string has: they make an ADO.NET string a PostgreSQL one.</summary>
    private static readonly HashSet<string> PostgreSqlOnlyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "port", "ssl mode", "sslmode", "search path", "searchpath", "root certificate", "ssl certificate",
        "ssl key", "target session attributes", "load balance hosts", "server compatibility mode",
        "include error detail", "kerberos service name", "passfile",
    };

    /// <summary>libpq keywords (URI query and "key=value" form) → Npgsql keyword, for the options that have one.</summary>
    private static readonly Dictionary<string, string> LibpqOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sslmode"] = "SSL Mode",
        ["connect_timeout"] = "Timeout",
        ["application_name"] = "Application Name",
        ["options"] = "Options",
        ["target_session_attrs"] = "Target Session Attributes",
        ["sslrootcert"] = "Root Certificate",
        ["sslcert"] = "SSL Certificate",
        ["sslkey"] = "SSL Key",
        ["channel_binding"] = "Channel Binding",
        ["krbsrvname"] = "Kerberos Service Name",
    };

    /// <summary>JDBC PostgreSQL properties → Npgsql keyword.</summary>
    private static readonly Dictionary<string, string> JdbcPostgreSqlOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sslmode"] = "SSL Mode",
        ["sslrootcert"] = "Root Certificate",
        ["sslcert"] = "SSL Certificate",
        ["sslkey"] = "SSL Key",
        ["currentSchema"] = "Search Path",
        ["ApplicationName"] = "Application Name",
        ["connectTimeout"] = "Timeout",
        ["loginTimeout"] = "Timeout",
        ["options"] = "Options",
        ["channelBinding"] = "Channel Binding",
    };

    /// <summary>Keywords of the libpq "key=value" form that fill a field (the others become options or are ignored).</summary>
    private static readonly HashSet<string> LibpqFieldKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "hostaddr", "port", "dbname", "user", "password",
    };

    /// <summary>
    /// postgresql://[user[:password]@][host[:port][,host[:port]...]][/dbname][?key=value&amp;...], percent-encoded.
    /// The JDBC form is the same without the user part, with its own property names (ssl=true, currentSchema...).
    /// </summary>
    private static ParsedConnection? ParsePostgreSqlUri(string rest, bool jdbc)
    {
        var query = string.Empty;
        var questionMark = rest.IndexOf('?');
        if (questionMark >= 0)
        {
            query = rest[(questionMark + 1)..];
            rest = rest[..questionMark];
        }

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

        var hosts = SplitHosts(authority);
        string? port = null;
        var candidates = new List<KeyValuePair<string, string>>();
        var ignored = new List<string>();
        var ssl = false;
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
                case "dbname":
                    database = value;
                    break;
                case "host":
                    hosts = SplitHosts(value);
                    break;
                case "port":
                    port = value;
                    break;
                case "ssl" when jdbc:
                    ssl = IsTrue(value);
                    break;
                default:
                    AddPostgreSqlOption(jdbc ? JdbcPostgreSqlOptions : LibpqOptions, key, value, candidates, ignored);
                    break;
            }
        }

        if (ssl && !candidates.Any(pair => pair.Key == "SSL Mode"))
        {
            candidates.Add(new("SSL Mode", "Require"));
        }

        return PostgreSql(JoinHosts(hosts, port), database, user, password, candidates, ignored);
    }

    /// <summary>
    /// libpq "key=value" form: host=db1 port=5432 dbname=sales user=app password='a b'. Null when the text is not
    /// in that form or names neither a host, a port nor a database.
    /// </summary>
    private static ParsedConnection? ParsePostgreSqlKeywords(string text)
    {
        var pairs = SplitKeywordValues(text);
        if (pairs is null || !pairs.Any(pair => pair.Key is "host" or "hostaddr" or "port" or "dbname"))
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<KeyValuePair<string, string>>();
        var ignored = new List<string>();
        foreach (var (key, value) in pairs)
        {
            if (LibpqFieldKeys.Contains(key))
            {
                values[key] = value;
            }
            else
            {
                AddPostgreSqlOption(LibpqOptions, key, value, candidates, ignored);
            }
        }

        var host = values.GetValueOrDefault("host") ?? values.GetValueOrDefault("hostaddr") ?? string.Empty;
        var hosts = SplitHosts(host);
        var ports = (values.GetValueOrDefault("port") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
        if (ports.Length > 1 && ports.Length == hosts.Count)
        {
            hosts = hosts.Select((h, i) => h.Port is null && ports[i].Length > 0 ? h with { Port = ports[i] } : h).ToList();
        }

        return PostgreSql(
            JoinHosts(hosts, ports.Length == 1 ? ports[0] : null),
            values.GetValueOrDefault("dbname"),
            values.GetValueOrDefault("user"),
            values.GetValueOrDefault("password"),
            candidates,
            ignored);
    }

    /// <summary>Npgsql ADO.NET form: Host=db1;Port=5432;Database=sales;Username=app;SSL Mode=Require.</summary>
    private static ParsedConnection? ParsePostgreSqlAdo(Dictionary<string, string> values)
    {
        string[] hostKeys = ["host", "server"];
        string[] portKeys = ["port"];
        string[] databaseKeys = ["database", "db"];
        string[] userKeys = ["username", "user id", "userid", "user name", "uid", "user"];
        string[] passwordKeys = ["password", "pwd", "psw"];

        var host = First(values, hostKeys);
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        var consumed = hostKeys.Concat(portKeys).Concat(databaseKeys).Concat(userKeys).Concat(passwordKeys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remaining = values
            .Where(pair => !consumed.Contains(pair.Key))
            .Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value))
            .ToList();

        return PostgreSql(
            JoinHosts(SplitHosts(host), First(values, portKeys)),
            First(values, databaseKeys),
            First(values, userKeys),
            First(values, passwordKeys),
            remaining,
            []);
    }

    private static ParsedConnection PostgreSql(
        string dataSource,
        string? database,
        string? user,
        string? password,
        List<KeyValuePair<string, string>> candidates,
        IReadOnlyList<string> alreadyIgnored)
    {
        var ignored = new List<string>(alreadyIgnored);
        var extras = ConnectionOptions.Filter<NpgsqlConnectionStringBuilder>(
            candidates, ignored, PostgreSqlProvider.OwnFields, PostgreSqlProvider.NotAllowed);
        return new ParsedConnection(
            DatabaseKind.PostgreSql,
            dataSource,
            NullIfBlank(database),
            NullIfBlank(user),
            NullIfEmpty(password),
            false,
            false,
            extras,
            ignored);
    }

    /// <summary>Maps a libpq or JDBC option to its Npgsql keyword ("verify-full" becomes "verifyfull"); unknown ones are ignored.</summary>
    private static void AddPostgreSqlOption(
        Dictionary<string, string> map,
        string key,
        string value,
        List<KeyValuePair<string, string>> candidates,
        List<string> ignored)
    {
        if (!map.TryGetValue(key, out var npgsqlKey))
        {
            ignored.Add(key);
            return;
        }

        var normalized = npgsqlKey is "SSL Mode" or "Target Session Attributes" or "Channel Binding"
            ? value.Replace("-", string.Empty, StringComparison.Ordinal)
            : value;
        candidates.Add(new(npgsqlKey, normalized));
    }

    private sealed record HostPort(string Host, string? Port);

    /// <summary>"h1:5432,[::1]:5433,h3" → host and port pairs. Brackets of IPv6 addresses are kept.</summary>
    private static List<HostPort> SplitHosts(string text)
    {
        var hosts = new List<HostPort>();
        foreach (var raw in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var item = Decode(raw) ?? raw;
            var close = item.StartsWith('[') ? item.IndexOf(']') : -1;
            var colon = item.LastIndexOf(':');
            if (colon > close && colon < item.Length - 1 && item[(colon + 1)..].All(char.IsAsciiDigit)
                && (close >= 0 || item.IndexOf(':') == colon))
            {
                hosts.Add(new HostPort(item[..colon], item[(colon + 1)..]));
            }
            else
            {
                hosts.Add(new HostPort(item, null));
            }
        }

        return hosts;
    }

    /// <summary>"host:port,host:port"; <paramref name="defaultPort"/> goes to the hosts that have none. No host: localhost.</summary>
    private static string JoinHosts(List<HostPort> hosts, string? defaultPort)
    {
        if (hosts.Count == 0)
        {
            hosts = [new HostPort("localhost", null)];
        }

        var port = string.IsNullOrWhiteSpace(defaultPort) ? null : defaultPort.Trim();
        return string.Join(',', hosts.Select(h => (h.Port ?? port) is { } p ? h.Host + ":" + p : h.Host));
    }

    private static string? Decode(string? text)
    {
        if (text is null)
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(text);
        }
        catch (UriFormatException)
        {
            return text;
        }
    }

    /// <summary>
    /// Splits libpq "key=value key='quoted value'" text. Values may be single-quoted, with \' and \\ escapes.
    /// Null when the text is not in that form. Keys are lower-cased.
    /// </summary>
    private static List<KeyValuePair<string, string>>? SplitKeywordValues(string text)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        var i = 0;
        while (true)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length)
            {
                return pairs.Count > 0 ? pairs : null;
            }

            var keyStart = i;
            while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
            {
                i++;
            }

            if (i == keyStart || !char.IsAsciiLetter(text[keyStart]))
            {
                return null;
            }

            var key = text[keyStart..i].ToLowerInvariant();
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= text.Length || text[i] != '=')
            {
                return null;
            }

            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var value = new StringBuilder();
            if (i < text.Length && text[i] == '\'')
            {
                i++;
                while (true)
                {
                    if (i >= text.Length)
                    {
                        return null;
                    }

                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        value.Append(text[i + 1]);
                        i += 2;
                    }
                    else if (text[i] == '\'')
                    {
                        i++;
                        break;
                    }
                    else
                    {
                        value.Append(text[i++]);
                    }
                }
            }
            else
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                    }

                    value.Append(text[i++]);
                }
            }

            pairs.Add(new(key, value.ToString()));
        }
    }
}
