using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>One pending approval, shown as a card on "Em uso" and as the content of the approval dialog.</summary>
public sealed partial class ApprovalItemViewModel : ObservableObject
{
    private readonly Action<Guid, bool>? _decide;
    private readonly Action<Guid>? _approveSimilar;

    /// <param name="request">The waiting request.</param>
    /// <param name="decide">Called with the id and the answer when a button is pressed; null when the caller handles answers itself.</param>
    /// <param name="grantMinutes">Minutes offered by "Aprovar e liberar parecidas"; 0 hides the option.</param>
    /// <param name="approveSimilar">Called with the id when "Aprovar e liberar parecidas" is pressed; null when the caller handles it itself.</param>
    public ApprovalItemViewModel(
        ApprovalRequest request, Action<Guid, bool>? decide, int grantMinutes = 0, Action<Guid>? approveSimilar = null)
    {
        Request = request;
        _decide = decide;
        _approveSimilar = approveSimilar;
        CanApproveSimilar = grantMinutes > 0;
        ApproveSimilarText = CanApproveSimilar ? Loc.Format("Approvals", "ApproveSimilarButton", grantMinutes) : "";
        ClientName = request.Client.Name;
        AgentText = Formatting.Agent(request.Client);
        ConnectionName = request.ConnectionName;
        EnvironmentText = Loc.Enum(request.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(request.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(request.Environment);
        OperationsText = Formatting.OperationList(request.Operations);
        PermissionsText = request.Permissions.Count == 0 ? Formatting.Dash : Formatting.PermissionList(request.Permissions);
        Sql = request.Sql;
        PreviewText = PreviewRowsText(request.PreviewAffectedRows);
        EstimateText = EstimatedRowsText(request);
        if (request.Sample is { } sample)
        {
            SampleBeforeText = SampleTable.Format(sample.Columns, sample.Before);
            SampleAfterText = SampleTable.Format(sample.Columns, sample.After);
            SampleNoteText = sample.Truncated && request.PreviewAffectedRows is { } total && SampleBeforeText.Length > 0
                ? Loc.Format("Approvals", "SampleTruncated", sample.Before.Count, total)
                : "";
        }

        Refresh(DateTimeOffset.UtcNow);
    }

    public ApprovalRequest Request { get; }

    public Guid Id => Request.Id;

    public DateTimeOffset ExpiresAt => Request.ExpiresAt;

    public string ClientName { get; }

    /// <summary>Agent name and version reported by the AI, e.g. "Claude Code 2.1"; empty when unknown.</summary>
    public string AgentText { get; }

    public string ConnectionName { get; }

    public string EnvironmentText { get; }

    public Brush EnvironmentBackground { get; }

    public Brush EnvironmentForeground { get; }

    public string OperationsText { get; }

    public string PermissionsText { get; }

    public string Sql { get; }

    /// <summary>"Vai alterar 3 linhas" when the statements already ran and wait for this answer; empty otherwise.</summary>
    public string PreviewText { get; }

    /// <summary>"Estimativa: 1.200 linhas", or that the estimate failed when that is why the request asks; empty otherwise.</summary>
    public string EstimateText { get; }

    /// <summary>Write preview: the first rows the statement changes, as they were (text table, masked); empty without a sample.</summary>
    public string SampleBeforeText { get; } = "";

    /// <summary>The same rows as they will be after an UPDATE; empty for a DELETE and without a sample.</summary>
    public string SampleAfterText { get; } = "";

    /// <summary>"Primeiras 5 de 12 linhas" when the statement changed more rows than the sample shows; empty otherwise.</summary>
    public string SampleNoteText { get; } = "";

    /// <summary>The request may be approved together with similar ones for a while.</summary>
    public bool CanApproveSimilar { get; }

    /// <summary>"Aprovar e liberar parecidas por 10 min"; empty when <see cref="CanApproveSimilar"/> is false.</summary>
    public string ApproveSimilarText { get; }

    /// <summary>The preview line for a request, singular or plural; empty when approval comes before running.</summary>
    public static string PreviewRowsText(int? affectedRows) =>
        affectedRows is not { } rows
            ? ""
            : rows == 1
                ? Loc.Get("Approvals", "PreviewRowsOne")
                : Loc.Format("Approvals", "PreviewRowsMany", rows);

    /// <summary>The estimate line for a request, singular or plural; says so when the request asks only because the estimate failed.</summary>
    public static string EstimatedRowsText(ApprovalRequest request) =>
        request.EstimatedRows is not { } rows
            ? request.EstimateFailed ? Loc.Get("Approvals", "EstimateFailed") : ""
            : rows == 1
                ? Loc.Get("Approvals", "EstimateRowsOne")
                : Loc.Format("Approvals", "EstimateRowsMany", rows.ToString("N0", Formatting.Culture));

    /// <summary>"expira em 1:45", updated every second while it is shown.</summary>
    [ObservableProperty]
    public partial string CountdownText { get; set; } = "";

    public bool HasExpired(DateTimeOffset now) => now >= ExpiresAt;

    public void Refresh(DateTimeOffset now)
    {
        var remaining = ExpiresAt - now;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        CountdownText = Loc.Format("Approvals", "Countdown", $"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}");
    }

    [RelayCommand]
    private void Approve() => _decide?.Invoke(Id, true);

    [RelayCommand]
    private void Deny() => _decide?.Invoke(Id, false);

    [RelayCommand]
    private void ApproveSimilar() => _approveSimilar?.Invoke(Id);
}
