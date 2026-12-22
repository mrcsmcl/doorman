using System.Text.RegularExpressions;
using Doorman.Core;

namespace Doorman.Assistant;

/// <summary>
/// Removes from a text what identifies or opens the connection: passwords, address, users and TNS alias; and
/// credentials written in the SQL itself. The one exception is the code of the owner's SQL (outside comments) and
/// "name.object" in the instruction: a user, alias or one-word host there is usually a schema or table name, and
/// removing it would break the SQL (docs/PLAN.md, assistant).
/// </summary>
internal sealed partial class TextRedactor
{
    public const string Mark = "[removed]";

    /// <summary>Shorter secrets are only replaced as whole words, or they would hit pieces of any text.</summary>
    private const int ShortSecret = 4;

    private readonly Regex? _secrets;
    private readonly Regex? _addresses;
    private readonly Regex? _identities;
    private readonly Regex? _unqualifiedIdentities;

    public TextRedactor(ConnectionProfile profile, IEnumerable<string?> secrets)
    {
        _secrets = Build(
            secrets.OfType<string>().Where(secret => secret.Length > 0)
                .Select(secret => secret.Length < ShortSecret ? WholeWord(secret) : Regex.Escape(secret)),
            RegexOptions.None);

        var hosts = Hosts(profile.DataSource);

        // "server" or "db" can be an alias or a table in the SQL; "db.example.com" cannot.
        _addresses = Build(
            hosts.Append(profile.DataSource.Trim())
                .Where(address => address.AsSpan().IndexOfAny(@".\:,/(") >= 0 && address.Length > 1)
                .Select(WholeWord),
            RegexOptions.IgnoreCase);
        var identities = hosts.Append(profile.TnsAlias).Append(profile.Username).Append(profile.WriteUsername)
            .OfType<string>().Select(name => name.Trim()).Where(name => name.Length > 0).Select(WholeWord).ToList();
        _identities = Build(identities, RegexOptions.IgnoreCase);
        _unqualifiedIdentities = Build(identities.Select(name => name + NotQualifier), RegexOptions.IgnoreCase);
    }

    /// <summary>For the owner's request: a name goes away unless it qualifies an object, as in "SCHEMA.TABLE".</summary>
    public string RedactInstruction(string text)
    {
        text = Redact(text);
        return _unqualifiedIdentities?.Replace(text, Mark) ?? text;
    }

    /// <summary>For the owner's SQL: the names go away from the comments and stay in the code.</summary>
    public string RedactSql(string text)
    {
        text = Redact(text);
        return _identities is null
            ? text
            : CommentOrQuoted().Replace(
                text, match => match.Groups["comment"].Success ? _identities.Replace(match.Value, Mark) : match.Value);
    }

    /// <summary>What every text goes through; enough by itself for the table structure.</summary>
    public string Redact(string text)
    {
        text = _secrets?.Replace(text, Mark) ?? text;
        text = _addresses?.Replace(text, Mark) ?? text;
        text = IdentifiedBy().Replace(text, "$1" + Mark);
        text = PasswordLiteral().Replace(text, "$1" + Mark);
        text = PasswordOption().Replace(text, "$1" + Mark);
        return UriUser().Replace(text, "$1" + Mark + "@");
    }

    /// <summary>For messages and plans written by the database, which can name the user and the server.</summary>
    public string RedactDatabaseText(string text)
    {
        text = Redact(text);
        return _identities?.Replace(text, Mark) ?? text;
    }

    private static Regex? Build(IEnumerable<string> patterns, RegexOptions options)
    {
        // Longest first, so a value that contains another one goes away whole.
        var all = patterns.Distinct(StringComparer.Ordinal).OrderByDescending(pattern => pattern.Length).ToList();
        return all.Count == 0 ? null : new Regex(string.Join('|', all), options | RegexOptions.CultureInvariant);
    }

    /// <summary>Not followed by ".OBJECT"; the period that ends a sentence does not count.</summary>
    private const string NotQualifier = @"(?!\.[\p{L}_""\[])";

    private static string WholeWord(string value) => $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(value)}(?![\p{{L}}\p{{N}}_])";

    /// <summary>Host names in an EZConnect string, a TNS descriptor or a SQL Server or PostgreSQL server name.</summary>
    private static List<string> Hosts(string dataSource)
    {
        var descriptor = DescriptorHost().Matches(dataSource);
        if (descriptor.Count > 0)
        {
            return descriptor.Select(match => match.Groups[1].Value).ToList();
        }

        var text = Prefix().Replace(dataSource.Trim(), "").TrimStart('\\');
        var hosts = new List<string>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var host = part[0] == '[' && part.IndexOf(']') is > 1 and var end
                ? part[1..end]
                : part.Split(':', '/', '\\', ';')[0].Trim();
            if (host.Length > 0 && !host.All(char.IsAsciiDigit))
            {
                hosts.Add(host);
            }
        }

        return hosts;
    }

    /// <summary>Quoted text is matched only to skip it, or a "--" inside it would pass for a comment.</summary>
    [GeneratedRegex(@"'[^']*'|""[^""]*""|(?<comment>--[^\r\n]*|/\*.*?(?:\*/|\z))", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CommentOrQuoted();

    [GeneratedRegex(@"\bHOST\s*=\s*([^)\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptorHost();

    [GeneratedRegex(@"^([a-z]+:(?=[^\d]))?(//)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Prefix();

    /// <summary>CREATE USER, ALTER USER and database links of Oracle.</summary>
    [GeneratedRegex(@"(\bIDENTIFIED\s+BY\s+(?:VALUES\s+)?)(?:""[^""]*""|'(?:[^']|'')*'|[^\s;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IdentifiedBy();

    /// <summary>PASSWORD = 'x' (SQL Server) and PASSWORD 'x' (PostgreSQL).</summary>
    [GeneratedRegex(@"(\b(?:PASSWORD|PWD)(?:\s*=\s*|\s+))N?'(?:[^']|'')*'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordLiteral();

    /// <summary>Pwd=x in a connection string, but not a comparison with a parameter.</summary>
    [GeneratedRegex(@"(\b(?:PASSWORD|PWD)=)(?![:@?])[^\s;'"",)]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordOption();

    [GeneratedRegex(@"(://)[^/\s:@']+:[^@\s']+@", RegexOptions.CultureInvariant)]
    private static partial Regex UriUser();
}
