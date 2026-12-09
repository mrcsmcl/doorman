using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One row of the Eventos tab: when, what kind, and the subject (usually a connection or client name).</summary>
public sealed class AppEventItemViewModel
{
    public AppEventItemViewModel(AppEvent appEvent)
    {
        TimeText = Formatting.ShortDateTime(appEvent.Timestamp);
        TypeText = Loc.Enum(appEvent.Type);
        SubjectText = string.IsNullOrWhiteSpace(appEvent.Subject) ? Formatting.Dash : appEvent.Subject;
    }

    public string TimeText { get; }

    public string TypeText { get; }

    public string SubjectText { get; }
}
