using Doorman.App.Services;

namespace Doorman.App.ViewModels;

/// <summary>One hour of the "Últimas 24 horas" chart. Heights are in device-independent pixels.</summary>
public sealed class HourBarViewModel
{
    public HourBarViewModel(DateTimeOffset hourStart, int executed, int notExecuted, double executedHeight, double notExecutedHeight)
    {
        var local = hourStart.ToLocalTime();
        ExecutedHeight = executedHeight;
        NotExecutedHeight = notExecutedHeight;
        TotalHeight = executedHeight + notExecutedHeight;

        // Labels every three hours, in local time, so the axis stays readable at 24 bars.
        LabelText = local.Hour % 3 == 0 ? Loc.Format("Dashboard", "HourLabel", local.Hour) : "";
        ToolTipText = Loc.Format(
            "Dashboard",
            "BarTooltip",
            local.ToString("dd/MM HH:00", Formatting.Culture),
            executed.ToString(Formatting.Culture),
            notExecuted.ToString(Formatting.Culture));
    }

    public double ExecutedHeight { get; }

    public double NotExecutedHeight { get; }

    public double TotalHeight { get; }

    /// <summary>2-px gap between the two stacked blocks when both exist.</summary>
    public Microsoft.UI.Xaml.Thickness NotExecutedMargin =>
        NotExecutedHeight > 0 && ExecutedHeight > 0 ? new(0, 0, 0, 2) : new(0);

    /// <summary>The executed block is the top of the bar (rounded) only when nothing is stacked on it.</summary>
    public Microsoft.UI.Xaml.CornerRadius ExecutedCornerRadius =>
        NotExecutedHeight > 0 ? new(0) : new(4, 4, 0, 0);

    public string LabelText { get; }

    public string ToolTipText { get; }
}
