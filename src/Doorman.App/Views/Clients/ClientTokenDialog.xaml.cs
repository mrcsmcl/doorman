using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.App.Views.Clients;
using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Doorman.App.Views;

/// <summary>
/// Shows a client token once (after create or regenerate) together with the configuration for its kind.
/// Without a token it only shows the configuration, with the <SEU_TOKEN> placeholder.
/// </summary>
public sealed partial class ClientTokenDialog : ContentDialog
{
    public ClientTokenDialog(string title, AiClientKind kind, int port, string? token, ClientConfigureViewModel? configure = null)
    {
        Configure = configure;
        HasConfigure = configure is not null;
        IsNewToken = token is not null;
        Token = token ?? "";
        ConfigText = ClientConfigurations.Build(kind, port, token ?? ClientConfigurations.TokenPlaceholder);
        Hint = Loc.Get("Clients", ClientConfigurations.HintKey(kind));

        InitializeComponent();
        Title = title;
        CloseButtonText = Loc.Get("Clients", "CloseButton");
    }

    /// <summary>Automatic configuration; only when the token is known (new or regenerated).</summary>
    public ClientConfigureViewModel? Configure { get; }

    public bool HasConfigure { get; }

    public bool IsNewToken { get; }

    public string Token { get; }

    public string ConfigText { get; }

    public string Hint { get; }

    private void CopyToken_Click(object sender, RoutedEventArgs e) => CopyText(Token);

    private void CopyConfig_Click(object sender, RoutedEventArgs e) => CopyText(ConfigText);

    private static void CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
