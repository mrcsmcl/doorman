using System.Globalization;
using Doorman.App.Services;

namespace Doorman.App.ViewModels;

/// <summary>Short Portuguese descriptions of a past instant: "agora", "há 3 min", "ontem às 09:10".</summary>
internal static class RelativeTime
{
    public static string Describe(DateTimeOffset instant, DateTimeOffset now)
    {
        var span = now - instant;
        if (span < TimeSpan.FromMinutes(1))
        {
            return Loc.Get("Connections", "RelativeNow");
        }

        if (span < TimeSpan.FromHours(1))
        {
            return Loc.Format("Connections", "RelativeMinutes", (int)span.TotalMinutes);
        }

        var local = instant.ToLocalTime();
        var today = now.ToLocalTime().Date;
        if (local.Date == today)
        {
            return Loc.Format("Connections", "RelativeHours", (int)span.TotalHours);
        }

        if (local.Date == today.AddDays(-1))
        {
            return Loc.Format("Connections", "RelativeYesterday", local.ToString("HH:mm", CultureInfo.CurrentCulture));
        }

        if (span < TimeSpan.FromDays(7))
        {
            return Loc.Format("Connections", "RelativeDays", (int)span.TotalDays);
        }

        return local.ToString("dd/MM/yyyy", CultureInfo.CurrentCulture);
    }
}
