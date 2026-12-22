// Writing help in the editor (phase 4.4): turns the app's suggestions and problems into what Monaco shows. The app decides
// what to suggest and what to underline; nothing here reads SQL. No access to the page or to the bridge, so it can be tested
// alone. Suggestions written by an assistant (phase 4.7) are inline ones, another provider: they do not go through here.
(function () {
  'use strict';

  // An answer that does not come must not leave the list saying it is loading.
  var ANSWER_TIMEOUT = 5000;

  // Name in monaco.languages.CompletionItemKind of each kind the app sends.
  var ICONS = {
    column: 'Field',
    key: 'Constant',
    table: 'Struct',
    view: 'Interface',
    synonym: 'Reference',
    cte: 'Struct',
    alias: 'Variable',
    schema: 'Module',
    procedure: 'Method',
    'function': 'Function',
    'package': 'Module',
    join: 'Operator',
    keyword: 'Keyword',
    snippet: 'Snippet'
  };

  // The questions to the app. Only the last one matters: a new one, a cancellation or the timeout ends the one before, and
  // every promise is resolved (null when there is no answer).
  function createRequests() {
    var next = 0;
    var current = null;

    function finish(answer) {
      var ended = current;
      current = null;
      if (ended) {
        clearTimeout(ended.timer);
        ended.resolve(answer);
      }
    }

    return {
      // `send` gets the id of the question and says whether it left.
      ask: function (send, token) {
        finish(null);
        var id = 'c' + (++next);
        var promise = new Promise(function (resolve) {
          current = { id: id, resolve: resolve, timer: setTimeout(function () { cancel(id); }, ANSWER_TIMEOUT) };
        });
        if (token) {
          token.onCancellationRequested(function () { cancel(id); });
        }

        if (!send(id)) {
          cancel(id);
        }

        return promise;
      },
      answer: function (id, payload) {
        if (current && current.id === id) {
          finish(payload);
        }
      },
      cancel: function () { finish(null); }
    };

    function cancel(id) {
      if (current && current.id === id) {
        finish(null);
      }
    }
  }

  // The app's answer as a Monaco completion list. `offset` and `position` are where the question was asked, `line` is the text
  // of that line: the user may have typed more since, and Monaco counts it from there.
  function toList(monaco, answer, offset, position, line) {
    var none = { suggestions: [] };
    if (!answer || answer.items.length === 0) {
      return none;
    }

    var start = position.column - (offset - answer.start);
    var end = position.column + (answer.end - offset);
    if (start < 1 || start > position.column || end < position.column || end > line.length + 1) {
      return none;
    }

    var range = {
      startLineNumber: position.lineNumber,
      startColumn: start,
      endLineNumber: position.lineNumber,
      endColumn: end
    };

    // Monaco compares what is written with filterText: with an open quote, the quote is part of what is written. In small
    // letters because it prefers a name in the case being typed, which would put NOT above a column before sortText counts.
    var first = start < position.column ? line.charAt(start - 1) : '';
    var quote = first === '"' || first === '[' || first === '`' ? first : '';
    return {
      incomplete: answer.incomplete,
      suggestions: answer.items.map(function (item, index) {
        var suggestion = {
          label: item.detail ? { label: item.label, description: item.detail } : item.label,
          kind: monaco.languages.CompletionItemKind[ICONS[item.kind]],
          insertText: item.insert,
          filterText: (quote + item.label).toLowerCase(),
          sortText: ('0000' + index).slice(-5),
          range: range
        };
        if (item.snippet) {
          suggestion.insertTextRules = monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet;
        }

        return suggestion;
      })
    };
  }

  // What to underline: not what the cursor is in, which is still being written.
  function visibleProblems(items, cursor) {
    return items.filter(function (item) {
      return cursor === null || cursor <= item.start || cursor > item.end;
    });
  }

  window.doormanAssist = Object.freeze({
    createRequests: createRequests,
    toList: toList,
    visibleProblems: visibleProblems,
    kinds: Object.keys(ICONS)
  });
})();
