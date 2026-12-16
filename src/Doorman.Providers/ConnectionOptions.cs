using System.Data.Common;

namespace Doorman.Providers;

/// <summary>
/// The "ExtraOptions" of a connection ("key=value;..."): options of the connection string that have no field of
/// their own. They are checked by the builder of the provider and can never carry the user, the password or the
/// address, which have their own fields.
/// </summary>
internal static class ConnectionOptions
{
    private static readonly HashSet<string> Refused = new(StringComparer.OrdinalIgnoreCase)
    {
        "User Id", "UID", "User", "Username", "Password", "PWD",
        "Data Source", "Server", "Address", "Addr", "Network Address",
        "Initial Catalog", "Database", "Integrated Security", "Trusted_Connection", "Trusted Connection",
        "Proxy User Id", "Proxy Password",
    };

    /// <summary>
    /// Copies the options into <paramref name="target"/>. Throws <see cref="InvalidOperationException"/> naming the
    /// key (never the value) when one is refused or not known to the builder. <paramref name="ownFields"/> and
    /// <paramref name="notAllowed"/> are the provider's own refusals, by the builder's canonical key name.
    /// </summary>
    public static void Apply<TBuilder>(
        TBuilder target,
        string? options,
        IReadOnlySet<string>? ownFields = null,
        IReadOnlySet<string>? notAllowed = null)
        where TBuilder : DbConnectionStringBuilder, new()
    {
        if (string.IsNullOrWhiteSpace(options))
        {
            return;
        }

        var parsed = new TBuilder();
        try
        {
            parsed.ConnectionString = options;
        }
        catch (Exception ex) when (ex is ArgumentException or DbException)
        {
            throw new InvalidOperationException("The extra connection options are not in the key=value;... format.");
        }

        var provided = new DbConnectionStringBuilder { ConnectionString = parsed.ConnectionString };
        foreach (string key in provided.Keys)
        {
            if (Refused.Contains(key) || ownFields?.Contains(key) == true)
            {
                throw new InvalidOperationException($"The extra connection option '{key}' has its own field.");
            }

            if (notAllowed?.Contains(key) == true)
            {
                throw new InvalidOperationException($"The extra connection option '{key}' is not allowed.");
            }

            try
            {
                target[key] = provided[key];
            }
            catch (Exception ex) when (ex is ArgumentException or DbException)
            {
                throw new InvalidOperationException($"The extra connection option '{key}' is not valid.");
            }
        }
    }

    /// <summary>
    /// Keeps the options the builder accepts and returns them in its canonical "key=value;..." form. Keys that have
    /// their own field are skipped; keys it does not know, and <paramref name="notAllowed"/> ones, go to
    /// <paramref name="ignored"/> (names only).
    /// </summary>
    public static string Filter<TBuilder>(
        IEnumerable<KeyValuePair<string, string>> candidates,
        List<string> ignored,
        IReadOnlySet<string>? ownFields = null,
        IReadOnlySet<string>? notAllowed = null)
        where TBuilder : DbConnectionStringBuilder, new()
    {
        var accepted = new TBuilder();
        foreach (var (key, value) in candidates)
        {
            if (Refused.Contains(key) || ownFields?.Contains(key) == true)
            {
                continue;
            }

            string canonical;
            try
            {
                var probe = new TBuilder();
                probe[key] = value;
                canonical = new DbConnectionStringBuilder { ConnectionString = probe.ConnectionString }.Keys
                    .Cast<string>().FirstOrDefault() ?? key;
            }
            catch (Exception ex) when (ex is ArgumentException or DbException or FormatException)
            {
                ignored.Add(key);
                continue;
            }

            if (Refused.Contains(canonical) || ownFields?.Contains(canonical) == true)
            {
                continue;
            }

            if (notAllowed?.Contains(canonical) == true || notAllowed?.Contains(key) == true)
            {
                ignored.Add(key);
                continue;
            }

            accepted[key] = value;
        }

        return accepted.ConnectionString;
    }
}
