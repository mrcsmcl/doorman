using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One query being executed right now, on the "Em uso" screen.</summary>
public sealed partial class RunningQueryItemViewModel : ObservableObject
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private readonly Action<Guid> _cancel;

    public RunningQueryItemViewModel(RunningQuery query, Action<Guid> cancel)
    {
        Id = query.Id;
        StartedAt = query.StartedAt;
        _cancel = cancel;
        ClientName = query.Client.Name;
        ConnectionName = query.ConnectionName;
        ToolName = query.Tool;

        // One line for the card: line breaks and repeated spaces become single spaces; the card ellipsises the rest.
        SqlPreview = Whitespace.Replace(query.SqlPreview, " ").Trim();
        Refresh(DateTimeOffset.UtcNow);
    }

    public Guid Id { get; }

    public DateTimeOffset StartedAt { get; }

    public string ClientName { get; }

    public string ConnectionName { get; }

    public string ToolName { get; }

    public string SqlPreview { get; }

    /// <summary>Time since the query started, e.g. "35 ms" or "1,2 s", ticking while the screen is open.</summary>
    [ObservableProperty]
    public partial string ElapsedText { get; set; } = "";

    public void Refresh(DateTimeOffset now) => ElapsedText = Formatting.Duration((long)Math.Max(0, (now - StartedAt).TotalMilliseconds));

    [RelayCommand]
    private void Cancel() => _cancel(Id);
}
