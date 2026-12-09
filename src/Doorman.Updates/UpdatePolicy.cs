using System.Reflection;

namespace Doorman.Updates;

public enum UpdateDisabledReason
{
    None,

    /// <summary>Built locally: no DoormanRepository metadata in the assembly.</summary>
    NoRepository,

    /// <summary>The exe does not run from %LOCALAPPDATA%\Programs\Doorman (portable copy).</summary>
    NotInstalled,
}

/// <summary>Whether this copy of Doorman may update itself, and from where.</summary>
/// <param name="Repository">"owner/repo" from the assembly metadata (null on local builds).</param>
/// <param name="ExePath">The running Doorman.exe, where the install relaunches it.</param>
public sealed record UpdateEligibility(UpdateDisabledReason Reason, string? Repository, string? ExePath)
{
    public bool IsEligible => Reason == UpdateDisabledReason.None;
}

public static class UpdatePolicy
{
    public const string RepositoryMetadataKey = "DoormanRepository";

    /// <summary>
    /// Eligible only with a repository in the assembly (CI release build) and when the exe runs from
    /// %LOCALAPPDATA%\Programs\Doorman (installed by the MSI). Paths are compared normalized and case-insensitive.
    /// </summary>
    public static UpdateEligibility Evaluate(string? repository, string? exePath, string? localAppData)
    {
        if (string.IsNullOrWhiteSpace(repository))
        {
            return new UpdateEligibility(UpdateDisabledReason.NoRepository, null, exePath);
        }

        if (!IsInstalledLocation(exePath, localAppData))
        {
            return new UpdateEligibility(UpdateDisabledReason.NotInstalled, repository.Trim(), exePath);
        }

        return new UpdateEligibility(UpdateDisabledReason.None, repository.Trim(), exePath);
    }

    /// <summary>Eligibility of the running process.</summary>
    public static UpdateEligibility ForCurrentProcess(Assembly? entryAssembly = null) =>
        Evaluate(
            ReadRepository(entryAssembly ?? Assembly.GetEntryAssembly()),
            Environment.ProcessPath,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    private static string? ReadRepository(Assembly? assembly) =>
        assembly?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == RepositoryMetadataKey)?.Value;

    private static bool IsInstalledLocation(string? exePath, string? localAppData)
    {
        if (string.IsNullOrWhiteSpace(exePath) || string.IsNullOrWhiteSpace(localAppData))
        {
            return false;
        }

        try
        {
            var installDirectory = Normalize(Path.Combine(localAppData, "Programs", "Doorman"));
            var exeDirectory = Path.GetDirectoryName(Path.GetFullPath(exePath));
            return exeDirectory is not null && string.Equals(Normalize(exeDirectory), installDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
