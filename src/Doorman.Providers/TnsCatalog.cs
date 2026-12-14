using System.Globalization;

namespace Doorman.Providers;

/// <summary>An alias of a tnsnames.ora, with what the person needs to recognise it.</summary>
/// <param name="Alias">Name as written in the file (may carry a domain, "SALES.WORLD").</param>
/// <param name="Descriptor">Canonical single-line "(DESCRIPTION=...)" text, what "Gravar endereço completo" stores.</param>
/// <param name="Host">Host of the first address, or null.</param>
/// <param name="Port">Port of the first address, or null.</param>
/// <param name="Service">SERVICE_NAME, or the SID when there is no service name.</param>
/// <param name="ServiceIsSid">True when <paramref name="Service"/> came from SID.</param>
/// <param name="AddressCount">How many ADDRESS entries the descriptor has.</param>
/// <param name="Folder">Folder of the top-level tnsnames.ora that led to this entry (what Tns_Admin points at).</param>
/// <param name="File">File that defines the alias (differs from the top-level file when it came through IFILE).</param>
public sealed record TnsEntry(
    string Alias,
    string Descriptor,
    string? Host,
    int? Port,
    string? Service,
    bool ServiceIsSid,
    int AddressCount,
    string Folder,
    string File)
{
    /// <summary>Addresses beyond the first one ("+N" in the list).</summary>
    public int ExtraAddresses => Math.Max(0, AddressCount - 1);

    /// <summary>"host:port" (or just the host), empty when the descriptor has no address.</summary>
    public string HostAndPort => Host is null
        ? ""
        : Port is { } port ? Host + ":" + port.ToString(CultureInfo.InvariantCulture) : Host;

    public bool Matches(string name) =>
        string.Equals(Alias, name, StringComparison.OrdinalIgnoreCase);

    public bool MatchesWithDomain(string name) =>
        Alias.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What was read: the entries, the files visited and how much could not be understood.</summary>
/// <param name="Entries">Aliases of every folder, in folder and file order; the first definition of an alias wins inside a folder.</param>
/// <param name="Files">Every tnsnames.ora (and IFILE) that was opened.</param>
/// <param name="UnreadableFiles">Files that exist but could not be read.</param>
/// <param name="SkippedEntries">Definitions that were broken and skipped.</param>
public sealed record TnsReadResult(
    IReadOnlyList<TnsEntry> Entries,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> UnreadableFiles,
    int SkippedEntries)
{
    public static TnsReadResult Empty { get; } = new([], [], [], 0);
}

/// <summary>
/// Reads the tnsnames.ora files Doorman may use. The folders searched are the usual Oracle ones, or only
/// <see cref="RootOverride"/> (and its sub-folders) when the app was started with "--tns-root".
/// </summary>
public static class TnsCatalog
{
    /// <summary>Longest chain of IFILE inclusions followed.</summary>
    internal const int MaxIncludeDepth = 5;

    /// <summary>"--tns-root": replaces the folders searched. Null uses the usual folders.</summary>
    public static string? RootOverride
    {
        get => TnsLocator.RootOverride;
        set => TnsLocator.RootOverride = value;
    }

    /// <summary>True for a bare alias: not EZConnect (host:port/service) and not a full descriptor.</summary>
    public static bool IsAlias(string? dataSource) => TnsLocator.IsAlias(dataSource);

    /// <summary>Every alias of every tnsnames.ora found.</summary>
    public static TnsReadResult ReadAll() => ReadFolders(TnsLocator.CandidateFolders());

    /// <summary>Entry for <paramref name="alias"/> (exact name first, then "alias.domain"), or null. Always reads the files again.</summary>
    public static TnsEntry? Find(string alias) => Find(alias, TnsLocator.CandidateFolders());

    internal static TnsEntry? Find(string alias, IEnumerable<string> folders)
    {
        var name = alias.Trim();
        if (name.Length == 0)
        {
            return null;
        }

        foreach (var folder in folders)
        {
            var entries = ReadFolders([folder]).Entries;
            var found = entries.FirstOrDefault(e => e.Matches(name)) ?? entries.FirstOrDefault(e => e.MatchesWithDomain(name));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Canonical descriptor of a pasted or stored "(DESCRIPTION=...)" text, or null when it does not parse.</summary>
    public static string? NormalizeDescriptor(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : TnsNamesParser.ParseDescriptor(text)?.ToDescriptor();

    internal static TnsReadResult ReadFolders(IEnumerable<string> folders)
    {
        var entries = new List<TnsEntry>();
        var files = new List<string>();
        var unreadable = new List<string>();
        var skipped = 0;

        foreach (var folder in folders)
        {
            var file = Path.Combine(folder, "tnsnames.ora");
            try
            {
                if (!File.Exists(file))
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ReadFile(file, folder, depth: 0, [], seen, entries, files, unreadable, ref skipped);
        }

        return new TnsReadResult(entries, files, unreadable, skipped);
    }

    private static void ReadFile(
        string file,
        string folder,
        int depth,
        HashSet<string> ancestors,
        HashSet<string> seenAliases,
        List<TnsEntry> entries,
        List<string> files,
        List<string> unreadable,
        ref int skipped)
    {
        string fullPath;
        string content;
        try
        {
            fullPath = Path.GetFullPath(file);
            if (!ancestors.Add(fullPath))
            {
                return; // IFILE cycle
            }

            content = File.ReadAllText(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            unreadable.Add(file);
            return;
        }

        files.Add(fullPath);
        var parsed = TnsNamesParser.Parse(content);
        skipped += parsed.Skipped;
        foreach (var item in parsed.Items)
        {
            if (item.IncludePath is { } include)
            {
                if (depth >= MaxIncludeDepth)
                {
                    continue;
                }

                var target = Path.IsPathRooted(include)
                    ? include
                    : Path.Combine(Path.GetDirectoryName(fullPath)!, include);
                if (File.Exists(target))
                {
                    ReadFile(target, folder, depth + 1, ancestors, seenAliases, entries, files, unreadable, ref skipped);
                }

                continue;
            }

            foreach (var alias in item.Aliases)
            {
                if (seenAliases.Add(alias))
                {
                    entries.Add(Describe(alias, item.Descriptor!, folder, fullPath));
                }
            }
        }

        ancestors.Remove(fullPath);
    }

    private static TnsEntry Describe(string alias, TnsNode descriptor, string folder, string file)
    {
        var addresses = descriptor.Name.Equals("ADDRESS", StringComparison.OrdinalIgnoreCase)
            ? [descriptor]
            : descriptor.Descendants().Where(n => n.Name.Equals("ADDRESS", StringComparison.OrdinalIgnoreCase)).ToList();
        var first = addresses.FirstOrDefault();
        var host = first?.ChildValue("HOST");
        int? port = int.TryParse(first?.ChildValue("PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;

        var all = descriptor.Descendants().ToList();
        var service = all.FirstOrDefault(n => n.Name.Equals("SERVICE_NAME", StringComparison.OrdinalIgnoreCase))?.Value;
        var isSid = false;
        if (string.IsNullOrEmpty(service))
        {
            service = all.FirstOrDefault(n => n.Name.Equals("SID", StringComparison.OrdinalIgnoreCase))?.Value;
            isSid = !string.IsNullOrEmpty(service);
        }

        return new TnsEntry(
            alias,
            descriptor.ToDescriptor(),
            string.IsNullOrEmpty(host) ? null : host,
            port,
            string.IsNullOrEmpty(service) ? null : service,
            isSid,
            addresses.Count,
            folder,
            file);
    }
}
