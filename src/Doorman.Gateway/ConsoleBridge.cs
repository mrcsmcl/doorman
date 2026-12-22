namespace Doorman.Gateway;

using System.Buffers;
using System.Text;
using System.Text.Json;
using Doorman.Core;
using Doorman.SqlAnalysis.Completion;

/// <summary>A message the Console page sent to the app, already validated by <see cref="ConsoleBridge.TryParse"/>.</summary>
/// <param name="Id">Correlation id chosen by the page, echoed in the reply; null when none.</param>
public abstract record ConsolePageMessage(string? Id);

/// <summary>The page loaded its script and is ready for messages. Payload: <c>{}</c>.</summary>
public sealed record ConsolePageReady(string? Id) : ConsolePageMessage(Id);

/// <summary>Round trip that checks the bridge: the app answers with the same text. Payload: <c>{"text": string}</c>.</summary>
public sealed record ConsolePageEcho(string? Id, string Text) : ConsolePageMessage(Id);

/// <summary>
/// One part of the text of an editor tab. The page sends the whole text as parts 0..parts-1, in order, after every change
/// (debounced) and always before a command that needs it (run, plan, save). Payload:
/// <c>{"tab": id, "part": int, "parts": int, "text": string}</c>.
/// </summary>
public sealed record ConsolePageText(string? Id, string Tab, int Part, int Parts, string Text) : ConsolePageMessage(Id);

/// <summary>
/// Run (F5: everything; Ctrl+Enter: the statement under the cursor). A selection, when there is one, is what runs. Offsets
/// are UTF-16 positions in the tab's text. Payload:
/// <c>{"tab": id, "mode": "all" | "current", "selectionStart": int, "selectionEnd": int, "cursor": int}</c>.
/// </summary>
public sealed record ConsolePageRun(string? Id, string Tab, bool CurrentOnly, int SelectionStart, int SelectionEnd, int Cursor)
    : ConsolePageMessage(Id);

/// <summary>The plan of the selection or of the statement under the cursor. Payload as <see cref="ConsolePageRun"/> without mode.</summary>
public sealed record ConsolePageExplain(string? Id, string Tab, int SelectionStart, int SelectionEnd, int Cursor)
    : ConsolePageMessage(Id);

/// <summary>Cancel what is running. Payload: <c>{}</c>.</summary>
public sealed record ConsolePageCancel(string? Id) : ConsolePageMessage(Id);

/// <summary>
/// A command for the tab shown, sent after its text (a shortcut in the editor, or the answer to
/// <see cref="ConsoleHostInvoke"/>): <c>{"name": "save" | "save-as" | "format" | "save-query"}</c>.
/// </summary>
public sealed record ConsolePageCommand(string? Id, string Name) : ConsolePageMessage(Id);

/// <summary>
/// A button of a result set: <c>{"tab": id, "result": id, "action": "more" | "csv" | "json" | "copy"}</c>.
/// </summary>
public sealed record ConsolePageResultAction(string? Id, string Tab, string Result, string Action) : ConsolePageMessage(Id);

/// <summary>Copy rows [from, to] (0-based, inclusive) of a result set as text: <c>{"tab", "result", "from": int, "to": int}</c>.</summary>
public sealed record ConsolePageCopyRows(string? Id, string Tab, string Result, int From, int To) : ConsolePageMessage(Id);

/// <summary>
/// The grid's pending changes of a result set, sent by "Revisar e salvar" in parts 0..parts-1 (in order). The token is the
/// one of the last <see cref="ConsoleHostResultEdit"/>; a change names a row of the result set (update, delete) and the values
/// typed per column (null is SQL NULL). Payload: <c>{"tab", "result", "token", "part": int, "parts": int, "changes":
/// [{"op": "update" | "insert" | "delete", "row": int, "cells": [[column: int, value: string | null]]}]}</c>.
/// </summary>
public sealed record ConsolePageEditSave(
    string? Id, string Tab, string Result, string Token, int Part, int Parts, IReadOnlyList<ConsoleRowChange> Changes)
    : ConsolePageMessage(Id);

/// <summary>"Revelar" on a masked column of a result set (the app asks first). Payload: <c>{"tab", "result", "column": int}</c>.</summary>
public sealed record ConsolePageReveal(string? Id, string Tab, string Result, int Column) : ConsolePageMessage(Id);

/// <summary>"Copiar como INSERT" for rows [from, to] (0-based, inclusive). Payload: <c>{"tab", "result", "from": int, "to": int}</c>.</summary>
public sealed record ConsolePageCopyInsert(string? Id, string Tab, string Result, int From, int To) : ConsolePageMessage(Id);

/// <summary>
/// What to suggest at a place of the tab's text, sent after the text when it changed; answered by
/// <see cref="ConsoleHostCompletions"/> with the same id, which is required. <c>auto</c>: asked because of a blank, not by the
/// user. Payload: <c>{"tab": id, "offset": int, "auto": bool}</c>.
/// </summary>
public sealed record ConsolePageComplete(string Id, string Tab, int Offset, bool Automatic) : ConsolePageMessage(Id);

/// <summary>A message the app sends to the Console page. Serialized only by <see cref="ConsoleBridge.Serialize"/>.</summary>
/// <param name="Id">The id of the page message this answers; null for messages the app starts.</param>
public abstract record ConsoleHostMessage(string? Id);

/// <summary>
/// The connection picked in the app, or none. Only name, engine and environment: the page never receives an address,
/// a user, a password or a token. Payload: <c>{"connection": null | {"name", "kind", "environment"}}</c>.
/// </summary>
public sealed record ConsoleHostConnection(string? Id, ConsoleConnectionView? Connection) : ConsoleHostMessage(Id);

/// <summary>The app's theme, so the page follows it. Payload: <c>{"theme": "light" | "dark"}</c>.</summary>
public sealed record ConsoleHostTheme(string? Id, bool Dark) : ConsoleHostMessage(Id);

/// <summary>Answer to <see cref="ConsolePageEcho"/>. Payload: <c>{"text": string}</c>.</summary>
public sealed record ConsoleHostEcho(string? Id, string Text) : ConsoleHostMessage(Id);

/// <summary>The app refused a page message. Payload: <c>{"code": string}</c> (one of <see cref="ConsoleBridge"/>'s error codes).</summary>
public sealed record ConsoleHostError(string? Id, string Code) : ConsoleHostMessage(Id);

/// <summary>
/// The words the page shows, from the app's resources (the page has none of its own). Only keys in
/// <see cref="ConsoleBridge.StringKeys"/>. Payload: <c>{"strings": {key: string}}</c>.
/// </summary>
public sealed record ConsoleHostStrings(string? Id, IReadOnlyDictionary<string, string> Strings) : ConsoleHostMessage(Id);

/// <summary>
/// One part of the text of an editor tab (see <see cref="ConsoleBridge.SerializeText"/>). Part 0 creates the tab's model when
/// it does not exist. "load" replaces the text and its undo history (a file opened); "replace" is one undoable edit (format).
/// Payload: <c>{"tab": id, "part": int, "parts": int, "text": string, "mode": "load" | "replace"}</c>.
/// </summary>
public sealed record ConsoleHostText(string? Id, string Tab, int Part, int Parts, string Text, bool Replace) : ConsoleHostMessage(Id);

/// <summary>Shows a tab in the editor (and its results). Payload: <c>{"tab": id}</c>.</summary>
public sealed record ConsoleHostTabActivate(string? Id, string Tab) : ConsoleHostMessage(Id);

/// <summary>Drops a tab's model and results. Payload: <c>{"tab": id}</c>.</summary>
public sealed record ConsoleHostTabClose(string? Id, string Tab) : ConsoleHostMessage(Id);

/// <summary>
/// Asks the page to act for the app's toolbar and shortcuts: it sends the tab's latest text, then
/// <see cref="ConsolePageRun"/> or <see cref="ConsolePageExplain"/> with its own cursor and selection, or the
/// <see cref="ConsolePageCommand"/> of the same name. Payload:
/// <c>{"action": "run" | "run-current" | "explain" | "save" | "save-as" | "format" | "save-query"}</c>.
/// </summary>
public sealed record ConsoleHostInvoke(string? Id, string Action) : ConsoleHostMessage(Id);

/// <summary>Whether something is running (the page blocks F5/Ctrl+Enter meanwhile). Payload: <c>{"running": bool}</c>.</summary>
public sealed record ConsoleHostState(string? Id, bool Running) : ConsoleHostMessage(Id);

/// <summary>Marks a database error in the editor (1-based). Payload: <c>{"tab", "line": int, "column": int, "text": string}</c>.</summary>
public sealed record ConsoleHostMarker(string? Id, string Tab, int Line, int Column, string Text) : ConsoleHostMessage(Id);

/// <summary>Removes the error marks of a tab. Payload: <c>{"tab": id}</c>.</summary>
public sealed record ConsoleHostMarkerClear(string? Id, string Tab) : ConsoleHostMessage(Id);

/// <summary>Empties the results of a tab (result sets, messages and plan) before a new run. Payload: <c>{"tab": id}</c>.</summary>
public sealed record ConsoleHostResultsClear(string? Id, string Tab) : ConsoleHostMessage(Id);

/// <summary>A column of a result set as the page shows it.</summary>
/// <param name="Numeric">Right-aligned (numbers).</param>
/// <param name="Masked">The gateway masked its values.</param>
public sealed record ConsoleColumnView(string Name, string Type, bool Numeric, bool Masked);

/// <summary>
/// Starts a result set; rows follow in <see cref="ConsoleHostResultRows"/> messages and <see cref="ConsoleHostResultEnd"/>
/// closes it. Result "plan" goes to the Plano tab. A result already shown with the same id is replaced. Payload:
/// <c>{"tab", "result": id, "title": string, "columns": [{"name", "type", "numeric": bool, "masked": bool}], "rows": int,
/// "truncated": bool, "more": bool}</c>.
/// </summary>
public sealed record ConsoleHostResultBegin(
    string? Id,
    string Tab,
    string Result,
    string Title,
    IReadOnlyList<ConsoleColumnView> Columns,
    int RowCount,
    bool Truncated,
    bool CanFetchMore) : ConsoleHostMessage(Id);

/// <summary>
/// More columns of a result set, when they do not all fit in <see cref="ConsoleHostResultBegin"/> (hundreds of long names):
/// appended in order, before any row. Payload: <c>{"tab", "result", "columns": [...]}</c>.
/// </summary>
public sealed record ConsoleHostResultColumns(string? Id, string Tab, string Result, IReadOnlyList<ConsoleColumnView> Columns)
    : ConsoleHostMessage(Id);

/// <summary>Rows of a result set, already formatted for display (null is SQL NULL). Payload: <c>{"tab", "result", "rows": [[string | null]]}</c>.</summary>
public sealed record ConsoleHostResultRows(string? Id, string Tab, string Result, IReadOnlyList<string?[]> Rows) : ConsoleHostMessage(Id);

/// <summary>Every row of the result set was sent. Payload: <c>{"tab", "result"}</c>.</summary>
public sealed record ConsoleHostResultEnd(string? Id, string Tab, string Result) : ConsoleHostMessage(Id);

/// <summary>One line of the Mensagens tab. Payload: <c>{"tab", "kind": "info" | "error", "time": string, "text": string}</c>.</summary>
public sealed record ConsoleHostLog(string? Id, string Tab, bool IsError, string Time, string Text) : ConsoleHostMessage(Id);

/// <summary>Brings a results panel forward: "messages", "plan" or a result id. Payload: <c>{"tab", "panel": string}</c>.</summary>
public sealed record ConsoleHostShow(string? Id, string Tab, string Panel) : ConsoleHostMessage(Id);

/// <summary>
/// Whether the grid may edit a result set, sent after it. <c>columns</c> has one code per column: the value kind of an editable
/// column (<see cref="ConsoleBridge.EditKinds"/>) or why it is locked (<see cref="ConsoleBridge.LockCodes"/>); <c>keys</c> are the
/// primary key columns. <c>reason</c> says why the whole result is read-only (empty when editable); <c>insert</c> turns on
/// "Copiar como INSERT". The page sends the token back with the changes. Payload: <c>{"tab", "result", "token", "editable":
/// bool, "reason": string, "insert": bool, "columns": [string], "keys": [int]}</c>.
/// </summary>
public sealed record ConsoleHostResultEdit(
    string? Id,
    string Tab,
    string Result,
    string Token,
    bool Editable,
    string Reason,
    bool CopyInsert,
    IReadOnlyList<string> Columns,
    IReadOnlyList<int> Keys) : ConsoleHostMessage(Id);

/// <summary>
/// A pending change the app refused or that failed: the change's index in the list sent, and the column (-1: the row).
/// Payload: <c>{"tab", "result", "change": int, "column": int, "text": string}</c>.
/// </summary>
public sealed record ConsoleHostEditInvalid(string? Id, string Tab, string Result, int Change, int Column, string Text) : ConsoleHostMessage(Id);

/// <summary>The changes were saved: the page drops them (the refreshed rows follow). Payload: <c>{"tab", "result"}</c>.</summary>
public sealed record ConsoleHostEditSaved(string? Id, string Tab, string Result) : ConsoleHostMessage(Id);

/// <summary>
/// The suggestions asked by <see cref="ConsolePageComplete"/>, best first, for the text in [start, end). Build it with
/// <see cref="ConsoleBridge.FitCompletions"/>. Payload: <c>{"start": int, "end": int, "incomplete": bool, "items": [{"label",
/// "insert", "kind": one of <see cref="ConsoleBridge.CompletionKinds"/>, "detail": string, "snippet": bool}]}</c>.
/// </summary>
public sealed record ConsoleHostCompletions(string Id, int Start, int End, bool IsIncomplete, IReadOnlyList<SqlSuggestion> Items)
    : ConsoleHostMessage(Id);

/// <summary>Something to underline in [start, end) of a tab's text.</summary>
/// <param name="IsTable">A table that does not exist; otherwise the syntax.</param>
public sealed record ConsoleProblemView(int Start, int End, bool IsTable, string Text);

/// <summary>
/// Everything to underline in a tab, replacing what was; the marks of a failed run (<see cref="ConsoleHostMarker"/>) are others
/// and stay. The id is the one of the text checked (<see cref="ConsolePageText"/>; none for a text the app sent), so that the
/// page drops an answer about a text already changed. Payload: <c>{"tab": id, "items": [{"start": int, "end": int, "kind":
/// "syntax" | "table", "text": string}]}</c>.
/// </summary>
public sealed record ConsoleHostProblems(string? Id, string Tab, IReadOnlyList<ConsoleProblemView> Items) : ConsoleHostMessage(Id);

/// <summary>What the page may know about a connection.</summary>
public sealed record ConsoleConnectionView(string Name, DatabaseKind Kind, EnvironmentKind Environment)
{
    /// <summary>The view of a saved connection: name, engine and environment, nothing else.</summary>
    public static ConsoleConnectionView From(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new ConsoleConnectionView(profile.Name, profile.Kind, profile.Environment);
    }
}

/// <summary>
/// The typed JSON bridge between the app and the Console page (WebView2 <c>postMessage</c>, strings both ways).
/// Every message is an envelope <c>{"v": 1, "type": string, "id"?: string, "payload": object}</c> of at most
/// <see cref="MaxMessageLength"/> characters, both ways. The app accepts from the page only the types listed in
/// <see cref="PageTypes"/>, each with an exact payload, and refuses anything else: not JSON, too long, wrong version, unknown
/// type or property, missing or mistyped field, bad id. The page (bridge.js) checks what it receives the same way. Messages to
/// the page are written field by field, so nothing beyond the records above can leak. Large content (editor text, result
/// rows) crosses in several messages: see <see cref="SerializeText"/>, <see cref="SerializeResult"/> and
/// <see cref="ConsoleTextAssembler"/>.
/// </summary>
public static class ConsoleBridge
{
    /// <summary>Protocol version carried in every envelope.</summary>
    public const int Version = 1;

    /// <summary>Longest message, in characters, either way.</summary>
    public const int MaxMessageLength = 64 * 1024;

    /// <summary>Longest text of an echo, a log line or a marker.</summary>
    public const int MaxTextLength = 4000;

    /// <summary>Longest correlation id, tab id or result id (letters, digits, '-' and '_').</summary>
    public const int MaxIdLength = 64;

    /// <summary>Longest part of editor text in one message (page to app; the app sends <see cref="HostTextChunk"/>).</summary>
    public const int MaxTextChunk = 16_000;

    /// <summary>Most parts of one editor text: with <see cref="MaxTextChunk"/>, about 16 million characters.</summary>
    public const int MaxTextParts = 1024;

    /// <summary>Highest offset or row number the page may send.</summary>
    public const int MaxOffset = MaxTextChunk * MaxTextParts;

    /// <summary>
    /// Characters of editor text per message to the page: escaped, any character is at most 6, so a part stays under
    /// <see cref="MaxMessageLength"/>.
    /// </summary>
    public const int HostTextChunk = 8_000;

    /// <summary>Longest cell shown in the grid; longer values are cut (the app keeps them whole for copy and export).</summary>
    public const int MaxCellDisplay = 1_000;

    /// <summary>Longest column name or type, and result title, sent to the page.</summary>
    public const int MaxLabelLength = 256;

    /// <summary>Error code: the message is not a valid envelope or payload.</summary>
    public const string InvalidMessage = "invalid-message";

    /// <summary>Error code: the type is not one the app accepts.</summary>
    public const string UnknownType = "unknown-type";

    /// <summary>Result id of the plan (shown in the Plano tab).</summary>
    public const string PlanResult = "plan";

    /// <summary>Types the page may send.</summary>
    public static IReadOnlyList<string> PageTypes { get; } =
        ["ready", "echo", "text", "run", "explain", "cancel", "command", "result-action", "copy-rows", "edit-save", "reveal", "copy-insert", "complete"];

    /// <summary>Names of <see cref="ConsolePageCommand"/>.</summary>
    public static IReadOnlyList<string> CommandNames { get; } = ["save", "save-as", "format", "save-query"];

    /// <summary>Actions of <see cref="ConsolePageResultAction"/>.</summary>
    public static IReadOnlyList<string> ResultActions { get; } = ["more", "csv", "json", "copy"];

    /// <summary>Actions of <see cref="ConsoleHostInvoke"/>.</summary>
    public static IReadOnlyList<string> InvokeActions { get; } = ["run", "run-current", "explain", "save", "save-as", "format", "save-query"];

    /// <summary>Most changes in one <see cref="ConsolePageEditSave"/> part.</summary>
    public const int MaxChangesPerPart = 1_000;

    /// <summary>Most cells in one change.</summary>
    public const int MaxCellsPerChange = 2_000;

    /// <summary>Most columns <see cref="ConsoleHostResultEdit"/> describes; wider results stay read-only.</summary>
    public const int MaxEditColumns = 2_000;

    /// <summary>Codes of <see cref="ConsoleHostResultEdit"/> for an editable column: how its values are typed.</summary>
    public static IReadOnlyList<string> EditKinds { get; } =
        ["text", "integer", "decimal", "float", "boolean", "date", "datetime", "datetimeutc", "datetimeoffset", "time", "other"];

    /// <summary>Codes of <see cref="ConsoleHostResultEdit"/> for a locked column: why it cannot be edited.</summary>
    public static IReadOnlyList<string> LockCodes { get; } =
        ["expression", "duplicate", "masked", "lob", "binary", "rowversion", "computed", "identity", "unsupported"];

    /// <summary>Kinds of a suggestion, in the order of <see cref="SqlSuggestionKind"/>.</summary>
    public static IReadOnlyList<string> CompletionKinds { get; } =
    [
        "column", "key", "table", "view", "synonym", "cte", "alias", "schema", "procedure", "function", "package", "join",
        "keyword", "snippet",
    ];

    /// <summary>Most suggestions in one <see cref="ConsoleHostCompletions"/>.</summary>
    public const int MaxCompletions = 200;

    /// <summary>Most problems in one <see cref="ConsoleHostProblems"/>.</summary>
    public const int MaxProblems = 50;

    /// <summary>Keys of <see cref="ConsoleHostStrings"/> (the page knows the same list).</summary>
    public static IReadOnlyList<string> StringKeys { get; } =
    [
        "messages", "plan", "more", "exportCsv", "exportJson", "copy", "rows", "rowsTruncated", "nullValue",
        "masked", "noResults", "noPlan", "running", "addRow", "deleteRow", "setNull", "review", "discard", "copyInsert",
        "reveal", "readOnly", "pending", "key", "lockExpression", "lockDuplicate", "lockMasked", "lockLob", "lockBinary",
        "lockRowversion", "lockComputed", "lockIdentity", "lockUnsupported",
    ];

    private const int RowBudget = MaxMessageLength - 2_048;

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 8 };

    private static readonly string[] ChangeOps = ["update", "insert", "delete"];

    /// <summary>
    /// Reads a message from the page. False, with <paramref name="error"/> set to <see cref="InvalidMessage"/> or
    /// <see cref="UnknownType"/>, when it is refused; <paramref name="id"/> is the envelope's id when it could be read, so
    /// the refusal can still be answered.
    /// </summary>
    public static bool TryParse(string? json, out ConsolePageMessage? message, out string? error, out string? id)
    {
        message = null;
        error = InvalidMessage;
        id = null;
        if (string.IsNullOrEmpty(json) || json.Length > MaxMessageLength)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !OnlyProperties(root, "v", "type", "id", "payload"))
            {
                return false;
            }

            if (root.TryGetProperty("id", out var idElement))
            {
                if (idElement.ValueKind != JsonValueKind.String || !IsValidId(idElement.GetString()))
                {
                    return false;
                }

                id = idElement.GetString();
            }

            if (!root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number)
                || number != Version)
            {
                return false;
            }

            if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var type = typeElement.GetString();
            if (type is null || !PageTypes.Contains(type, StringComparer.Ordinal))
            {
                error = UnknownType;
                return false;
            }

            message = ReadPayload(type, id, payload);
            if (message is null)
            {
                return false;
            }

            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // Invalid JSON, or a string that is not valid UTF-16 (a lone surrogate).
            return false;
        }
    }

    /// <summary>The JSON text of a message to the page. Throws when it would exceed <see cref="MaxMessageLength"/>.</summary>
    public static string Serialize(ConsoleHostMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteString("type", TypeOf(message));
            if (message.Id is { } id)
            {
                if (!IsValidId(id))
                {
                    throw new ArgumentException("Invalid message id.", nameof(message));
                }

                writer.WriteString("id", id);
            }

            writer.WriteStartObject("payload");
            WritePayload(writer, message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        if (json.Length > MaxMessageLength)
        {
            throw new ArgumentException("The message is longer than the bridge allows.", nameof(message));
        }

        return json;
    }

    /// <summary>
    /// The text of a tab as <see cref="ConsoleHostText"/> messages of <see cref="HostTextChunk"/> characters at most (never
    /// splitting a surrogate pair). An empty text is one empty part.
    /// </summary>
    public static IReadOnlyList<string> SerializeText(string tab, string text, bool replace)
    {
        ArgumentNullException.ThrowIfNull(text);
        RequireId(tab, nameof(tab));

        var parts = SplitText(text, HostTextChunk);
        if (parts.Count > MaxTextParts)
        {
            throw new ArgumentException("The text is longer than the bridge allows.", nameof(text));
        }

        return parts.Select((part, index) => Serialize(new ConsoleHostText(null, tab, index, parts.Count, part, replace))).ToArray();
    }

    /// <summary>
    /// Splits <paramref name="text"/> into parts of at most <paramref name="size"/> characters, never between the two halves
    /// of a surrogate pair. An empty text is one empty part.
    /// </summary>
    public static IReadOnlyList<string> SplitText(string text, int size)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 2);

        var parts = new List<string>();
        var start = 0;
        do
        {
            var length = Math.Min(size, text.Length - start);
            if (length > 0 && start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
            {
                length--;
            }

            parts.Add(text.Substring(start, length));
            start += length;
        }
        while (start < text.Length);

        return parts;
    }

    /// <summary>
    /// The answer to <see cref="ConsolePageComplete"/> with as many suggestions as fit in one message; when some do not, it says
    /// it is incomplete, so the page asks again as the user types.
    /// </summary>
    public static ConsoleHostCompletions FitCompletions(string id, SqlCompletionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var items = Fit(result.Items.Where(item => item.Insert.Length <= MaxTextLength), MaxCompletions, WriteCompletion);
        return new ConsoleHostCompletions(id, result.Start, result.End, result.IsIncomplete || items.Length < result.Items.Count, items);
    }

    /// <summary>The problems of a tab, as many as fit in one message.</summary>
    public static ConsoleHostProblems FitProblems(string? id, string tab, IEnumerable<ConsoleProblemView> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);
        return new ConsoleHostProblems(id, tab, Fit(problems, MaxProblems, WriteProblem));
    }

    /// <summary>The first items, up to <paramref name="count"/>, that fit together in one message.</summary>
    private static T[] Fit<T>(IEnumerable<T> items, int count, Action<Utf8JsonWriter, T> write)
    {
        var used = 0;
        return items.Take(count).TakeWhile(item => (used += LengthOf(item, write)) <= RowBudget).ToArray();
    }

    /// <summary>
    /// A result set as messages to the page: <see cref="ConsoleHostResultBegin"/> (with <see cref="ConsoleHostResultColumns"/>
    /// after it when there are too many columns for one message), as many <see cref="ConsoleHostResultRows"/>
    /// as needed to keep each under <see cref="MaxMessageLength"/>, then <see cref="ConsoleHostResultEnd"/>.
    /// <paramref name="display"/> turns each value into its text (null for SQL NULL); texts are cut to
    /// <see cref="MaxCellDisplay"/>, and further when a single row would not fit in one message. The caller keeps the values
    /// themselves for copy and export.
    /// </summary>
    public static IEnumerable<string> SerializeResult(
        string tab, string result, string title, QueryResult data, bool canFetchMore, Func<object?, string?> display)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(display);
        RequireId(tab, nameof(tab));
        RequireId(result, nameof(result));
        return SerializeResultCore(tab, result, title, data, canFetchMore, display);
    }

    private static IEnumerable<string> SerializeResultCore(
        string tab, string result, string title, QueryResult data, bool canFetchMore, Func<object?, string?> display)
    {
        var masked = new HashSet<string>(data.MaskedColumns, StringComparer.OrdinalIgnoreCase);
        var columns = data.Columns
            .Select(column => new ConsoleColumnView(column.Name, column.DataType, IsNumericType(column.DataType), masked.Contains(column.Name)))
            .ToArray();
        var groups = GroupColumns(columns);
        yield return Serialize(new ConsoleHostResultBegin(
            null, tab, result, Cut(title, MaxLabelLength), groups[0], data.Rows.Count, data.Truncated, canFetchMore));
        foreach (var group in groups.Skip(1))
        {
            yield return Serialize(new ConsoleHostResultColumns(null, tab, result, group));
        }

        var batch = new List<string>();
        var used = 0;
        foreach (var row in data.Rows)
        {
            var json = SerializeRow(row, columns.Length, display);
            if (batch.Count > 0 && used + json.Length + 1 > RowBudget)
            {
                yield return RowsMessage(tab, result, batch);
                batch.Clear();
                used = 0;
            }

            batch.Add(json);
            used += json.Length + 1;
        }

        if (batch.Count > 0)
        {
            yield return RowsMessage(tab, result, batch);
        }

        yield return Serialize(new ConsoleHostResultEnd(null, tab, result));
    }

    /// <summary>Columns in groups that each fit one message (the first group may be empty when there are no columns).</summary>
    private static List<ConsoleColumnView[]> GroupColumns(ConsoleColumnView[] columns)
    {
        var groups = new List<ConsoleColumnView[]>();
        var group = new List<ConsoleColumnView>();
        var used = 0;
        foreach (var column in columns)
        {
            var shown = column with { Name = Cut(column.Name, MaxLabelLength), Type = Cut(column.Type, MaxLabelLength) };
            var size = LengthOf(shown, WriteColumn);
            if (group.Count > 0 && used + size > RowBudget)
            {
                groups.Add([.. group]);
                group.Clear();
                used = 0;
            }

            group.Add(shown);
            used += size;
        }

        groups.Add([.. group]);
        return groups;
    }

    /// <summary>Characters the item takes in a message, plus a separator.</summary>
    private static int LengthOf<T>(T item, Action<Utf8JsonWriter, T> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer, item);
        }

        return buffer.WrittenCount + 1;
    }

    /// <summary>One row as a JSON array; cells are cut further until the row fits in one message on its own.</summary>
    private static string SerializeRow(object?[] row, int columnCount, Func<object?, string?> display)
    {
        var texts = new string?[columnCount];
        for (var i = 0; i < columnCount; i++)
        {
            texts[i] = i < row.Length ? display(row[i]) : null;
        }

        var cap = MaxCellDisplay;
        while (true)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                foreach (var text in texts)
                {
                    if (text is null)
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        writer.WriteStringValue(Cut(OneLine(text), cap));
                    }
                }

                writer.WriteEndArray();
            }

            if (buffer.WrittenCount <= RowBudget || cap == 0)
            {
                return Encoding.UTF8.GetString(buffer.WrittenSpan);
            }

            cap /= 2;
        }
    }

    /// <summary>Rows already serialized as JSON arrays, wrapped in a result-rows envelope (same shape as <see cref="Serialize"/>).</summary>
    private static string RowsMessage(string tab, string result, List<string> rows)
    {
        var builder = new StringBuilder(RowBudget + 256);
        builder.Append("{\"v\":").Append(Version).Append(",\"type\":\"result-rows\",\"payload\":{\"tab\":\"")
            .Append(tab).Append("\",\"result\":\"").Append(result).Append("\",\"rows\":[");
        for (var i = 0; i < rows.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(rows[i]);
        }

        builder.Append("]}}");
        return builder.ToString();
    }

    private static ConsolePageMessage? ReadPayload(string type, string? id, JsonElement payload)
    {
        switch (type)
        {
            case "ready":
            case "cancel":
                if (!OnlyProperties(payload))
                {
                    return null;
                }

                return type == "ready" ? new ConsolePageReady(id) : new ConsolePageCancel(id);

            case "echo":
                return OnlyProperties(payload, "text") && TryText(payload, "text", MaxTextLength, out var echo)
                    ? new ConsolePageEcho(id, echo)
                    : null;

            case "text":
                return OnlyProperties(payload, "tab", "part", "parts", "text")
                    && TryId(payload, "tab", out var textTab)
                    && TryInt(payload, "parts", 1, MaxTextParts, out var parts)
                    && TryInt(payload, "part", 0, parts - 1, out var part)
                    && TryText(payload, "text", MaxTextChunk, out var chunk)
                    ? new ConsolePageText(id, textTab, part, parts, chunk)
                    : null;

            case "run":
                return OnlyProperties(payload, "tab", "mode", "selectionStart", "selectionEnd", "cursor")
                    && TryId(payload, "tab", out var runTab)
                    && TryText(payload, "mode", 16, out var mode)
                    && mode is "all" or "current"
                    && TryInt(payload, "selectionStart", 0, MaxOffset, out var runStart)
                    && TryInt(payload, "selectionEnd", 0, MaxOffset, out var runEnd)
                    && TryInt(payload, "cursor", 0, MaxOffset, out var runCursor)
                    ? new ConsolePageRun(id, runTab, mode == "current", runStart, runEnd, runCursor)
                    : null;

            case "explain":
                return OnlyProperties(payload, "tab", "selectionStart", "selectionEnd", "cursor")
                    && TryId(payload, "tab", out var planTab)
                    && TryInt(payload, "selectionStart", 0, MaxOffset, out var planStart)
                    && TryInt(payload, "selectionEnd", 0, MaxOffset, out var planEnd)
                    && TryInt(payload, "cursor", 0, MaxOffset, out var planCursor)
                    ? new ConsolePageExplain(id, planTab, planStart, planEnd, planCursor)
                    : null;

            case "command":
                return OnlyProperties(payload, "name")
                    && TryText(payload, "name", 32, out var name)
                    && CommandNames.Contains(name, StringComparer.Ordinal)
                    ? new ConsolePageCommand(id, name)
                    : null;

            case "result-action":
                return OnlyProperties(payload, "tab", "result", "action")
                    && TryId(payload, "tab", out var actionTab)
                    && TryId(payload, "result", out var actionResult)
                    && TryText(payload, "action", 16, out var action)
                    && ResultActions.Contains(action, StringComparer.Ordinal)
                    ? new ConsolePageResultAction(id, actionTab, actionResult, action)
                    : null;

            case "copy-rows":
                return OnlyProperties(payload, "tab", "result", "from", "to")
                    && TryId(payload, "tab", out var copyTab)
                    && TryId(payload, "result", out var copyResult)
                    && TryInt(payload, "from", 0, MaxOffset, out var from)
                    && TryInt(payload, "to", from, MaxOffset, out var to)
                    ? new ConsolePageCopyRows(id, copyTab, copyResult, from, to)
                    : null;

            case "edit-save":
                return OnlyProperties(payload, "tab", "result", "token", "part", "parts", "changes")
                    && TryId(payload, "tab", out var saveTab)
                    && TryId(payload, "result", out var saveResult)
                    && TryId(payload, "token", out var token)
                    && TryInt(payload, "parts", 1, MaxTextParts, out var saveParts)
                    && TryInt(payload, "part", 0, saveParts - 1, out var savePart)
                    && TryChanges(payload, out var changes)
                    ? new ConsolePageEditSave(id, saveTab, saveResult, token, savePart, saveParts, changes)
                    : null;

            case "reveal":
                return OnlyProperties(payload, "tab", "result", "column")
                    && TryId(payload, "tab", out var revealTab)
                    && TryId(payload, "result", out var revealResult)
                    && TryInt(payload, "column", 0, MaxOffset, out var column)
                    ? new ConsolePageReveal(id, revealTab, revealResult, column)
                    : null;

            case "copy-insert":
                return OnlyProperties(payload, "tab", "result", "from", "to")
                    && TryId(payload, "tab", out var insertTab)
                    && TryId(payload, "result", out var insertResult)
                    && TryInt(payload, "from", 0, MaxOffset, out var insertFrom)
                    && TryInt(payload, "to", insertFrom, MaxOffset, out var insertTo)
                    ? new ConsolePageCopyInsert(id, insertTab, insertResult, insertFrom, insertTo)
                    : null;

            case "complete":
                return id is not null
                    && OnlyProperties(payload, "tab", "offset", "auto")
                    && TryId(payload, "tab", out var completeTab)
                    && TryInt(payload, "offset", 0, MaxOffset, out var offset)
                    && payload.TryGetProperty("auto", out var automatic)
                    && automatic.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? new ConsolePageComplete(id, completeTab, offset, automatic.GetBoolean())
                    : null;

            default:
                return null;
        }
    }

    /// <summary>The changes of an edit-save payload: each one exactly {op, row, cells}, cells as [column, text | null].</summary>
    private static bool TryChanges(JsonElement payload, out IReadOnlyList<ConsoleRowChange> changes)
    {
        changes = [];
        if (!payload.TryGetProperty("changes", out var array)
            || array.ValueKind != JsonValueKind.Array
            || array.GetArrayLength() is < 1 or > MaxChangesPerPart)
        {
            return false;
        }

        var list = new List<ConsoleRowChange>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !OnlyProperties(item, "op", "row", "cells")
                || !TryText(item, "op", 16, out var op)
                || !ChangeOps.Contains(op, StringComparer.Ordinal)
                || !TryInt(item, "row", 0, MaxOffset, out var row)
                || !item.TryGetProperty("cells", out var cells)
                || cells.ValueKind != JsonValueKind.Array
                || cells.GetArrayLength() > MaxCellsPerChange)
            {
                return false;
            }

            var values = new List<ConsoleCellChange>(cells.GetArrayLength());
            foreach (var cell in cells.EnumerateArray())
            {
                if (cell.ValueKind != JsonValueKind.Array || cell.GetArrayLength() != 2)
                {
                    return false;
                }

                var index = cell[0];
                var value = cell[1];
                if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var columnIndex) || columnIndex is < 0 or > MaxOffset)
                {
                    return false;
                }

                if (value.ValueKind == JsonValueKind.Null)
                {
                    values.Add(new ConsoleCellChange(columnIndex, null));
                }
                else if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= ConsoleEditSql.MaxValueLength } text)
                {
                    values.Add(new ConsoleCellChange(columnIndex, text));
                }
                else
                {
                    return false;
                }
            }

            var kind = op switch
            {
                "insert" => ConsoleChangeKind.Insert,
                "delete" => ConsoleChangeKind.Delete,
                _ => ConsoleChangeKind.Update,
            };
            if (kind == ConsoleChangeKind.Delete && values.Count > 0)
            {
                return false;
            }

            list.Add(new ConsoleRowChange(kind, row, values));
        }

        changes = list;
        return true;
    }

    private static string TypeOf(ConsoleHostMessage message) => message switch
    {
        ConsoleHostConnection => "connection",
        ConsoleHostTheme => "theme",
        ConsoleHostEcho => "echo",
        ConsoleHostError => "error",
        ConsoleHostStrings => "strings",
        ConsoleHostText => "text",
        ConsoleHostTabActivate => "tab-activate",
        ConsoleHostTabClose => "tab-close",
        ConsoleHostState => "state",
        ConsoleHostInvoke => "invoke",
        ConsoleHostMarker => "marker",
        ConsoleHostMarkerClear => "marker-clear",
        ConsoleHostResultsClear => "results-clear",
        ConsoleHostResultBegin => "result-begin",
        ConsoleHostResultColumns => "result-columns",
        ConsoleHostResultRows => "result-rows",
        ConsoleHostResultEnd => "result-end",
        ConsoleHostLog => "log",
        ConsoleHostShow => "show",
        ConsoleHostResultEdit => "result-edit",
        ConsoleHostEditInvalid => "edit-invalid",
        ConsoleHostEditSaved => "edit-saved",
        ConsoleHostCompletions => "completions",
        ConsoleHostProblems => "problems",
        _ => throw new ArgumentException("Unknown message type.", nameof(message)),
    };

    private static void WritePayload(Utf8JsonWriter writer, ConsoleHostMessage message)
    {
        switch (message)
        {
            case ConsoleHostConnection { Connection: null }:
                writer.WriteNull("connection");
                break;

            case ConsoleHostConnection { Connection: { } connection }:
                writer.WriteStartObject("connection");
                writer.WriteString("name", Cut(connection.Name, MaxLabelLength));
                writer.WriteString("kind", connection.Kind.ToString());
                writer.WriteString("environment", connection.Environment.ToString());
                writer.WriteEndObject();
                break;

            case ConsoleHostTheme theme:
                writer.WriteString("theme", theme.Dark ? "dark" : "light");
                break;

            case ConsoleHostEcho echo:
                writer.WriteString("text", Cut(echo.Text, MaxTextLength));
                break;

            case ConsoleHostError failure:
                writer.WriteString("code", failure.Code);
                break;

            case ConsoleHostStrings strings:
                writer.WriteStartObject("strings");
                foreach (var (key, value) in strings.Strings)
                {
                    if (!StringKeys.Contains(key, StringComparer.Ordinal))
                    {
                        throw new ArgumentException("Unknown string key.", nameof(message));
                    }

                    writer.WriteString(key, Cut(value, MaxLabelLength));
                }

                writer.WriteEndObject();
                break;

            case ConsoleHostText text:
                if (text.Parts is < 1 or > MaxTextParts || text.Part < 0 || text.Part >= text.Parts || text.Text.Length > HostTextChunk)
                {
                    throw new ArgumentException("Invalid text part.", nameof(message));
                }

                WriteTab(writer, text.Tab);
                writer.WriteNumber("part", text.Part);
                writer.WriteNumber("parts", text.Parts);
                writer.WriteString("text", text.Text);
                writer.WriteString("mode", text.Replace ? "replace" : "load");
                break;

            case ConsoleHostTabActivate activate:
                WriteTab(writer, activate.Tab);
                break;

            case ConsoleHostTabClose close:
                WriteTab(writer, close.Tab);
                break;

            case ConsoleHostInvoke invoke:
                writer.WriteString("action", InvokeActions.Contains(invoke.Action, StringComparer.Ordinal)
                    ? invoke.Action
                    : throw new ArgumentException("Unknown action.", nameof(message)));
                break;

            case ConsoleHostState state:
                writer.WriteBoolean("running", state.Running);
                break;

            case ConsoleHostMarker marker:
                WriteTab(writer, marker.Tab);
                writer.WriteNumber("line", Math.Max(1, marker.Line));
                writer.WriteNumber("column", Math.Max(1, marker.Column));
                writer.WriteString("text", Cut(marker.Text, MaxTextLength));
                break;

            case ConsoleHostMarkerClear clear:
                WriteTab(writer, clear.Tab);
                break;

            case ConsoleHostResultsClear clear:
                WriteTab(writer, clear.Tab);
                break;

            case ConsoleHostResultBegin begin:
                WriteTab(writer, begin.Tab);
                writer.WriteString("result", RequireId(begin.Result, nameof(message)));
                writer.WriteString("title", Cut(begin.Title, MaxLabelLength));
                WriteColumns(writer, begin.Columns);
                writer.WriteNumber("rows", Math.Max(0, begin.RowCount));
                writer.WriteBoolean("truncated", begin.Truncated);
                writer.WriteBoolean("more", begin.CanFetchMore);
                break;

            case ConsoleHostResultColumns more:
                WriteTab(writer, more.Tab);
                writer.WriteString("result", RequireId(more.Result, nameof(message)));
                WriteColumns(writer, more.Columns);
                break;

            case ConsoleHostResultRows rows:
                WriteTab(writer, rows.Tab);
                writer.WriteString("result", RequireId(rows.Result, nameof(message)));
                writer.WriteStartArray("rows");
                foreach (var row in rows.Rows)
                {
                    writer.WriteStartArray();
                    foreach (var cell in row)
                    {
                        if (cell is null)
                        {
                            writer.WriteNullValue();
                        }
                        else
                        {
                            writer.WriteStringValue(Cut(cell, MaxCellDisplay));
                        }
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndArray();
                break;

            case ConsoleHostResultEnd end:
                WriteTab(writer, end.Tab);
                writer.WriteString("result", RequireId(end.Result, nameof(message)));
                break;

            case ConsoleHostLog log:
                WriteTab(writer, log.Tab);
                writer.WriteString("kind", log.IsError ? "error" : "info");
                writer.WriteString("time", Cut(log.Time, 32));
                writer.WriteString("text", Cut(log.Text, MaxTextLength));
                break;

            case ConsoleHostShow show:
                WriteTab(writer, show.Tab);
                writer.WriteString("panel", RequireId(show.Panel, nameof(message)));
                break;

            case ConsoleHostResultEdit edit:
                if (edit.Columns.Count > MaxEditColumns
                    || edit.Columns.Any(code => !EditKinds.Contains(code, StringComparer.Ordinal) && !LockCodes.Contains(code, StringComparer.Ordinal))
                    || edit.Keys.Any(key => key < 0 || key >= edit.Columns.Count))
                {
                    throw new ArgumentException("Invalid edit description.", nameof(message));
                }

                WriteTab(writer, edit.Tab);
                writer.WriteString("result", RequireId(edit.Result, nameof(message)));
                writer.WriteString("token", RequireId(edit.Token, nameof(message)));
                writer.WriteBoolean("editable", edit.Editable);
                writer.WriteString("reason", Cut(edit.Reason, MaxTextLength));
                writer.WriteBoolean("insert", edit.CopyInsert);
                writer.WriteStartArray("columns");
                foreach (var code in edit.Columns)
                {
                    writer.WriteStringValue(code);
                }

                writer.WriteEndArray();
                writer.WriteStartArray("keys");
                foreach (var key in edit.Keys)
                {
                    writer.WriteNumberValue(key);
                }

                writer.WriteEndArray();
                break;

            case ConsoleHostEditInvalid invalid:
                if (invalid.Change < 0 || invalid.Column < -1)
                {
                    throw new ArgumentException("Invalid change or column.", nameof(message));
                }

                WriteTab(writer, invalid.Tab);
                writer.WriteString("result", RequireId(invalid.Result, nameof(message)));
                writer.WriteNumber("change", invalid.Change);
                writer.WriteNumber("column", invalid.Column);
                writer.WriteString("text", Cut(invalid.Text, MaxTextLength));
                break;

            case ConsoleHostEditSaved saved:
                WriteTab(writer, saved.Tab);
                writer.WriteString("result", RequireId(saved.Result, nameof(message)));
                break;

            case ConsoleHostCompletions completions:
                RequireId(completions.Id, nameof(message));
                if (completions.Items.Count > MaxCompletions || completions.Start < 0 || completions.End < completions.Start
                    || completions.Items.Any(item => item.Insert.Length > MaxTextLength))
                {
                    throw new ArgumentException("Invalid suggestions.", nameof(message));
                }

                writer.WriteNumber("start", completions.Start);
                writer.WriteNumber("end", completions.End);
                writer.WriteBoolean("incomplete", completions.IsIncomplete);
                WriteItems(writer, completions.Items, WriteCompletion);
                break;

            case ConsoleHostProblems problems:
                if (problems.Items.Count > MaxProblems || problems.Items.Any(item => item.Start < 0 || item.End < item.Start))
                {
                    throw new ArgumentException("Invalid problems.", nameof(message));
                }

                WriteTab(writer, problems.Tab);
                WriteItems(writer, problems.Items, WriteProblem);
                break;
        }
    }

    private static void WriteItems<T>(Utf8JsonWriter writer, IReadOnlyList<T> items, Action<Utf8JsonWriter, T> write)
    {
        writer.WriteStartArray("items");
        foreach (var item in items)
        {
            write(writer, item);
        }

        writer.WriteEndArray();
    }

    private static void WriteCompletion(Utf8JsonWriter writer, SqlSuggestion item)
    {
        writer.WriteStartObject();
        writer.WriteString("label", Cut(item.Label, MaxLabelLength));
        writer.WriteString("insert", item.Insert);
        writer.WriteString("kind", CompletionKinds[(int)item.Kind]);
        writer.WriteString("detail", Cut(item.Detail ?? string.Empty, MaxLabelLength));
        writer.WriteBoolean("snippet", item.IsSnippet);
        writer.WriteEndObject();
    }

    private static void WriteProblem(Utf8JsonWriter writer, ConsoleProblemView problem)
    {
        writer.WriteStartObject();
        writer.WriteNumber("start", problem.Start);
        writer.WriteNumber("end", problem.End);
        writer.WriteString("kind", problem.IsTable ? "table" : "syntax");
        writer.WriteString("text", Cut(problem.Text, MaxLabelLength));
        writer.WriteEndObject();
    }

    private static void WriteColumns(Utf8JsonWriter writer, IReadOnlyList<ConsoleColumnView> columns)
    {
        writer.WriteStartArray("columns");
        foreach (var column in columns)
        {
            WriteColumn(writer, column);
        }

        writer.WriteEndArray();
    }

    private static void WriteColumn(Utf8JsonWriter writer, ConsoleColumnView column)
    {
        writer.WriteStartObject();
        writer.WriteString("name", Cut(column.Name, MaxLabelLength));
        writer.WriteString("type", Cut(column.Type, MaxLabelLength));
        writer.WriteBoolean("numeric", column.Numeric);
        writer.WriteBoolean("masked", column.Masked);
        writer.WriteEndObject();
    }

    private static void WriteTab(Utf8JsonWriter writer, string tab) => writer.WriteString("tab", RequireId(tab, "message"));

    private static string RequireId(string? id, string parameter) =>
        IsValidId(id) ? id! : throw new ArgumentException("Invalid id.", parameter);

    /// <summary>Types the page shows right-aligned: integers, decimals and floating point of the three engines.</summary>
    private static bool IsNumericType(string type)
    {
        var upper = type.ToUpperInvariant();
        return upper.Contains("INT", StringComparison.Ordinal)
            || upper.Contains("NUMBER", StringComparison.Ordinal)
            || upper.Contains("NUMERIC", StringComparison.Ordinal)
            || upper.Contains("DECIMAL", StringComparison.Ordinal)
            || upper.Contains("FLOAT", StringComparison.Ordinal)
            || upper.Contains("DOUBLE", StringComparison.Ordinal)
            || upper.Contains("REAL", StringComparison.Ordinal)
            || upper.Contains("MONEY", StringComparison.Ordinal);
    }

    /// <summary>At most <paramref name="max"/> characters ("…" marks a cut), never ending inside a surrogate pair.</summary>
    private static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        if (max <= 0)
        {
            return string.Empty;
        }

        var length = max - 1;
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length] + "…";
    }

    /// <summary>Line breaks and tabs become spaces: the grid shows one line per row.</summary>
    private static string OneLine(string text) =>
        text.AsSpan().IndexOfAny('\r', '\n', '\t') < 0
            ? text
            : text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');

    private static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool TryId(JsonElement payload, string name, out string value)
    {
        value = string.Empty;
        if (!payload.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (!IsValidId(text))
        {
            return false;
        }

        value = text!;
        return true;
    }

    private static bool TryText(JsonElement payload, string name, int max, out string value)
    {
        value = string.Empty;
        if (!payload.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { } text
            || text.Length > max)
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryInt(JsonElement payload, string name, int min, int max, out int value)
    {
        value = 0;
        return payload.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value)
            && value >= min
            && value <= max;
    }

    /// <summary>True when every property of <paramref name="element"/> is one of <paramref name="allowed"/>, each once.</summary>
    private static bool OnlyProperties(JsonElement element, params string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Puts back together the text of a tab that the page sent in <see cref="ConsolePageText"/> parts. Part 0 starts a new text;
/// a part out of order (or for another tab) drops what was being assembled, so a half text is never used.
/// </summary>
public sealed class ConsoleTextAssembler
{
    private readonly StringBuilder _builder = new();
    private string? _tab;
    private int _next;
    private int _parts;

    /// <summary>The whole text once its last part arrived; null while parts are missing or after a part out of order.</summary>
    public string? Add(ConsolePageText part)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (part.Part == 0)
        {
            _builder.Clear();
            _tab = part.Tab;
            _parts = part.Parts;
            _next = 0;
        }
        else if (part.Tab != _tab || part.Parts != _parts || part.Part != _next)
        {
            Reset();
            return null;
        }

        _builder.Append(part.Text);
        _next = part.Part + 1;
        if (_next < _parts)
        {
            return null;
        }

        var text = _builder.ToString();
        Reset();
        return text;
    }

    private void Reset()
    {
        _builder.Clear();
        _tab = null;
        _next = 0;
        _parts = 0;
    }
}
