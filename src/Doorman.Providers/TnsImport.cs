using Doorman.Core;

namespace Doorman.Providers;

/// <summary>An alias offered for import, and whether the vault already has it.</summary>
public sealed record TnsImportCandidate(TnsEntry Entry, bool AlreadyRegistered);

/// <summary>
/// The decisions of "Importar do tnsnames": which aliases are already registered, and the connection each chosen
/// alias becomes (Oracle, disabled, no password).
/// </summary>
public static class TnsImport
{
    /// <summary>
    /// Marks the entries the vault already has: an Oracle connection whose DataSource is the alias or the same
    /// descriptor, or whose TnsAlias is the alias.
    /// </summary>
    public static IReadOnlyList<TnsImportCandidate> Plan(IEnumerable<TnsEntry> entries, IEnumerable<ConnectionProfile> existing)
    {
        var profiles = existing.Where(p => p.Kind == DatabaseKind.Oracle).ToList();
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var descriptors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            aliases.Add(profile.DataSource.Trim());
            if (!string.IsNullOrWhiteSpace(profile.TnsAlias))
            {
                aliases.Add(profile.TnsAlias.Trim());
            }

            if (TnsCatalog.NormalizeDescriptor(profile.DataSource) is { } descriptor)
            {
                descriptors.Add(descriptor);
            }
        }

        return entries
            .Select(entry => new TnsImportCandidate(entry, aliases.Contains(entry.Alias) || descriptors.Contains(entry.Descriptor)))
            .ToList();
    }

    /// <summary>
    /// A disabled Oracle connection without user or password. With <paramref name="saveFullAddress"/> the descriptor is
    /// stored in DataSource and the alias in TnsAlias; otherwise DataSource is the bare alias. The name is the alias,
    /// or "alias (2)" and so on while <paramref name="nameTaken"/> says it exists.
    /// </summary>
    public static ConnectionProfile CreateProfile(
        TnsEntry entry,
        EnvironmentKind environment,
        bool saveFullAddress,
        Func<string, bool> nameTaken,
        DateTimeOffset now)
    {
        var name = entry.Alias;
        for (var number = 2; nameTaken(name); number++)
        {
            name = $"{entry.Alias} ({number})";
        }

        return new ConnectionProfile
        {
            Name = name,
            Kind = DatabaseKind.Oracle,
            Environment = environment,
            DataSource = saveFullAddress ? entry.Descriptor : entry.Alias,
            TnsAlias = saveFullAddress ? entry.Alias : null,
            IsEnabled = false,
            Rules = ConnectionRules.DefaultsFor(environment),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }
}
