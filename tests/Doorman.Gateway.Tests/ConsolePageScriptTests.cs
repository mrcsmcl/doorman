namespace Doorman.Gateway.Tests;

using System.Text.Json;

/// <summary>
/// The page's part in suggestions and marks (assist.js and page.js, phase 4.4), run in Node with a stand-in for Monaco that has
/// models, positions, markers and the completion provider. What the real editor draws is not covered.
/// </summary>
public sealed class ConsolePageScriptTests
{
    /// <summary>Loads the page and runs the body of the test, which returns what is checked.</summary>
    private const string Harness = """
        'use strict';
        const fs = require('fs');
        const vm = require('vm');
        const input = JSON.parse(fs.readFileSync(0, 'utf8'));
        const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

        function element() {
          return {
            hidden: false, dataset: {}, style: {}, classList: { add() {}, toggle() {} }, textContent: '',
            appendChild() {}, setAttribute() {}, addEventListener() {}
          };
        }

        const elements = {};
        const document = {
          documentElement: element(),
          getElementById: (id) => elements[id] || (elements[id] = element()),
          createElement: element,
          createDocumentFragment: element
        };

        class Model {
          constructor(text) { this.version = 1; this.listeners = []; this.set(text); }
          set(text) {
            const crlf = (text.match(/\r\n/g) || []).length * 2 > (text.match(/\n/g) || []).length;
            this.text = text.replace(/\r\n|\n/g, crlf ? '\r\n' : '\n');
          }
          onDidChangeContent(listener) { this.listeners.push(listener); }
          setValue(text) { this.set(text); this.version++; this.listeners.forEach((f) => f()); }
          getValue() { return this.text; }
          getValueLength() { return this.text.length; }
          getVersionId() { return this.version; }
          getLineContent(line) { return this.text.split(/\r?\n/)[line - 1]; }
          getLineCount() { return this.text.split('\n').length; }
          getLineMaxColumn(line) { return this.getLineContent(line).length + 1; }
          getOffsetAt(position) {
            let at = 0;
            for (let line = 1; line < position.lineNumber; line++) { at = this.text.indexOf('\n', at) + 1; }
            return at + position.column - 1;
          }
          getPositionAt(offset) {
            const before = this.text.slice(0, offset);
            return { lineNumber: before.split('\n').length, column: offset - before.lastIndexOf('\n') };
          }
          getFullModelRange() { return null; }
          pushEditOperations(a, edits) { this.setValue(edits[0].text); }
          dispose() {}
        }

        const markers = {};
        let provider = null;
        const editor = {
          model: null, position: { lineNumber: 1, column: 1 }, cursorListeners: [],
          setModel(model) { this.model = model; }, getModel() { return this.model; },
          getPosition() { return this.position; },
          getSelection() { return { getStartPosition: () => this.position, getEndPosition: () => this.position }; },
          setPosition(position) { this.position = position; this.cursorListeners.forEach((f) => f()); },
          onDidChangeCursorPosition(listener) { this.cursorListeners.push(listener); },
          saveViewState() {}, restoreViewState() {}, focus() {}, addCommand() {}, revealLineInCenterIfOutsideViewport() {}
        };
        const keys = new Proxy({}, { get: (target, name) => String(name) });
        const monaco = {
          KeyMod: { CtrlCmd: 1, Shift: 2, Alt: 4 }, KeyCode: {}, MarkerSeverity: { Error: 8, Warning: 4 },
          editor: {
            create: () => editor, createModel: (text) => new Model(text), setTheme() {}, setModelLanguage() {},
            setModelMarkers(model, owner, list) { markers[owner] = list; }
          },
          languages: {
            register() {}, setMonarchTokensProvider() {}, setLanguageConfiguration() {},
            CompletionItemKind: keys, CompletionItemInsertTextRule: { InsertAsSnippet: 4 },
            registerCompletionItemProvider(languages, value) { provider = value; }
          }
        };
        const posted = [];
        let receive = null;
        const window = {
          chrome: { webview: { postMessage: (text) => posted.push(JSON.parse(text)), addEventListener: (name, f) => { receive = f; } } },
          doormanGrid: { create: () => ({ show() {}, refresh() {} }), pendingCount: () => 0 }
        };
        window.require = (names, ready) => ready(monaco, { language: { keywords: [] }, conf: { autoClosingPairs: [], surroundingPairs: [] } }, {});
        window.require.config = () => {};
        const context = vm.createContext({ window, document, self: {}, setTimeout, clearTimeout, Promise });
        for (const file of process.argv.slice(2)) {
          vm.runInContext(fs.readFileSync(file, 'utf8'), context, { filename: file });
        }

        const host = (type, payload, id) => receive({ data: JSON.stringify(Object.assign({ v: 1, type, payload }, id ? { id } : {})) });
        const load = (text) => host('text', { tab: 't1', part: 0, parts: 1, text, mode: 'load' });
        const take = (type) => posted.splice(0).filter((message) => message.type === type);
        const token = () => { const t = { cancel: null, onCancellationRequested(f) { t.cancel = f; } }; return t; };
        const item = (label, kind, more) => Object.assign({ label, insert: label, kind, detail: '', snippet: false }, more);
        const ask = (offset, trigger, stop) =>
          provider.provideCompletionItems(editor.model, editor.model.getPositionAt(offset), { triggerCharacter: trigger }, stop);
        const problem = (start, end, kind) => ({ start, end, kind, text: 'x' });
        const shown = () => (markers['doorman-check'] || []).map((m) => [m.startLineNumber, m.startColumn, m.endLineNumber, m.endColumn, m.severity]);
        const start = (text) => {
          host('connection', { connection: { name: 'VENDAS_DEV', kind: 'SqlServer', environment: 'Development' } });
          load(text);
          host('tab-activate', { tab: 't1' });
          posted.length = 0;
        };

        (async () => {
          process.stdout.write(JSON.stringify(await (BODY)()));
          process.exit(0);
        })().catch((error) => { console.error(error); process.exit(1); });
        """;

    private static JsonElement Run(string body) => NodeRunner.Run(
        Harness.Replace("BODY", "async () => {" + body + "}", StringComparison.Ordinal), new { }, "bridge.js", "assist.js", "page.js");

    [NodeFact]
    public void A_question_goes_after_the_text_and_its_answer_becomes_the_list()
    {
        var output = Run("""
            start('SELECT 1\nSELECT [Va');
            editor.model.setValue('SELECT 1\nSELECT [Val');
            const pending = ask(20, undefined);
            const sent = posted.splice(0);
            host('completions', { start: 16, end: 20, incomplete: true, items: [
              item('Valor Bruto', 'column', { insert: '[Valor Bruto]', detail: 'int' }), item('sel', 'snippet', { insert: 'SELECT $1', snippet: true })] }, sent[1].id);
            return { sent, list: await pending };
            """);

        var sent = output.GetProperty("sent");
        Assert.Equal(["text", "complete"], sent.EnumerateArray().Select(message => message.GetProperty("type").GetString()!));
        Assert.Equal("""{"tab":"t1","offset":20,"auto":false}""", sent[1].GetProperty("payload").GetRawText());
        Assert.True(ConsoleBridge.TryParse(sent[1].GetRawText(), out _, out _, out _));
        var list = output.GetProperty("list");
        Assert.True(list.GetProperty("incomplete").GetBoolean());
        Assert.Equal(
            """{"label":{"label":"Valor Bruto","description":"int"},"kind":"Field","insertText":"[Valor Bruto]","filterText":"[valor bruto","sortText":"00000","range":{"startLineNumber":2,"startColumn":8,"endLineNumber":2,"endColumn":12}}""",
            list.GetProperty("suggestions")[0].GetRawText());
        Assert.Equal(4, list.GetProperty("suggestions")[1].GetProperty("insertTextRules").GetInt32());
    }

    [NodeFact]
    public void Every_question_is_answered_even_when_nothing_comes()
    {
        var output = Run("""
            start('SELECT ');
            const first = ask(7, ' ');
            const second = ask(7, undefined);
            const stop = token();
            const ids = take('complete').map((m) => m.id);
            host('completions', { start: 7, end: 7, incomplete: false, items: [item('old', 'table')] }, ids[0]);
            const third = ask(7, undefined, stop);
            stop.cancel();
            const fourth = ask(7, undefined);
            host('connection', { connection: null });
            const none = await ask(7, undefined);
            const lists = await Promise.all([first, second, third, fourth]);
            return { ids, sizes: lists.map((list) => list.suggestions.length), none: none.suggestions.length };
            """);

        Assert.Equal(2, output.GetProperty("ids").EnumerateArray().Select(id => id.GetString()).Distinct().Count());
        Assert.Equal("[0,0,0,0]", output.GetProperty("sizes").GetRawText());
        Assert.Equal(0, output.GetProperty("none").GetInt32());
    }

    [NodeFact]
    public void An_answer_that_does_not_come_ends_by_itself()
    {
        var output = Run("""
            start('SELECT ');
            return (await ask(7, undefined)).suggestions.length;
            """);

        Assert.Equal(0, output.GetInt32());
    }

    [NodeFact]
    public void Marks_are_shown_for_the_text_they_were_found_in_only()
    {
        var output = Run("""
            start('SELECT *\r\nFROM NADA');
            host('problems', { tab: 't1', items: [problem(15, 19, 'table'), problem(0, 6, 'syntax')] });
            const loaded = shown();
            editor.model.setValue('SELECT *\r\n  FROM NADA');
            host('problems', { tab: 't1', items: [] });
            const typing = shown();
            await wait(400);
            const id = take('text')[0].id;
            editor.setPosition({ lineNumber: 1, column: 5 });
            const waiting = shown();
            host('problems', { tab: 't1', items: [problem(1, 2, 'syntax')] }, 'v999');
            const stale = shown();
            host('problems', { tab: 't1', items: [problem(17, 21, 'table')] }, id);
            const checked = shown();
            host('connection', { connection: null });
            return { loaded, typing, waiting, stale, checked, cleared: shown() };
            """);

        const string first = "[[2,6,2,10,4],[1,1,1,7,8]]";
        Assert.Equal(first, output.GetProperty("loaded").GetRawText());
        Assert.Equal(first, output.GetProperty("typing").GetRawText());
        Assert.Equal(first, output.GetProperty("waiting").GetRawText());
        Assert.Equal(first, output.GetProperty("stale").GetRawText());
        Assert.Equal("[[2,8,2,12,4]]", output.GetProperty("checked").GetRawText());
        Assert.Equal("[]", output.GetProperty("cleared").GetRawText());
    }

    [NodeFact]
    public void The_name_being_written_is_not_marked_and_run_errors_stay()
    {
        var output = Run("""
            start('SELECT * FROM NADA x');
            host('marker', { tab: 't1', line: 1, column: 3, text: 'erro' });
            editor.setPosition({ lineNumber: 1, column: 19 });
            host('problems', { tab: 't1', items: [problem(14, 18, 'table')] });
            const inside = shown();
            editor.setPosition({ lineNumber: 1, column: 21 });
            const outside = shown();
            host('problems', { tab: 't1', items: [] });
            return { inside, outside, after: shown(), errors: markers.doorman.length };
            """);

        Assert.Equal("[]", output.GetProperty("inside").GetRawText());
        Assert.Equal("[[1,15,1,19,4]]", output.GetProperty("outside").GetRawText());
        Assert.Equal("[]", output.GetProperty("after").GetRawText());
        Assert.Equal(1, output.GetProperty("errors").GetInt32());
    }

    [NodeFact]
    public void Text_whose_line_breaks_the_editor_changed_is_sent_before_its_marks_count()
    {
        var output = Run("""
            start('A\r\nB\r\nC\nFROM NADA');
            host('problems', { tab: 't1', items: [problem(12, 16, 'table')] });
            const before = shown().length;
            const pending = ask(3, undefined);
            const text = take('text');
            host('problems', { tab: 't1', items: [problem(14, 18, 'table')] }, text[0].id);
            return { before, text: text[0].payload.text, after: shown() };
            """);

        Assert.Equal(0, output.GetProperty("before").GetInt32());
        Assert.Equal("A\r\nB\r\nC\r\nFROM NADA", output.GetProperty("text").GetString());
        Assert.Equal("[[4,6,4,10,4]]", output.GetProperty("after").GetRawText());
    }

    [NodeFact]
    public void The_page_knows_every_kind_of_suggestion()
    {
        var output = Run("return [window.doormanBridge.completionKinds, window.doormanAssist.kinds];");

        foreach (var kinds in output.EnumerateArray())
        {
            Assert.Equal(ConsoleBridge.CompletionKinds, kinds.EnumerateArray().Select(kind => kind.GetString()!));
        }
    }
}
