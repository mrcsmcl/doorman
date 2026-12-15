using Doorman.App.Services;
using Doorman.Core;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.ViewModels;

/// <summary>
/// The text and severity of "Verificar privilégios", in the editor and in Permissões. With a user for writes, one part
/// per user: a warning when the main user (the one that reads) can write, or when the user for writes cannot.
/// Without one, the same texts as before.
/// </summary>
internal static class PrivilegeSummary
{
    private const string LineBreak = "\r\n";

    public static (InfoBarSeverity Severity, string Text) Describe(
        CheckOutcome<PrivilegeReport> main, CheckOutcome<PrivilegeReport>? write)
    {
        if (write is null)
        {
            return DescribeOnly(main);
        }

        var severity = InfoBarSeverity.Success;
        string mainText;
        if (main.Error is not null)
        {
            severity = InfoBarSeverity.Error;
            mainText = Loc.Format("Connections", "PrivilegesMainFailed", main.Error);
        }
        else if (main.Value is { CanWrite: true } mainReport)
        {
            severity = InfoBarSeverity.Warning;
            mainText = Loc.Format("Connections", "PrivilegesMainWritable", Findings(mainReport));
        }
        else
        {
            mainText = Loc.Get("Connections", "PrivilegesMainReadOnly");
        }

        string writeText;
        if (write.Error is not null)
        {
            severity = InfoBarSeverity.Error;
            writeText = Loc.Format("Connections", "PrivilegesWriteFailed", write.Error);
        }
        else if (write.Value is { CanWrite: true } writeReport)
        {
            writeText = Loc.Format("Connections", "PrivilegesWriteWritable", Findings(writeReport));
        }
        else
        {
            severity = severity == InfoBarSeverity.Error ? severity : InfoBarSeverity.Warning;
            writeText = Loc.Get("Connections", "PrivilegesWriteReadOnly");
        }

        return (severity, mainText + LineBreak + LineBreak + writeText);
    }

    private static (InfoBarSeverity Severity, string Text) DescribeOnly(CheckOutcome<PrivilegeReport> outcome)
    {
        if (outcome.Error is not null)
        {
            return (InfoBarSeverity.Error, outcome.TimedOut ? outcome.Error : Loc.Format("Connections", "PrivilegesFailed", outcome.Error));
        }

        return outcome.Value is { CanWrite: true } report
            ? (InfoBarSeverity.Warning, Loc.Format("Connections", "PrivilegesWritable", Findings(report)))
            : (InfoBarSeverity.Success, Loc.Get("Connections", "PrivilegesReadOnly"));
    }

    private static string Findings(PrivilegeReport report) =>
        string.Join(LineBreak, report.Findings.Select(finding => "• " + finding));
}
