using Doorman.Core;

namespace Doorman.ClientConfig;

/// <summary>Keeps <see cref="AiClient.ConfigTargets"/> true when several clients share one tool file.</summary>
public static class ConfigTargetBookkeeping
{
    /// <summary>
    /// Records <paramref name="written"/> on one client. Every client's entry is called "doorman", so a file can
    /// belong to only one client: other clients lose their claim on those files. Returns only the clients that changed.
    /// </summary>
    public static IReadOnlyList<AiClient> ApplyWrite(IEnumerable<AiClient> all, Guid clientId, IReadOnlyList<ClientConfigTarget> written)
    {
        var changed = new List<AiClient>();
        foreach (var client in all)
        {
            if (client.Id == clientId)
            {
                var kept = client.ConfigTargets.Where(t => !written.Any(w => Same(w, t))).ToList();
                kept.AddRange(written);
                changed.Add(client with { ConfigTargets = kept });
            }
            else if (client.ConfigTargets.Any(t => written.Any(w => SameFile(w, t))))
            {
                changed.Add(client with { ConfigTargets = client.ConfigTargets.Where(t => !written.Any(w => SameFile(w, t))).ToList() });
            }
        }

        return changed;
    }

    private static bool SameFile(ClientConfigTarget a, ClientConfigTarget b) =>
        string.Equals(Path.GetFullPath(a.FilePath), Path.GetFullPath(b.FilePath), StringComparison.OrdinalIgnoreCase);

    private static bool Same(ClientConfigTarget a, ClientConfigTarget b) =>
        a.Tool == b.Tool && SameFile(a, b);
}
