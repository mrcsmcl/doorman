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
    /// key (never the value) when one is refused or not known to the builder.
    /// </summary>
    public static void Apply<TBuilder>(TBuilder target, string? options)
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
            if (Refused.Contains(key))
            {
                throw new InvalidOperationException($"The extra connection option '{key}' has its own field.");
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
    /// Keeps the options the builder accepts and returns them in its canonical "key=value;..." form. Keys it does
    /// not know, or that have their own field, go to <paramref name="ignored"/> (names only).
    /// </summary>
    public static string Filter<TBuilder>(IEnumerable<KeyValuePair<string, string>> candidates, List<string> ignored)
        where TBuilder : DbConnectionStringBuilder, new()
    {
        var accepted = new TBuilder();
        foreach (var (key, value) in candidates)
        {
            if (Refused.Contains(key))
            {
                continue;
            }

            try
            {
                accepted[key] = value;
            }
            catch (Exception ex) when (ex is ArgumentException or DbException)
            {
                ignored.Add(key);
            }
        }

        return accepted.ConnectionString;
    }
}
