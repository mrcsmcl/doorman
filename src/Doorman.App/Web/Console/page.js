// The Console page (phases 4.1 to 4.4): Monaco editor with one model per tab, and the results area (one tab per result
// set, Mensagens and Plano) with editing in the grid when the app allows it. The app owns files, runs, results and saving;
// this page shows them and sends what the person does through the bridge. Every word on screen comes from the app
// ("strings"); the page has none of its own.
(function () {
  'use strict';

  var bridge = window.doormanBridge;
  var assist = window.doormanAssist;
  var TEXT_DELAY = 300;
  var MAX_LOG = 500;

  // Longer than this is a script (SqlCompletion.MaxTextLength): the app suggests nothing in it.
  var MAX_ASSIST = 500000;

  var strings = {};
  bridge.stringKeys.forEach(function (key) { strings[key] = ''; });

  var monaco = null;
  var editor = null;
  var connectionKind = null;
  var theme = 'light';
  var running = false;
  var activeTab = null;
  var tabs = Object.create(null);
  var pendingText = Object.create(null);
  var quiet = false;
  var questions = assist.createRequests();

  var resultsTabs = document.getElementById('results-tabs');
  var resultsBar = document.getElementById('results-bar');
  var resultsInfo = document.getElementById('results-info');
  var resultsEdit = document.getElementById('results-edit');
  var editActions = document.getElementById('edit-actions');
  var gridHost = document.getElementById('results-grid');
  var logHost = document.getElementById('results-log');
  var emptyHost = document.getElementById('results-empty');
  var runningHost = document.getElementById('results-running');
  var splitter = document.getElementById('splitter');
  var buttons = {
    more: document.getElementById('action-more'),
    csv: document.getElementById('action-csv'),
    json: document.getElementById('action-json'),
    copy: document.getElementById('action-copy'),
    insert: document.getElementById('action-insert')
  };
  var editButtons = {
    add: document.getElementById('edit-add'),
    remove: document.getElementById('edit-delete'),
    setNull: document.getElementById('edit-null'),
    review: document.getElementById('edit-review'),
    discard: document.getElementById('edit-discard')
  };

  var grid = window.doormanGrid.create(gridHost, {
    strings: strings,
    onCopy: function (from, to) {
      var tab = tabs[activeTab];
      if (tab && tab.panel !== 'messages') {
        bridge.send('copy-rows', { tab: activeTab, result: tab.panel, from: from, to: to });
      }
    },
    onReveal: function (column) {
      var tab = tabs[activeTab];
      if (tab && tab.byId[tab.panel]) {
        bridge.send('reveal', { tab: activeTab, result: tab.panel, column: column });
      }
    },
    onChange: function () {
      var tab = tabs[activeTab];
      var set = tab && tab.byId[tab.panel];
      if (set) {
        drawBar(set);
      }
    },
    isBusy: function () { return running; }
  });

  function format(text, value) {
    return text.replace('{0}', String(value));
  }

  // ---- Tabs and their state ----------------------------------------------------------------------------------------

  function tabState(id) {
    var tab = tabs[id];
    if (!tab) {
      tab = {
        id: id,
        model: null,
        view: null,
        sets: [],
        byId: Object.create(null),
        log: [],
        panel: 'messages',
        timer: 0,
        textId: undefined,
        isExact: true,
        problems: [],
        problemsId: undefined
      };
      tabs[id] = tab;
    }

    return tab;
  }

  function languageFor(kind) {
    if (kind === 'PostgreSql') {
      return 'pgsql';
    }

    if (kind === 'MySql') {
      return 'mysql';
    }

    return kind === 'SqlServer' ? 'sql' : 'doorman-sql';
  }

  function ensureModel(tab, text) {
    if (!monaco) {
      tab.initial = text;
      return;
    }

    if (!tab.model) {
      tab.model = monaco.editor.createModel(text, languageFor(connectionKind));
      tab.model.onDidChangeContent(function () {
        if (!quiet) {
          scheduleText(tab);
        }
      });
    } else if (tab.model.getValue() !== text) {
      quiet = true;
      tab.model.setValue(text);
      quiet = false;
      clearTimeout(tab.timer);
      tab.timer = 0;
    }

    // Until it is edited, this text is the one the app has, unless the editor had to change its line breaks.
    tab.textId = undefined;
    tab.isExact = tab.model.getValue() === text;
    setProblems(tab, [], undefined);
  }

  function scheduleText(tab) {
    clearTimeout(tab.timer);
    tab.timer = setTimeout(function () { flushText(tab); }, TEXT_DELAY);
  }

  // Sends the tab's text now (before a run or a command), so the app works on what is on screen.
  function flushText(tab) {
    clearTimeout(tab.timer);
    tab.timer = 0;
    if (tab.model) {
      tab.textId = 'v' + tab.model.getVersionId();
      bridge.sendText(tab.id, tab.model.getValue(), tab.textId);
    }
  }

  function activate(id) {
    var previous = tabs[activeTab];
    if (previous && editor && previous.model) {
      previous.view = editor.saveViewState();
    }

    activeTab = id;
    var tab = tabState(id);
    if (editor && tab.model) {
      editor.setModel(tab.model);
      if (tab.view) {
        editor.restoreViewState(tab.view);
      }

      drawProblems(tab);
      editor.focus();
    }

    drawResults();
  }

  function close(id) {
    var tab = tabs[id];
    if (!tab) {
      return;
    }

    clearTimeout(tab.timer);
    if (tab.model) {
      tab.model.dispose();
    }

    delete tabs[id];
    delete pendingText[id];
    if (activeTab === id) {
      activeTab = null;
      drawResults();
    }
  }

  // ---- Editor ------------------------------------------------------------------------------------------------------

  function offsets() {
    var model = editor.getModel();
    var selection = editor.getSelection();
    var start = model.getOffsetAt(selection.getStartPosition());
    var end = model.getOffsetAt(selection.getEndPosition());
    var cursor = model.getOffsetAt(editor.getPosition());
    return { selectionStart: start, selectionEnd: end, cursor: cursor };
  }

  function run(mode) {
    var tab = tabs[activeTab];
    if (!editor || !tab || !tab.model || running) {
      return;
    }

    flushText(tab);
    var where = offsets();
    bridge.send('run', {
      tab: tab.id,
      mode: mode,
      selectionStart: where.selectionStart,
      selectionEnd: where.selectionEnd,
      cursor: where.cursor
    });
  }

  function explain() {
    var tab = tabs[activeTab];
    if (!editor || !tab || !tab.model || running) {
      return;
    }

    flushText(tab);
    var where = offsets();
    bridge.send('explain', {
      tab: tab.id,
      selectionStart: where.selectionStart,
      selectionEnd: where.selectionEnd,
      cursor: where.cursor
    });
  }

  function command(name) {
    var tab = tabs[activeTab];
    if (!tab || !tab.model) {
      return;
    }

    flushText(tab);
    bridge.send('command', { name: name });
  }

  // ---- Writing help ------------------------------------------------------------------------------------------------

  // Suggestions: the app answers from the tab's text and the names of the connection's database.
  function suggest(model, position, context, token) {
    var tab = tabs[activeTab];
    if (!tab || tab.model !== model || connectionKind === null || model.getValueLength() > MAX_ASSIST) {
      return { suggestions: [] };
    }

    if (tab.timer || tab.textId === undefined) {
      flushText(tab);
    }

    var offset = model.getOffsetAt(position);
    var line = model.getLineContent(position.lineNumber);
    return questions.ask(function (id) {
      return bridge.send('complete', { tab: tab.id, offset: offset, auto: context.triggerCharacter === ' ' }, id);
    }, token).then(function (answer) {
      return assist.toList(monaco, answer, offset, position, line);
    });
  }

  function setProblems(tab, items, id) {
    tab.problems = items;
    tab.problemsId = id;
    drawProblems(tab);
  }

  // Marks of their own: the ones of a failed run stay, whatever is checked meanwhile.
  function drawProblems(tab) {
    if (!monaco || !tab.model || tab.timer || tab.problemsId !== tab.textId) {
      return; // edited since: the next check brings the new places
    }

    var cursor = tab.id === activeTab && editor.getModel() === tab.model ? tab.model.getOffsetAt(editor.getPosition()) : null;
    monaco.editor.setModelMarkers(tab.model, 'doorman-check', assist.visibleProblems(tab.problems, cursor).map(function (item) {
      var start = tab.model.getPositionAt(item.start);
      var end = tab.model.getPositionAt(Math.max(item.end, item.start + 1));
      return {
        severity: item.kind === 'table' ? monaco.MarkerSeverity.Warning : monaco.MarkerSeverity.Error,
        message: item.text,
        startLineNumber: start.lineNumber,
        startColumn: start.column,
        endLineNumber: end.lineNumber,
        endColumn: end.column
      };
    }));
  }

  function registerLanguages(sql, pgsql) {
    monaco.languages.register({ id: 'sql' });
    monaco.languages.setMonarchTokensProvider('sql', sql.language);
    monaco.languages.setLanguageConfiguration('sql', sql.conf);

    monaco.languages.register({ id: 'pgsql' });
    monaco.languages.setMonarchTokensProvider('pgsql', pgsql.language);
    monaco.languages.setLanguageConfiguration('pgsql', pgsql.conf);

    // Oracle: the generic SQL rules plus the words they add.
    var extra = ['VARCHAR2', 'NVARCHAR2', 'NUMBER', 'CLOB', 'NCLOB', 'BLOB', 'RAW', 'ROWNUM', 'ROWID', 'SYSDATE',
      'SYSTIMESTAMP', 'DUAL', 'MINUS', 'CONNECT', 'PRIOR', 'START', 'NVL', 'NVL2', 'DECODE', 'TO_CHAR', 'TO_DATE',
      'TO_NUMBER', 'TRUNC', 'SUBSTR', 'INSTR', 'LISTAGG', 'MERGE', 'SEQUENCE', 'NEXTVAL', 'CURRVAL', 'PACKAGE', 'BODY',
      'LOOP', 'EXIT', 'ELSIF', 'EXCEPTION', 'RAISE', 'PRAGMA', 'BULK', 'COLLECT', 'FORALL', 'LIMIT', 'FETCH', 'OFFSET'];
    var keywords = sql.language.keywords.slice();
    extra.forEach(function (word) {
      if (keywords.indexOf(word) < 0) {
        keywords.push(word);
      }
    });
    var oracle = Object.assign({}, sql.language, { keywords: keywords });
    monaco.languages.register({ id: 'doorman-sql' });
    monaco.languages.setMonarchTokensProvider('doorman-sql', oracle);
    monaco.languages.setLanguageConfiguration('doorman-sql', sql.conf);

    // MySQL: "#" comments, "--" only before a blank, `names`, and "..." as a string with backslash escapes.
    var mySqlKeywords = sql.language.keywords.slice();
    ['AUTO_INCREMENT', 'CALL', 'DELAYED', 'DISTINCTROW', 'DIV', 'DUAL', 'DUPLICATE', 'ENGINE', 'ENUM', 'EXPLAIN', 'FORCE',
      'IGNORE', 'JSON_TABLE', 'LATERAL', 'LIMIT', 'LOCK', 'LOW_PRIORITY', 'MODE', 'OFFSET', 'PARTITION', 'QUICK', 'RECURSIVE',
      'REGEXP', 'RENAME', 'REPLACE', 'RLIKE', 'SEPARATOR', 'SHARE', 'STRAIGHT_JOIN', 'TRUNCATE', 'UNSIGNED', 'WINDOW', 'XOR',
      'ZEROFILL'].forEach(function (word) {
      if (mySqlKeywords.indexOf(word) < 0) {
        mySqlKeywords.push(word);
      }
    });
    var mySqlRules = Object.assign({}, sql.language.tokenizer, {
      comments: [[/#.*/, 'comment'], [/--(?=\s|$).*/, 'comment'], [/\/\*/, { token: 'comment.quote', next: '@comment' }]],
      strings: [
        [/[nN]?'/, { token: 'string', next: '@string' }],
        [/"/, { token: 'string', next: '@doubleString' }]
      ],
      string: [[/[^'\\]+/, 'string'], [/\\./, 'string'], [/''/, 'string'], [/\\$/, 'string'], [/'/, { token: 'string', next: '@pop' }]],
      doubleString: [[/[^"\\]+/, 'string'], [/\\./, 'string'], [/""/, 'string'], [/\\$/, 'string'], [/"/, { token: 'string', next: '@pop' }]],
      complexIdentifiers: [[/`/, { token: 'identifier.quote', next: '@backtickIdentifier' }]],
      backtickIdentifier: [[/[^`]+/, 'identifier'], [/``/, 'identifier'], [/`/, { token: 'identifier.quote', next: '@pop' }]]
    });
    var quotes = [{ open: '`', close: '`' }];
    monaco.languages.register({ id: 'mysql' });
    monaco.languages.setMonarchTokensProvider('mysql', Object.assign({}, sql.language, { keywords: mySqlKeywords, tokenizer: mySqlRules }));
    monaco.languages.setLanguageConfiguration('mysql', Object.assign({}, sql.conf, {
      autoClosingPairs: sql.conf.autoClosingPairs.concat(quotes),
      surroundingPairs: sql.conf.surroundingPairs.concat(quotes)
    }));
  }

  function startEditor(api, sql, pgsql) {
    monaco = api;
    registerLanguages(sql, pgsql);
    monaco.languages.registerCompletionItemProvider(['sql', 'pgsql', 'mysql', 'doorman-sql'], {
      triggerCharacters: ['.', ' ', '[', '"', '`'],
      provideCompletionItems: suggest
    });
    editor = monaco.editor.create(document.getElementById('editor'), {
      model: null,
      theme: theme === 'dark' ? 'vs-dark' : 'vs',
      automaticLayout: true,
      fontFamily: '"Cascadia Mono", Consolas, monospace',
      fontSize: 14,
      minimap: { enabled: false },
      scrollBeyondLastLine: false,
      renderWhitespace: 'selection',
      tabSize: 4,
      insertSpaces: true,
      wordBasedSuggestions: 'off',
      acceptSuggestionOnEnter: 'smart',
      fixedOverflowWidgets: true,
      contextmenu: true,
      links: false
    });

    editor.onDidChangeCursorPosition(function () {
      var tab = tabs[activeTab];
      if (tab && tab.problems.length > 0) {
        drawProblems(tab);
      }
    });

    var KeyMod = monaco.KeyMod;
    var KeyCode = monaco.KeyCode;
    editor.addCommand(KeyCode.F5, function () { run('all'); });
    editor.addCommand(KeyMod.CtrlCmd | KeyCode.Enter, function () { run('current'); });
    editor.addCommand(KeyMod.CtrlCmd | KeyCode.KeyS, function () { command('save'); });
    editor.addCommand(KeyMod.Shift | KeyMod.Alt | KeyCode.KeyF, function () { command('format'); });
    editor.addCommand(KeyCode.Escape, function () {
      if (running) {
        bridge.send('cancel', {});
      }
    }, '!suggestWidgetVisible && !findWidgetVisible');

    Object.keys(tabs).forEach(function (id) {
      var tab = tabs[id];
      if (tab.initial !== undefined) {
        ensureModel(tab, tab.initial);
        delete tab.initial;
      }
    });

    if (activeTab) {
      activate(activeTab);
    }

    bridge.send('ready', {});
  }

  // ---- Results -----------------------------------------------------------------------------------------------------

  function addLog(tab, kind, time, text) {
    tab.log.push({ kind: kind, time: time, text: text });
    if (tab.log.length > MAX_LOG) {
      tab.log.shift();
    }
  }

  function setLabel(button, text) {
    button.textContent = text;
    button.title = text;
  }

  function drawResults() {
    var tab = tabs[activeTab];
    resultsTabs.textContent = '';
    if (!tab) {
      showPanel(null);
      return;
    }

    var entries = tab.sets.map(function (set) { return { id: set.id, title: set.title }; });
    entries.push({ id: 'messages', title: strings.messages });
    entries.push({ id: 'plan', title: strings.plan });

    entries.forEach(function (entry) {
      var button = document.createElement('button');
      button.type = 'button';
      button.className = 'results-tab';
      button.setAttribute('role', 'tab');
      button.setAttribute('aria-selected', entry.id === tab.panel ? 'true' : 'false');
      if (entry.id === 'messages' && tab.log.some(function (line) { return line.kind === 'error'; })) {
        button.classList.add('has-error');
      }

      button.textContent = entry.title;
      button.addEventListener('click', function () {
        tab.panel = entry.id;
        drawResults();
      });
      resultsTabs.appendChild(button);
    });

    showPanel(tab);
  }

  function showPanel(tab) {
    var set = tab ? tab.byId[tab.panel] : null;
    runningHost.hidden = !running;
    runningHost.textContent = strings.running;
    if (!tab) {
      gridHost.hidden = true;
      logHost.hidden = true;
      resultsBar.hidden = true;
      emptyHost.hidden = false;
      emptyHost.textContent = strings.noResults;
      return;
    }

    if (tab.panel === 'messages') {
      gridHost.hidden = true;
      resultsBar.hidden = true;
      emptyHost.hidden = tab.log.length > 0;
      emptyHost.textContent = strings.noResults;
      logHost.hidden = tab.log.length === 0;
      drawLog(tab);
      return;
    }

    logHost.hidden = true;
    if (!set) {
      gridHost.hidden = true;
      resultsBar.hidden = true;
      emptyHost.hidden = false;
      emptyHost.textContent = tab.panel === 'plan' ? strings.noPlan : strings.noResults;
      return;
    }

    emptyHost.hidden = true;
    gridHost.hidden = false;
    resultsBar.hidden = false;
    drawBar(set);
    grid.show(set);
  }

  function drawBar(set) {
    var edit = set.edit;
    var count = window.doormanGrid.pendingCount(set);
    resultsInfo.textContent = format(set.truncated ? strings.rowsTruncated : strings.rows, set.rows.length.toLocaleString('pt-BR'));
    resultsEdit.textContent = !edit ? '' : edit.editable
      ? (count > 0 ? format(strings.pending, count.toLocaleString('pt-BR')) : '')
      : format(strings.readOnly, edit.reason);
    resultsEdit.title = resultsEdit.textContent;
    resultsEdit.classList.toggle('has-pending', count > 0);
    setLabel(buttons.more, strings.more);
    setLabel(buttons.csv, strings.exportCsv);
    setLabel(buttons.json, strings.exportJson);
    setLabel(buttons.copy, strings.copy);
    setLabel(buttons.insert, strings.copyInsert);
    setLabel(editButtons.add, strings.addRow);
    setLabel(editButtons.remove, strings.deleteRow);
    setLabel(editButtons.setNull, strings.setNull);
    setLabel(editButtons.review, strings.review);
    setLabel(editButtons.discard, strings.discard);
    buttons.more.hidden = !set.more;

    // "Buscar mais" reloads the rows: not while changes are pending.
    buttons.more.disabled = running || !set.complete || count > 0;
    buttons.csv.disabled = !set.complete;
    buttons.json.disabled = !set.complete;
    buttons.copy.disabled = !set.complete;
    buttons.insert.hidden = !(edit && edit.insert);
    buttons.insert.disabled = running || !set.complete;
    editActions.hidden = !(edit && edit.editable);
    editButtons.add.disabled = running || !set.complete;
    editButtons.remove.disabled = running || !set.complete;
    editButtons.setNull.disabled = running || !set.complete;
    editButtons.review.disabled = running || count === 0;
    editButtons.discard.disabled = running || count === 0;
  }

  function currentSet() {
    var tab = tabs[activeTab];
    return tab ? tab.byId[tab.panel] || null : null;
  }

  // "Revisar e salvar": the pending changes go to the app, which checks them, shows the SQL and saves.
  function review() {
    var set = currentSet();
    if (!set || !set.edit || !set.edit.editable || running) {
      return;
    }

    grid.commit();
    var collected = window.doormanGrid.collectChanges(set);
    if (collected.changes.length === 0) {
      return;
    }

    set.pending.errors = Object.create(null);
    set.sent = collected.places;
    grid.refresh();
    bridge.sendEdits(activeTab, set.id, set.edit.token, collected.changes);
  }

  function drawLog(tab) {
    logHost.textContent = '';
    var fragment = document.createDocumentFragment();
    tab.log.forEach(function (line) {
      var item = document.createElement('div');
      item.className = 'log-line' + (line.kind === 'error' ? ' log-error' : '');
      var time = document.createElement('span');
      time.className = 'log-time';
      time.textContent = line.time;
      var text = document.createElement('span');
      text.className = 'log-text';
      text.textContent = line.text;
      item.appendChild(time);
      item.appendChild(text);
      fragment.appendChild(item);
    });
    logHost.appendChild(fragment);
    logHost.scrollTop = logHost.scrollHeight;
  }

  function resultAction(action) {
    var tab = tabs[activeTab];
    if (tab && tab.byId[tab.panel]) {
      var set = tab.byId[tab.panel];
      if (action === 'copy' && grid.selection()) {
        var range = grid.selection();
        bridge.send('copy-rows', { tab: tab.id, result: tab.panel, from: range[0], to: Math.min(range[1], set.rows.length - 1) });
        return;
      }

      if (action === 'insert') {
        var rows = grid.selection() || [0, set.rows.length - 1];
        var last = Math.min(rows[1], set.rows.length - 1);
        if (set.rows.length > 0 && rows[0] <= last) {
          bridge.send('copy-insert', { tab: tab.id, result: tab.panel, from: rows[0], to: last });
        }

        return;
      }

      bridge.send('result-action', { tab: tab.id, result: tab.panel, action: action });
    }
  }

  Object.keys(buttons).forEach(function (action) {
    buttons[action].addEventListener('click', function () { resultAction(action); });
  });

  editButtons.add.addEventListener('click', function () { grid.addRow(); });
  editButtons.remove.addEventListener('click', function () { grid.deleteRows(); });
  editButtons.setNull.addEventListener('click', function () { grid.setNull(); });
  editButtons.review.addEventListener('click', review);
  editButtons.discard.addEventListener('click', function () { grid.discard(); });

  // Drag the bar between the editor and the results.
  splitter.addEventListener('pointerdown', function (event) {
    var main = document.getElementById('main');
    var bounds = main.getBoundingClientRect();
    splitter.setPointerCapture(event.pointerId);
    function move(e) {
      var share = Math.max(0.15, Math.min(0.85, (e.clientY - bounds.top) / bounds.height));
      main.style.gridTemplateRows = share * 100 + '% 6px 1fr';
    }

    function up() {
      splitter.removeEventListener('pointermove', move);
      splitter.removeEventListener('pointerup', up);
    }

    splitter.addEventListener('pointermove', move);
    splitter.addEventListener('pointerup', up);
  });

  // ---- Messages from the app ---------------------------------------------------------------------------------------

  bridge.on('strings', function (payload) {
    Object.keys(payload.strings).forEach(function (key) { strings[key] = payload.strings[key]; });
    drawResults();
  });

  bridge.on('theme', function (payload) {
    theme = payload.theme;
    document.documentElement.dataset.theme = theme;
    if (monaco) {
      monaco.editor.setTheme(theme === 'dark' ? 'vs-dark' : 'vs');
    }
  });

  bridge.on('connection', function (payload) {
    var connection = payload.connection;
    connectionKind = connection ? connection.kind : null;
    questions.cancel();
    document.documentElement.dataset.environment = connection ? connection.environment : 'none';
    if (monaco) {
      var language = languageFor(connectionKind);
      Object.keys(tabs).forEach(function (id) {
        if (tabs[id].model) {
          monaco.editor.setModelLanguage(tabs[id].model, language);
        }

        // Found in another database.
        setProblems(tabs[id], [], tabs[id].textId);
      });
    }
  });

  bridge.on('text', function (payload) {
    var parts = pendingText[payload.tab];
    if (payload.part === 0) {
      parts = { mode: payload.mode, chunks: [] };
      pendingText[payload.tab] = parts;
    }

    if (!parts || parts.chunks.length !== payload.part || parts.mode !== payload.mode) {
      delete pendingText[payload.tab];
      return;
    }

    parts.chunks.push(payload.text);
    if (parts.chunks.length < payload.parts) {
      return;
    }

    delete pendingText[payload.tab];
    var text = parts.chunks.join('');
    var tab = tabState(payload.tab);
    if (payload.mode === 'replace' && tab.model) {
      // One edit, so Ctrl+Z brings the previous text back; the change goes back to the app like any other.
      tab.model.pushEditOperations([], [{ range: tab.model.getFullModelRange(), text: text }], function () { return null; });
      flushText(tab);
    } else {
      ensureModel(tab, text);
      if (payload.tab === activeTab) {
        activate(activeTab);
      }
    }
  });

  bridge.on('tab-activate', function (payload) {
    activate(payload.tab);
  });

  bridge.on('tab-close', function (payload) {
    close(payload.tab);
  });

  bridge.on('invoke', function (payload) {
    switch (payload.action) {
      case 'run':
        run('all');
        break;
      case 'run-current':
        run('current');
        break;
      case 'explain':
        explain();
        break;
      default:
        command(payload.action);
        break;
    }
  });

  bridge.on('state', function (payload) {
    running = payload.running;
    document.documentElement.dataset.running = running ? 'true' : 'false';
    var set = currentSet();
    if (set && !gridHost.hidden) {
      // Keeps the pending changes and the scroll position: only the bar and the header follow.
      runningHost.hidden = !running;
      runningHost.textContent = strings.running;
      drawBar(set);
      grid.refresh();
    } else {
      showPanel(tabs[activeTab] || null);
    }
  });

  bridge.on('marker', function (payload) {
    var tab = tabs[payload.tab];
    if (!monaco || !tab || !tab.model) {
      return;
    }

    var line = Math.min(payload.line, tab.model.getLineCount());
    var column = Math.min(payload.column, tab.model.getLineMaxColumn(line));
    monaco.editor.setModelMarkers(tab.model, 'doorman', [{
      severity: monaco.MarkerSeverity.Error,
      message: payload.text,
      startLineNumber: line,
      startColumn: column,
      endLineNumber: line,
      endColumn: Math.max(column + 1, tab.model.getLineMaxColumn(line))
    }]);
    if (payload.tab === activeTab) {
      editor.revealLineInCenterIfOutsideViewport(line);
      editor.setPosition({ lineNumber: line, column: column });
    }
  });

  bridge.on('marker-clear', function (payload) {
    var tab = tabs[payload.tab];
    if (monaco && tab && tab.model) {
      monaco.editor.setModelMarkers(tab.model, 'doorman', []);
    }
  });

  bridge.on('completions', function (payload, id) {
    questions.answer(id, payload);
  });

  bridge.on('problems', function (payload, id) {
    var tab = tabs[payload.tab];

    // Found in a text that is no longer this one: the check of the new text is on its way.
    if (tab && tab.model && !tab.timer && id === tab.textId && (id !== undefined || tab.isExact)) {
      setProblems(tab, payload.items, id);
    }
  });

  bridge.on('results-clear', function (payload) {
    var tab = tabState(payload.tab);
    tab.sets = [];
    tab.byId = Object.create(null);
    tab.panel = 'messages';
    if (payload.tab === activeTab) {
      drawResults();
    }
  });

  bridge.on('result-begin', function (payload) {
    var tab = tabState(payload.tab);
    var set = {
      id: payload.result,
      title: payload.title,
      columns: payload.columns.slice(),
      rows: [],
      expected: payload.rows,
      truncated: payload.truncated,
      more: payload.more,
      complete: false
    };
    var existing = tab.byId[set.id];
    if (existing) {
      tab.sets[tab.sets.indexOf(existing)] = set;
    } else if (set.id !== 'plan') {
      tab.sets.push(set);
    }

    tab.byId[set.id] = set;
  });

  bridge.on('result-columns', function (payload) {
    var tab = tabs[payload.tab];
    var set = tab && tab.byId[payload.result];
    if (set && !set.complete) {
      Array.prototype.push.apply(set.columns, payload.columns);
    }
  });

  bridge.on('result-rows', function (payload) {
    var tab = tabs[payload.tab];
    var set = tab && tab.byId[payload.result];
    if (set && !set.complete) {
      for (var i = 0; i < payload.rows.length; i++) {
        set.rows.push(payload.rows[i]);
      }
    }
  });

  bridge.on('result-end', function (payload) {
    var tab = tabs[payload.tab];
    var set = tab && tab.byId[payload.result];
    if (!set) {
      return;
    }

    set.complete = true;
    if (payload.tab === activeTab) {
      if (tab.panel === set.id) {
        drawBar(set);
        grid.show(set);
      } else {
        drawResults();
      }
    }
  });

  bridge.on('result-edit', function (payload) {
    var tab = tabs[payload.tab];
    var set = tab && tab.byId[payload.result];
    if (!set || payload.columns.length !== set.columns.length && payload.columns.length !== 0) {
      return;
    }

    set.edit = {
      token: payload.token,
      editable: payload.editable && payload.columns.length === set.columns.length,
      reason: payload.reason,
      insert: payload.insert,
      columns: payload.columns,
      keys: payload.keys
    };
    if (payload.tab === activeTab && tab.panel === set.id) {
      drawBar(set);
      grid.refresh();
    }
  });

  bridge.on('edit-invalid', function (payload) {
    var tab = tabs[payload.tab];
    var set = tab && tab.byId[payload.result];
    if (!set || !set.sent || payload.change >= set.sent.length || !set.pending) {
      return;
    }

    var row = set.sent[payload.change];
    set.pending.errors[row + ':' + payload.column] = payload.text;
    if (payload.tab === activeTab && tab.panel === set.id) {
      grid.refresh();
    }
  });

  bridge.on('edit-saved', function (payload) {
    var tab = tabs[payload.tab];
    var set = tab && tab.byId[payload.result];
    if (!set) {
      return;
    }

    set.pending = null;
    set.sent = null;
    if (payload.tab === activeTab && tab.panel === set.id) {
      drawBar(set);
      grid.refresh();
    }
  });

  bridge.on('log', function (payload) {
    var tab = tabState(payload.tab);
    addLog(tab, payload.kind, payload.time, payload.text);
    if (payload.tab === activeTab && tab.panel === 'messages') {
      drawResults();
    }
  });

  bridge.on('show', function (payload) {
    var tab = tabState(payload.tab);
    tab.panel = payload.panel;
    if (payload.tab === activeTab) {
      drawResults();
    }
  });

  // ---- Start -------------------------------------------------------------------------------------------------------

  // Workers come from the same local origin (no blob: or data: scripts).
  self.MonacoEnvironment = {
    getWorker: function () {
      return new Worker('vendor/monaco/vs/assets/editor.worker-Dpo8bqBT.js');
    }
  };

  window.require.config({ paths: { vs: 'vendor/monaco/vs' } });
  window.require(
    ['vs/editor-CG9c2pE-', 'vs/sql-32GpJSV2', 'vs/pgsql-me_jFXeX', 'vs/toggleHighContrast-CmI6H2gJ'],
    function (api, sql, pgsql) { startEditor(api, sql, pgsql); },
    function () {
      // The editor could not load: the app keeps its commands off (no "ready") and the page says nothing of its own.
      document.documentElement.dataset.failed = 'true';
    });
})();
