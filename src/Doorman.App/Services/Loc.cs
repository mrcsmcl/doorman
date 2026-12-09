using System.Collections.Concurrent;
using Microsoft.Windows.ApplicationModel.Resources;

namespace Doorman.App.Services;

/// <summary>
/// Reads UI strings from Strings\pt-BR\&lt;File&gt;.resw for use in C# (XAML uses x:Uid="/File/Key").
/// Keys for property values use '/' in code: resw "Title.Text" is read as Get("File", "Title/Text").
/// </summary>
internal static class Loc
{
    private static readonly ConcurrentDictionary<string, ResourceLoader> Loaders = new();

    public static string Get(string file, string key)
    {
        var loader = Loaders.GetOrAdd(file, f => new ResourceLoader(ResourceLoader.GetDefaultResourceFilePath(), f));
        var value = loader.GetString(key);
        return string.IsNullOrEmpty(value) ? $"[{file}/{key}]" : value;
    }

    public static string Format(string file, string key, params object?[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, Get(file, key), args);

    /// <summary>Translation of an enum value from Enums.resw, key "&lt;EnumType&gt;_&lt;Value&gt;".</summary>
    public static string Enum<T>(T value) where T : struct, System.Enum =>
        Get("Enums", $"{typeof(T).Name}_{value}");
}
