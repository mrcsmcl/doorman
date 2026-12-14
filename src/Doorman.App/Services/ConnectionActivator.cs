using Doorman.App.ViewModels;
using Doorman.Core;

namespace Doorman.App.Services;

/// <summary>
/// Turns a connection on for a while or off, and records it in the event log. Shared by the Conexões screen and
/// the tray menu so both apply the same rules.
/// </summary>
public sealed class ConnectionActivator(IConnectionRepository connections, IEventLog events, TimeProvider time)
{
    /// <summary>When an activation ends: null for "until switched off".</summary>
    public static DateTimeOffset? UntilFor(ActivationOption option, DateTimeOffset now) => option switch
    {
        ActivationOption.OneHour => now.AddHours(1),
        ActivationOption.FourHours => now.AddHours(4),
        ActivationOption.EndOfDay => NextLocalMidnight(now),
        _ => null,
    };

    /// <summary>Turns the connection on for <paramref name="option"/>. False when it no longer exists.</summary>
    public bool Activate(Guid connectionId, ActivationOption option)
    {
        var profile = connections.GetById(connectionId);
        if (profile is null)
        {
            return false;
        }

        var now = time.GetUtcNow();
        connections.Save(profile with { IsEnabled = true, EnabledUntil = UntilFor(option, now), UpdatedAt = now });
        events.Add(AppEventType.ConnectionEnabled, profile.Name);
        return true;
    }

    /// <summary>Turns the connection off and clears any limit. False when it no longer exists.</summary>
    public bool Deactivate(Guid connectionId)
    {
        var profile = connections.GetById(connectionId);
        if (profile is null)
        {
            return false;
        }

        connections.Save(profile with { IsEnabled = false, EnabledUntil = null, UpdatedAt = time.GetUtcNow() });
        events.Add(AppEventType.ConnectionDisabled, profile.Name);
        return true;
    }

    private static DateTimeOffset NextLocalMidnight(DateTimeOffset now)
    {
        var midnight = now.ToLocalTime().Date.AddDays(1);
        return new DateTimeOffset(midnight, TimeZoneInfo.Local.GetUtcOffset(midnight));
    }
}
