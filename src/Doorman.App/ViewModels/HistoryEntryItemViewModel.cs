using Doorman.App.Services;
using Doorman.Core;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>One row of the request history: used by the Painel's recent list and by the Histórico screen.</summary>
public sealed class HistoryEntryItemViewModel
{
    public HistoryEntryItemViewModel(HistoryEntry entry)
    {
        Entry = entry;
        Id = entry.Id;
        TimeText = Formatting.ShortDateTime(entry.Timestamp);
        LongTimeText = Formatting.LongDateTime(entry.Timestamp);
        ClientText = entry.ClientName;
        ConnectionText = entry.ConnectionName ?? Formatting.Dash;
        ToolText = entry.Tool;
        OperationsText = Formatting.Operations(entry.Operations);
        OutcomeText = Loc.Enum(entry.Outcome);
        OutcomeBackground = Formatting.OutcomeBackground(entry.Outcome);
        OutcomeForeground = Formatting.OutcomeForeground(entry.Outcome);
        ReasonText = entry.Reason is { } reason ? Loc.Enum(reason) : Formatting.Dash;
        DurationText = Formatting.Duration(entry.DurationMs);
        RowsText = entry.RowCount is { } rows
            ? Loc.Format("History", "RowsCount", rows.ToString("N0", Formatting.Culture))
            : Formatting.Dash;
        AffectedText = entry.AffectedRows is { } affected ? affected.ToString("N0", Formatting.Culture) : Formatting.Dash;
        ReasonDetailText = Formatting.ReasonDetail(entry) ?? Formatting.Dash;
        IsAssistant = entry.Assistant is not null;
        ProviderText = entry.Assistant is { } usage ? Loc.Enum(usage.Provider) : Formatting.Dash;
        ModelText = entry.Assistant?.Model ?? Formatting.Dash;
        SentText = Characters(entry.Assistant?.InputChars);
        ReceivedText = Characters(entry.Assistant?.OutputChars);
        CostText = Formatting.Cost(entry.Assistant?.EstimatedCostUsd);
    }

    public HistoryEntry Entry { get; }

    public long Id { get; }

    public string TimeText { get; }

    /// <summary>Date and time with the year, for the detail pane.</summary>
    public string LongTimeText { get; }

    public string ClientText { get; }

    public string ConnectionText { get; }

    public string ToolText { get; }

    public string OperationsText { get; }

    public string OutcomeText { get; }

    public Brush OutcomeBackground { get; }

    public Brush OutcomeForeground { get; }

    public string ReasonText { get; }

    public string DurationText { get; }

    public string RowsText { get; }

    public string AffectedText { get; }

    public string ReasonDetailText { get; }

    /// <summary>True for a call to the AI assistant, which has the fields below.</summary>
    public bool IsAssistant { get; }

    public string ProviderText { get; }

    public string ModelText { get; }

    public string SentText { get; }

    public string ReceivedText { get; }

    public string CostText { get; }

    private static string Characters(int? count) =>
        count is { } value ? Loc.Format("History", "CharactersCount", value.ToString("N0", Formatting.Culture)) : Formatting.Dash;
}
