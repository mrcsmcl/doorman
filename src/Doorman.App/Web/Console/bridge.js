// Typed bridge to the Doorman app (WebView2 postMessage, JSON strings both ways).
// Envelope: {"v": 1, "type": string, "id"?: string, "payload": object}, at most 64K characters either way. Mirrors
// ConsoleBridge.cs: messages from the app are checked here the same way the app checks ours, and anything else is dropped.
// The page never gets secrets. Large content crosses in parts: editor text ("text") and result rows ("result-rows").
(function () {
  'use strict';

  var VERSION = 1;
  var MAX_LENGTH = 64 * 1024;
  var MAX_TEXT = 4000;
  var MAX_LABEL = 256;
  var MAX_CELL = 1000;
  var MAX_PARTS = 1024;
  var HOST_TEXT_CHUNK = 8000;
  var PAGE_TEXT_CHUNK = 16000;
  var MAX_COLUMNS = 10000;
  var ID_PATTERN = /^[A-Za-z0-9_-]{1,64}$/;
  var KINDS = ['Oracle', 'SqlServer', 'PostgreSql', 'MySql'];
  var ENVIRONMENTS = ['Development', 'Staging', 'Production'];
  var STRING_KEYS = ['messages', 'plan', 'more', 'exportCsv', 'exportJson', 'copy', 'rows', 'rowsTruncated',
    'nullValue', 'masked', 'noResults', 'noPlan', 'running', 'addRow', 'deleteRow', 'setNull', 'review', 'discard',
    'copyInsert', 'reveal', 'readOnly', 'pending', 'key', 'lockExpression', 'lockDuplicate', 'lockMasked', 'lockLob',
    'lockBinary', 'lockRowversion', 'lockComputed', 'lockIdentity', 'lockUnsupported'];
  var EDIT_KINDS = ['text', 'integer', 'decimal', 'float', 'boolean', 'date', 'datetime', 'datetimeutc', 'datetimeoffset',
    'time', 'other'];
  var LOCK_CODES = ['expression', 'duplicate', 'masked', 'lob', 'binary', 'rowversion', 'computed', 'identity',
    'unsupported'];
  var MAX_EDIT_COLUMNS = 2000;
  var MAX_VALUE = 8000;
  var MAX_CHANGES_PER_PART = 1000;

  var COMPLETION_KINDS = ['column', 'key', 'table', 'view', 'synonym', 'cte', 'alias', 'schema', 'procedure', 'function',
    'package', 'join', 'keyword', 'snippet'];
  var MAX_COMPLETIONS = 200;
  var MAX_PROBLEMS = 50;
  var MAX_OFFSET = PAGE_TEXT_CHUNK * MAX_PARTS;

  var INVOKE_ACTIONS = ['run', 'run-current', 'explain', 'save', 'save-as', 'format', 'save-query'];

  var webview = window.chrome && window.chrome.webview;
  var handlers = Object.create(null);

  function isObject(value) {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
  }

  function hasOnly(value, keys) {
    return Object.keys(value).every(function (key) { return keys.indexOf(key) >= 0; });
  }

  function hasAll(value, keys) {
    return keys.every(function (key) { return Object.prototype.hasOwnProperty.call(value, key); });
  }

  function exactly(value, keys) {
    return hasOnly(value, keys) && hasAll(value, keys);
  }

  function isText(value, max) {
    return typeof value === 'string' && value.length <= max;
  }

  function isId(value) {
    return typeof value === 'string' && ID_PATTERN.test(value);
  }

  function isInt(value, min, max) {
    return typeof value === 'number' && Math.floor(value) === value && value >= min && value <= max;
  }

  function isColumn(column) {
    return isObject(column)
      && exactly(column, ['name', 'type', 'numeric', 'masked'])
      && isText(column.name, MAX_LABEL)
      && isText(column.type, MAX_LABEL)
      && typeof column.numeric === 'boolean'
      && typeof column.masked === 'boolean';
  }

  function isRow(row) {
    if (!Array.isArray(row) || row.length > MAX_COLUMNS) {
      return false;
    }

    for (var i = 0; i < row.length; i++) {
      if (row[i] !== null && !isText(row[i], MAX_CELL)) {
        return false;
      }
    }

    return true;
  }

  function isCompletion(item) {
    return isObject(item)
      && exactly(item, ['label', 'insert', 'kind', 'detail', 'snippet'])
      && isText(item.label, MAX_LABEL)
      && isText(item.insert, MAX_TEXT)
      && COMPLETION_KINDS.indexOf(item.kind) >= 0
      && isText(item.detail, MAX_LABEL)
      && typeof item.snippet === 'boolean';
  }

  function isProblem(item) {
    return isObject(item)
      && exactly(item, ['start', 'end', 'kind', 'text'])
      && isInt(item.start, 0, MAX_OFFSET)
      && isInt(item.end, item.start, MAX_OFFSET)
      && (item.kind === 'syntax' || item.kind === 'table')
      && isText(item.text, MAX_LABEL);
  }

  // Payload checks per type the app may send.
  var validators = {
    connection: function (p) {
      if (!exactly(p, ['connection'])) {
        return false;
      }

      var c = p.connection;
      return c === null || (isObject(c)
        && exactly(c, ['name', 'kind', 'environment'])
        && isText(c.name, MAX_LABEL)
        && KINDS.indexOf(c.kind) >= 0
        && ENVIRONMENTS.indexOf(c.environment) >= 0);
    },
    theme: function (p) {
      return exactly(p, ['theme']) && (p.theme === 'light' || p.theme === 'dark');
    },
    echo: function (p) {
      return exactly(p, ['text']) && isText(p.text, MAX_TEXT);
    },
    error: function (p) {
      return exactly(p, ['code']) && isText(p.code, 64);
    },
    strings: function (p) {
      return exactly(p, ['strings']) && isObject(p.strings) && Object.keys(p.strings).every(function (key) {
        return STRING_KEYS.indexOf(key) >= 0 && isText(p.strings[key], MAX_LABEL);
      });
    },
    text: function (p) {
      return exactly(p, ['tab', 'part', 'parts', 'text', 'mode'])
        && isId(p.tab)
        && isInt(p.parts, 1, MAX_PARTS)
        && isInt(p.part, 0, p.parts - 1)
        && isText(p.text, HOST_TEXT_CHUNK)
        && (p.mode === 'load' || p.mode === 'replace');
    },
    'tab-activate': function (p) {
      return exactly(p, ['tab']) && isId(p.tab);
    },
    'tab-close': function (p) {
      return exactly(p, ['tab']) && isId(p.tab);
    },
    invoke: function (p) {
      return exactly(p, ['action']) && INVOKE_ACTIONS.indexOf(p.action) >= 0;
    },
    state: function (p) {
      return exactly(p, ['running']) && typeof p.running === 'boolean';
    },
    marker: function (p) {
      return exactly(p, ['tab', 'line', 'column', 'text'])
        && isId(p.tab)
        && isInt(p.line, 1, 1e9)
        && isInt(p.column, 1, 1e9)
        && isText(p.text, MAX_TEXT);
    },
    'marker-clear': function (p) {
      return exactly(p, ['tab']) && isId(p.tab);
    },
    'results-clear': function (p) {
      return exactly(p, ['tab']) && isId(p.tab);
    },
    'result-begin': function (p) {
      return exactly(p, ['tab', 'result', 'title', 'columns', 'rows', 'truncated', 'more'])
        && isId(p.tab)
        && isId(p.result)
        && isText(p.title, MAX_LABEL)
        && Array.isArray(p.columns)
        && p.columns.length <= MAX_COLUMNS
        && p.columns.every(isColumn)
        && isInt(p.rows, 0, 1e9)
        && typeof p.truncated === 'boolean'
        && typeof p.more === 'boolean';
    },
    'result-columns': function (p) {
      return exactly(p, ['tab', 'result', 'columns'])
        && isId(p.tab)
        && isId(p.result)
        && Array.isArray(p.columns)
        && p.columns.length <= MAX_COLUMNS
        && p.columns.every(isColumn);
    },
    'result-rows': function (p) {
      return exactly(p, ['tab', 'result', 'rows'])
        && isId(p.tab)
        && isId(p.result)
        && Array.isArray(p.rows)
        && p.rows.every(isRow);
    },
    'result-end': function (p) {
      return exactly(p, ['tab', 'result']) && isId(p.tab) && isId(p.result);
    },
    log: function (p) {
      return exactly(p, ['tab', 'kind', 'time', 'text'])
        && isId(p.tab)
        && (p.kind === 'info' || p.kind === 'error')
        && isText(p.time, 32)
        && isText(p.text, MAX_TEXT);
    },
    show: function (p) {
      return exactly(p, ['tab', 'panel']) && isId(p.tab) && isId(p.panel);
    },
    'result-edit': function (p) {
      return exactly(p, ['tab', 'result', 'token', 'editable', 'reason', 'insert', 'columns', 'keys'])
        && isId(p.tab)
        && isId(p.result)
        && isId(p.token)
        && typeof p.editable === 'boolean'
        && isText(p.reason, MAX_TEXT)
        && typeof p.insert === 'boolean'
        && Array.isArray(p.columns)
        && p.columns.length <= MAX_EDIT_COLUMNS
        && p.columns.every(function (code) { return EDIT_KINDS.indexOf(code) >= 0 || LOCK_CODES.indexOf(code) >= 0; })
        && Array.isArray(p.keys)
        && p.keys.every(function (key) { return isInt(key, 0, p.columns.length - 1); });
    },
    'edit-invalid': function (p) {
      return exactly(p, ['tab', 'result', 'change', 'column', 'text'])
        && isId(p.tab)
        && isId(p.result)
        && isInt(p.change, 0, 1e9)
        && isInt(p.column, -1, 1e9)
        && isText(p.text, MAX_TEXT);
    },
    'edit-saved': function (p) {
      return exactly(p, ['tab', 'result']) && isId(p.tab) && isId(p.result);
    },
    completions: function (p) {
      return exactly(p, ['start', 'end', 'incomplete', 'items'])
        && isInt(p.start, 0, MAX_OFFSET)
        && isInt(p.end, p.start, MAX_OFFSET)
        && typeof p.incomplete === 'boolean'
        && Array.isArray(p.items)
        && p.items.length <= MAX_COMPLETIONS
        && p.items.every(isCompletion);
    },
    problems: function (p) {
      return exactly(p, ['tab', 'items'])
        && isId(p.tab)
        && Array.isArray(p.items)
        && p.items.length <= MAX_PROBLEMS
        && p.items.every(isProblem);
    }
  };

  function parse(text) {
    if (typeof text !== 'string' || text.length === 0 || text.length > MAX_LENGTH) {
      return null;
    }

    var message;
    try {
      message = JSON.parse(text);
    } catch (e) {
      return null;
    }

    if (!isObject(message) || !hasOnly(message, ['v', 'type', 'id', 'payload'])) {
      return null;
    }

    if (message.v !== VERSION || typeof message.type !== 'string' || !isObject(message.payload)) {
      return null;
    }

    if ('id' in message && !isId(message.id)) {
      return null;
    }

    var validate = Object.prototype.hasOwnProperty.call(validators, message.type) ? validators[message.type] : null;
    return validate && validate(message.payload) ? message : null;
  }

  function post(message) {
    var text = JSON.stringify(message);
    if (!webview || text.length > MAX_LENGTH) {
      return false;
    }

    webview.postMessage(text);
    return true;
  }

  function send(type, payload, id) {
    var message = { v: VERSION, type: type, payload: payload || {} };
    if (id !== undefined) {
      if (!isId(id)) {
        return false;
      }

      message.id = id;
    }

    return post(message);
  }

  // Parts of at most `size` characters, never between the two halves of a surrogate pair. '' is one empty part.
  function splitText(text, size) {
    var parts = [];
    var start = 0;
    do {
      var end = Math.min(start + size, text.length);
      if (end < text.length && end > start + 1) {
        var code = text.charCodeAt(end - 1);
        if (code >= 0xD800 && code <= 0xDBFF) {
          end--;
        }
      }

      parts.push(text.substring(start, end));
      start = end;
    } while (start < text.length);
    return parts;
  }

  // The whole text of a tab, in order, as "text" parts. The id, when there is one, comes back with the problems found in it.
  function sendText(tab, text, id) {
    var parts = splitText(text, PAGE_TEXT_CHUNK);
    if (!isId(tab) || parts.length > MAX_PARTS) {
      return false;
    }

    for (var i = 0; i < parts.length; i++) {
      if (!send('text', { tab: tab, part: i, parts: parts.length, text: parts[i] }, id)) {
        return false;
      }
    }

    return true;
  }

  // The grid's pending changes ({op, row, cells: [[column, value | null]]}) as "edit-save" parts, each under the size limit.
  // False (nothing sent) when a change is malformed or too large for one message.
  function sendEdits(tab, result, token, changes) {
    if (!isId(tab) || !isId(result) || !isId(token) || !Array.isArray(changes) || changes.length === 0) {
      return false;
    }

    var budget = MAX_LENGTH - 512;
    var parts = [];
    var current = [];
    var used = 0;
    for (var i = 0; i < changes.length; i++) {
      var change = changes[i];
      var valid = isObject(change)
        && exactly(change, ['op', 'row', 'cells'])
        && (change.op === 'update' || change.op === 'insert' || change.op === 'delete')
        && isInt(change.row, 0, 1e9)
        && Array.isArray(change.cells)
        && change.cells.every(function (cell) {
          return Array.isArray(cell) && cell.length === 2 && isInt(cell[0], 0, 1e9)
            && (cell[1] === null || isText(cell[1], MAX_VALUE));
        });
      var size = valid ? JSON.stringify(change).length + 1 : Infinity;
      if (size > budget) {
        return false;
      }

      if (current.length > 0 && (used + size > budget || current.length >= MAX_CHANGES_PER_PART)) {
        parts.push(current);
        current = [];
        used = 0;
      }

      current.push(change);
      used += size;
    }

    parts.push(current);
    if (parts.length > MAX_PARTS) {
      return false;
    }

    for (var p = 0; p < parts.length; p++) {
      if (!send('edit-save', { tab: tab, result: result, token: token, part: p, parts: parts.length, changes: parts[p] })) {
        return false;
      }
    }

    return true;
  }

  function on(type, handler) {
    handlers[type] = handler;
  }

  function dispatch(data) {
    var message = parse(data);
    if (message && handlers[message.type]) {
      handlers[message.type](message.payload, message.id);
    }

    return message !== null;
  }

  if (webview) {
    webview.addEventListener('message', function (event) {
      dispatch(event.data);
    });
  }

  window.doormanBridge = Object.freeze({
    send: send,
    sendText: sendText,
    sendEdits: sendEdits,
    splitText: splitText,
    on: on,
    parse: parse,
    stringKeys: STRING_KEYS.slice(),
    completionKinds: COMPLETION_KINDS.slice()
  });
})();
