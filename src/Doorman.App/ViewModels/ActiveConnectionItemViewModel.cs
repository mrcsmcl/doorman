using System.Globalization;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>One row of the Painel's "Conexões ativas" card: name, environment badge and, when timed, "até 14:30".</summary>
public sealed class ActiveConnectionItemViewModel
{
    public ActiveConnectionItemViewModel(ConnectionProfile profile, DateTimeOffset now)
    {
        Name = profile.Name;
        EnvironmentText = Loc.Enum(profile.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(profile.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(profile.Environment);

        if (profile.EnabledUntil is { } until)
        {
            var local = until.ToLocalTime();
            var time = local.ToString("HH:mm", Formatting.Culture);
            UntilText = local.Date == now.ToLocalTime().Date
                ? Loc.Format("Dashboard", "ConnectionUntil", time)
                : Loc.Format("Dashboard", "ConnectionUntilDate", local.ToString("dd/MM", CultureInfo.InvariantCulture), time);
        }
        else
        {
            UntilText = "";
        }
    }

    public string Name { get; }

    public string EnvironmentText { get; }

    public Brush EnvironmentBackground { get; }

    public Brush EnvironmentForeground { get; }

    /// <summary>Empty when the connection stays on until switched off.</summary>
    public string UntilText { get; }
}
