namespace Doorman.ClientConfig;

/// <summary>Runs "claude mcp ..." for Claude Code. Behind an interface so tests never start a process.</summary>
public interface IClaudeCli
{
    /// <summary>True when the "claude" command can be found.</summary>
    bool IsAvailable { get; }

    /// <summary>Replaces the user-scope "doorman" server: removes it if present, then adds it.</summary>
    bool ReplaceUserServer(string url, string token);
}

/// <summary>A CLI that is never available. Used with an isolated root: no program is started.</summary>
public sealed class NoClaudeCli : IClaudeCli
{
    public bool IsAvailable => false;

    public bool ReplaceUserServer(string url, string token) =>
        throw new InvalidOperationException("The Claude Code CLI is not available.");
}

/// <summary>
/// The folders where AI tools keep their configuration. Every path the service touches is built from these,
/// so a test (or "--client-config-root") can point all of it at a throwaway folder.
/// </summary>
public sealed class ClientConfigEnvironment
{
    public ClientConfigEnvironment(string userProfile, string appData, string localAppData, IClaudeCli cli, bool isolated)
    {
        UserProfile = userProfile;
        AppData = appData;
        LocalAppData = localAppData;
        Cli = cli;
        IsIsolated = isolated;
    }

    /// <summary>The user folder ("~").</summary>
    public string UserProfile { get; }

    /// <summary>%APPDATA%.</summary>
    public string AppData { get; }

    /// <summary>%LOCALAPPDATA%.</summary>
    public string LocalAppData { get; }

    public IClaudeCli Cli { get; }

    /// <summary>True when built from a fake root: nothing outside that folder is read or written.</summary>
    public bool IsIsolated { get; }

    /// <summary>The real folders of the current Windows user.</summary>
    public static ClientConfigEnvironment ForCurrentUser() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        new ProcessClaudeCli(),
        isolated: false);

    /// <summary>
    /// Everything under <paramref name="root"/>, mirroring the Windows layout: the root is the user folder,
    /// <c>AppData\Roaming</c> is %APPDATA% and <c>AppData\Local</c> is %LOCALAPPDATA%. No CLI is called.
    /// </summary>
    public static ClientConfigEnvironment ForRoot(string root, IClaudeCli? cli = null)
    {
        var full = Path.GetFullPath(root);
        return new ClientConfigEnvironment(
            full,
            Path.Combine(full, "AppData", "Roaming"),
            Path.Combine(full, "AppData", "Local"),
            cli ?? new NoClaudeCli(),
            isolated: true);
    }
}
