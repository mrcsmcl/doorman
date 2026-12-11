using System.Collections.Concurrent;
using Microsoft.Win32;

namespace Doorman.Providers;

/// <summary>
/// Finds the folder whose tnsnames.ora defines a TNS alias. The managed Oracle driver does not read the
/// installed Oracle Client configuration, so an alias such as "PRODDB" fails with ORA-12154 unless the driver
/// is told where tnsnames.ora is (Tns_Admin). Folders searched, in order: the TNS_ADMIN environment variable,
/// %USERPROFILE%\.oracle and its sub-folders, %ORACLE_HOME%\network\admin and the network\admin folder of every
/// Oracle home registered in Windows. With "--tns-root" (<see cref="RootOverride"/>) only that folder and its
/// sub-folders are searched.
/// </summary>
internal static class TnsLocator
{
    /// <summary>"--tns-root": when set, only this folder and its sub-folders are searched (tests and manual checks).</summary>
    internal static string? RootOverride { get; set; }

    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, (string? Folder, DateTime At)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True for a bare alias: not EZConnect (host:port/service) and not a full descriptor.</summary>
    public static bool IsAlias(string? dataSource) =>
        !string.IsNullOrWhiteSpace(dataSource) && dataSource.Trim().IndexOfAny([':', '/', '(', ' ', '\t', '\r', '\n']) < 0;

    /// <summary>Folder that defines <paramref name="alias"/>, or null. Results are cached for a minute.</summary>
    public static string? FindFolder(string alias)
    {
        var now = DateTime.UtcNow;
        if (Cache.TryGetValue(alias, out var cached) && now - cached.At < CacheDuration)
        {
            return cached.Folder;
        }

        var folder = FindFolder(alias, CandidateFolders());
        Cache[alias] = (folder, now);
        return folder;
    }

    internal static string? FindFolder(string alias, IEnumerable<string> folders)
    {
        foreach (var folder in folders)
        {
            // Reads IFILE inclusions too: the driver follows them, so an alias defined there is found.
            var entries = TnsCatalog.ReadFolders([folder]).Entries;
            if (entries.Any(e => e.Matches(alias) || e.MatchesWithDomain(alias)))
            {
                return folder;
            }
        }

        return null;
    }

    /// <summary>True when the file defines the alias, also as "ALIAS.DOMAIN" (NAMES.DEFAULT_DOMAIN).</summary>
    internal static bool DefinesAlias(string content, string alias) =>
        ReadAliases(content).Any(name =>
            string.Equals(name, alias, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(alias + ".", StringComparison.OrdinalIgnoreCase));

    /// <summary>Names defined at the top level of a tnsnames.ora ("A = (...)" and "A, B = (...)"); IFILE lines are skipped.</summary>
    internal static IReadOnlyList<string> ReadAliases(string content) =>
        TnsNamesParser.Parse(content).Items.SelectMany(item => item.Aliases).ToList();

    internal static IEnumerable<string> CandidateFolders()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in RawCandidates())
        {
            if (!string.IsNullOrWhiteSpace(folder) && seen.Add(folder) && Directory.Exists(folder))
            {
                yield return folder;
            }
        }
    }

    private static IEnumerable<string?> RawCandidates()
    {
        if (RootOverride is { Length: > 0 } root)
        {
            yield return root;
            if (Directory.Exists(root))
            {
                foreach (var folder in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
                {
                    yield return folder;
                }
            }

            yield break;
        }

        yield return Environment.GetEnvironmentVariable("TNS_ADMIN");

        var dotOracle = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".oracle");
        if (Directory.Exists(dotOracle))
        {
            yield return dotOracle;
            foreach (var folder in Directory.EnumerateDirectories(dotOracle).Order(StringComparer.OrdinalIgnoreCase))
            {
                yield return folder;
            }
        }

        var oracleHome = Environment.GetEnvironmentVariable("ORACLE_HOME");
        if (!string.IsNullOrWhiteSpace(oracleHome))
        {
            yield return Path.Combine(oracleHome, "network", "admin");
        }

        foreach (var home in RegisteredOracleHomes())
        {
            yield return Path.Combine(home, "network", "admin");
        }
    }

    private static IEnumerable<string> RegisteredOracleHomes()
    {
        var homes = new List<string>();
        foreach (var root in new[] { @"SOFTWARE\ORACLE", @"SOFTWARE\WOW6432Node\ORACLE" })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(root);
                if (key is null)
                {
                    continue;
                }

                foreach (var subKey in key.GetSubKeyNames().Where(n => n.StartsWith("KEY_", StringComparison.OrdinalIgnoreCase)))
                {
                    using var homeKey = key.OpenSubKey(subKey);
                    if (homeKey?.GetValue("ORACLE_HOME") is string home && home.Length > 0)
                    {
                        homes.Add(home);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // No access to the registry key: skip it.
            }
        }

        return homes;
    }
}
