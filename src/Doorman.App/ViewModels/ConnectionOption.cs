using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>A connection as shown in a picker: name plus environment badge.</summary>
public sealed class ConnectionOption
{
    public ConnectionOption(ConnectionProfile profile)
    {
        Id = profile.Id;
        Name = profile.Name;
        Environment = profile.Environment;
        EnvironmentText = Loc.Enum(profile.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(profile.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(profile.Environment);
    }

    public Guid Id { get; }

    public string Name { get; }

    public EnvironmentKind Environment { get; }

    public string EnvironmentText { get; }

    public Brush EnvironmentBackground { get; }

    public Brush EnvironmentForeground { get; }
}
