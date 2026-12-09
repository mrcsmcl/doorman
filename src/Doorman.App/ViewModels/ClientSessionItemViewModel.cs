using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One AI client seen in the last 15 minutes, on the "Em uso" screen.</summary>
public sealed partial class ClientSessionItemViewModel : ObservableObject
{
    private readonly DateTimeOffset _lastSeenAt;

    public ClientSessionItemViewModel(ClientSession session, DateTimeOffset now)
    {
        _lastSeenAt = session.LastSeenAt;
        Name = session.Client.Name;
        AgentText = Formatting.Agent(session.Client);
        ConnectedSinceText = Loc.Format("Activity", "ConnectedSince", Formatting.ShortDateTime(session.FirstSeenAt));
        RequestCountText = Loc.Format("Activity", "RequestCount", session.RequestCount.ToString("N0", Formatting.Culture));
        Refresh(now);
    }

    public string Name { get; }

    public string AgentText { get; }

    public string ConnectedSinceText { get; }

    public string RequestCountText { get; }

    [ObservableProperty]
    public partial string LastActivityText { get; set; } = "";

    public void Refresh(DateTimeOffset now) =>
        LastActivityText = Loc.Format("Activity", "LastActivity", RelativeTime.Describe(_lastSeenAt, now));
}
