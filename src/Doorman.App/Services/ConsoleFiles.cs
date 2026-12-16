using System.Text;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Doorman.App.Services;

/// <summary>How a .sql file was written, so saving keeps it: the encoding and whether it started with a byte order mark.</summary>
internal sealed record ConsoleFileFormat(int CodePage, bool HasBom)
{
    /// <summary>New files: UTF-8 without BOM.</summary>
    public static ConsoleFileFormat Default { get; } = new(Encoding.UTF8.CodePage, HasBom: false);
}

/// <summary>A file read for the Console: its text and how it was written.</summary>
internal sealed record ConsoleFileContent(string Text, ConsoleFileFormat Format);

/// <summary>
/// Files of the Console: the pickers (an unpacked app initializes them with the main window) and reading and writing .sql
/// files in their own encoding (UTF-8 or UTF-16 by their BOM; UTF-8 without BOM when valid; Windows-1252 otherwise).
/// </summary>
internal static class ConsoleFiles
{
    /// <summary>Largest file the Console opens, in characters (the editor and the bridge carry up to ~16 million).</summary>
    public const int MaxFileLength = 8 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static ConsoleFiles() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static async Task<string?> PickSqlToOpenAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".sql");
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public static Task<string?> PickSqlToSaveAsync(string suggestedName) =>
        PickToSaveAsync(suggestedName, Loc.Get("Console", "SqlFileType"), ".sql");

    /// <summary>Where to save an export; <paramref name="extension"/> is ".csv" or ".json".</summary>
    public static Task<string?> PickExportAsync(string suggestedName, string extension) =>
        PickToSaveAsync(
            suggestedName,
            Loc.Get("Console", extension == ".csv" ? "CsvFileType" : "JsonFileType"),
            extension);

    /// <summary>Reads a file; null when it is longer than <see cref="MaxFileLength"/>.</summary>
    public static async Task<ConsoleFileContent?> ReadAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        var content = Decode(bytes);
        return content.Text.Length > MaxFileLength ? null : content;
    }

    /// <summary>Writes the text in <paramref name="format"/>, replacing the file only once it is fully written.</summary>
    public static async Task WriteAsync(string path, string text, ConsoleFileFormat format)
    {
        var encoding = Encoding.GetEncoding(format.CodePage);
        var preamble = format.HasBom ? encoding.GetPreamble() : [];
        var body = encoding.GetBytes(text);
        await WriteAtomicallyAsync(path, [.. preamble, .. body]);
    }

    /// <summary>Writes an export: CSV with a UTF-8 BOM (spreadsheets read accents right), JSON without.</summary>
    public static Task WriteExportAsync(string path, string text, bool withBom)
    {
        var body = Encoding.UTF8.GetBytes(text);
        return WriteAtomicallyAsync(path, withBom ? [.. Encoding.UTF8.GetPreamble(), .. body] : body);
    }

    internal static ConsoleFileContent Decode(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()))
        {
            return new(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), new ConsoleFileFormat(Encoding.UTF8.CodePage, true));
        }

        if (bytes.AsSpan().StartsWith(Encoding.Unicode.GetPreamble()))
        {
            return new(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), new ConsoleFileFormat(Encoding.Unicode.CodePage, true));
        }

        if (bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.GetPreamble()))
        {
            return new(
                Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2),
                new ConsoleFileFormat(Encoding.BigEndianUnicode.CodePage, true));
        }

        try
        {
            return new(StrictUtf8.GetString(bytes), ConsoleFileFormat.Default);
        }
        catch (DecoderFallbackException)
        {
            var legacy = Encoding.GetEncoding(1252);
            return new(legacy.GetString(bytes), new ConsoleFileFormat(1252, false));
        }
    }

    private static async Task<string?> PickToSaveAsync(string suggestedName, string typeName, string extension)
    {
        var picker = new FileSavePicker { SuggestedFileName = suggestedName };
        picker.FileTypeChoices.Add(typeName, new List<string> { extension });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] bytes)
    {
        var temporary = path + ".doorman-tmp";
        await File.WriteAllBytesAsync(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
    }
}
