using Doorman.Core;

namespace Doorman.ClientConfig;

public enum ConfigOutcome
{
    /// <summary>The file was changed (in a preview: it would be).</summary>
    Written,

    /// <summary>Every "doorman" entry already has the wanted content; nothing was touched.</summary>
    AlreadyUpToDate,

    /// <summary>Refresh only: the file has no "doorman" entry to update.</summary>
    NoEntry,

    /// <summary>The file is not valid JSON/TOML (or not the expected shape). It was not touched.</summary>
    InvalidFile,

    /// <summary>The file has comments (or an entry shape) that rewriting would lose. It was not touched.</summary>
    UnsupportedFormat,

    /// <summary>Reading or writing failed. The original file is intact.</summary>
    Failed,
}

/// <summary>A configuration file of an AI tool found on this machine.</summary>
public sealed record ConfigFileTarget(AiClientKind Tool, string FilePath, bool Exists);

/// <summary>What writing would do to one file. <see cref="Diff"/> holds only the doorman entry, token hidden.</summary>
public sealed record ConfigPreview(
    AiClientKind Tool,
    string FilePath,
    ConfigOutcome Outcome,
    bool EntryExists,
    string Diff);

public sealed record ConfigWriteResult(
    AiClientKind Tool,
    string FilePath,
    ConfigOutcome Outcome,
    string? BackupPath,
    bool ViaCli = false);
