using System.Globalization;
using Doorman.App.Services;
using Doorman.Assistant;
using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>Formats shared by the Painel, Em uso and Histórico screens: pt-BR numbers, local time, badge colours.</summary>
internal static class Formatting
{
    public const string Dash = "—";

    public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Local time without the year, for lists: "09/11 14:05:22".</summary>
    public static string ShortDateTime(DateTimeOffset value) =>
        value.ToLocalTime().ToString("dd/MM HH:mm:ss", Culture);

    /// <summary>Local time with the year, for detail panes and CSV: "09/11/2026 14:05:22".</summary>
    public static string LongDateTime(DateTimeOffset value) =>
        value.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", Culture);

    /// <summary>"35 ms" below one second, "1,2 s" otherwise; a dash when there is no duration.</summary>
    public static string Duration(long? milliseconds)
    {
        if (milliseconds is not { } value)
        {
            return Dash;
        }

        return value < 1000
            ? $"{value} ms"
            : (value / 1000.0).ToString("0.0", Culture) + " s";
    }

    /// <summary>Detail of the reason; the assistant's failures are translated.</summary>
    public static string? ReasonDetail(HistoryEntry entry) =>
        entry.Assistant is not null && Enum.TryParse<AssistantError>(entry.ReasonDetail, out var error) ? Loc.Enum(error) : entry.ReasonDetail;

    /// <summary>"US$ 0,0123"; a dash when the price is not known.</summary>
    public static string Cost(decimal? dollars) =>
        dollars is { } value ? "US$ " + value.ToString(value is > 0 and < 0.01m ? "0.000000" : "0.0000", Culture) : Dash;

    /// <summary>Comma-separated translated statement kinds from <see cref="HistoryEntry.Operations"/>.</summary>
    public static string Operations(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return Dash;
        }

        var names = stored
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => Enum.TryParse<StatementKind>(name, out var kind) ? Loc.Enum(kind) : name);
        return string.Join(", ", names);
    }

    public static string OperationList(IEnumerable<StatementKind> kinds) =>
        string.Join(", ", kinds.Select(kind => Loc.Enum(kind)));

    public static string PermissionList(IEnumerable<SqlPermission> permissions) =>
        string.Join(", ", permissions.Select(permission => Loc.Enum(permission)));

    /// <summary>Agent name and version reported by the AI in its MCP initialize request, e.g. "Claude Code 2.1"; empty when unknown.</summary>
    public static string Agent(ClientContext client)
    {
        if (string.IsNullOrWhiteSpace(client.AgentName))
        {
            return "";
        }

        return string.IsNullOrWhiteSpace(client.AgentVersion)
            ? client.AgentName
            : $"{client.AgentName} {client.AgentVersion}";
    }

    /// <summary>
    /// Theme brush by key, for the theme the window shows (Claro/Escuro from Configurações). Code cannot use
    /// ThemeResource, and Application.Resources would answer with the Windows theme instead.
    /// </summary>
    public static Brush Brush(string key)
    {
        var theme = (App.Current.Window?.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default;
        string[] themeKeys = theme == ElementTheme.Light ? ["Light"] : ["Dark", "Default"];
        foreach (var themeKey in themeKeys)
        {
            if (Find(Application.Current.Resources, themeKey, key) is Brush brush)
            {
                return brush;
            }
        }

        return (Brush)Application.Current.Resources[key];
    }

    private static object? Find(ResourceDictionary dictionary, string themeKey, string key)
    {
        if (dictionary.ThemeDictionaries.TryGetValue(themeKey, out var themed)
            && themed is ResourceDictionary themedDictionary
            && themedDictionary.TryGetValue(key, out var value))
        {
            return value;
        }

        foreach (var merged in dictionary.MergedDictionaries)
        {
            if (Find(merged, themeKey, key) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Badge fill for an outcome: success, caution, critical or neutral.</summary>
    public static Brush OutcomeBackground(RequestOutcome outcome) => Brush(outcome switch
    {
        RequestOutcome.Executed => "DoormanSuccessBackgroundBrush",
        RequestOutcome.Blocked or RequestOutcome.Denied => "DoormanCautionBackgroundBrush",
        RequestOutcome.Failed => "DoormanCriticalBackgroundBrush",
        _ => "ControlFillColorSecondaryBrush",
    });

    /// <summary>Badge text colour matching <see cref="OutcomeBackground"/>.</summary>
    public static Brush OutcomeForeground(RequestOutcome outcome) => Brush(outcome switch
    {
        RequestOutcome.Executed => "DoormanSuccessBrush",
        RequestOutcome.Blocked or RequestOutcome.Denied => "DoormanCautionBrush",
        RequestOutcome.Failed => "DoormanCriticalBrush",
        _ => "TextFillColorSecondaryBrush",
    });
}
