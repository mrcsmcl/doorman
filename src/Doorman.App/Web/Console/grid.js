// Virtual grid for the Console results: only the rows on screen exist in the DOM, so 100k rows scroll smoothly.
// Rows are arrays of display strings (or null) as the app sent them. A row is selected with a click, a range with
// Shift+click or Shift+arrows, all with Ctrl+A; Ctrl+C asks the app to copy the selection (the app holds the real values).
// When the app says a result can be edited (set.edit), cells of editable columns are edited in place (double-click, F2,
// Enter or typing; Enter/Tab confirm, Esc cancels, Ctrl+0 sets NULL), rows are added and deleted, and every change stays
// pending in set.pending, marked on screen, until the page sends it for review or discards it.
(function () {
  'use strict';

  var ROW_HEIGHT = 24;
  var OVERSCAN = 8;
  var MIN_WIDTH = 64;
  var MAX_WIDTH = 420;
  var CHAR_WIDTH = 7.4;
  var NUMBER_WIDTH = 56;
  var SAMPLE_ROWS = 200;
  var MAX_VALUE = 8000;
  var LOCK_KEYS = {
    expression: 'lockExpression',
    duplicate: 'lockDuplicate',
    masked: 'lockMasked',
    lob: 'lockLob',
    binary: 'lockBinary',
    rowversion: 'lockRowversion',
    computed: 'lockComputed',
    identity: 'lockIdentity',
    unsupported: 'lockUnsupported'
  };
  var NUMERIC_KINDS = ['integer', 'decimal', 'float'];

  // The pending changes of a set: updated cells by row, deleted rows, added rows (cells by column) and marks of errors.
  function emptyPending() {
    return { updates: Object.create(null), deletes: Object.create(null), inserts: [], errors: Object.create(null) };
  }

  function createGrid(host, options) {
    var strings = options.strings;
    var onCopy = options.onCopy;
    var onReveal = options.onReveal;
    var onChange = options.onChange;
    var isBusy = options.isBusy;
    var set = null;
    var columns = [];
    var widths = [];
    var rows = [];
    var anchor = -1;
    var focus = -1;
    var focusColumn = 0;
    var editing = null;
    var rendered = { first: -1, last: -1 };

    var scroller = document.createElement('div');
    scroller.className = 'grid';
    scroller.tabIndex = 0;
    scroller.setAttribute('role', 'grid');
    scroller.setAttribute('aria-readonly', 'true');

    var header = document.createElement('div');
    header.className = 'grid-header';
    header.setAttribute('role', 'row');

    var body = document.createElement('div');
    body.className = 'grid-body';

    scroller.appendChild(header);
    scroller.appendChild(body);
    host.appendChild(scroller);

    function edit() {
      return set && set.edit ? set.edit : null;
    }

    function pending() {
      if (set && !set.pending) {
        set.pending = emptyPending();
      }

      return set ? set.pending : emptyPending();
    }

    function rowCount() {
      return rows.length + (set && set.pending ? set.pending.inserts.length : 0);
    }

    function kindOf(index) {
      var info = edit();
      return info && info.columns.length === columns.length ? info.columns[index] : null;
    }

    function isEditableColumn(index) {
      var info = edit();
      var kind = kindOf(index);
      return !!(info && info.editable && kind && !LOCK_KEYS[kind]);
    }

    function isKey(index) {
      var info = edit();
      return !!(info && info.keys.indexOf(index) >= 0);
    }

    function measure() {
      widths = columns.map(function (column, index) {
        var longest = column.name.length + (column.masked ? 10 : 0);
        var sample = Math.min(rows.length, SAMPLE_ROWS);
        for (var r = 0; r < sample; r++) {
          var value = rows[r][index];
          var length = value === null || value === undefined ? strings.nullValue.length : value.length;
          if (length > longest) {
            longest = length;
          }
        }

        return Math.max(MIN_WIDTH, Math.min(MAX_WIDTH, Math.round(longest * CHAR_WIDTH) + 20));
      });
    }

    function totalWidth() {
      return widths.reduce(function (sum, width) { return sum + width; }, NUMBER_WIDTH);
    }

    function columnLeft(index) {
      var left = NUMBER_WIDTH;
      for (var c = 0; c < index; c++) {
        left += widths[c];
      }

      return left;
    }

    function drawHeader() {
      header.textContent = '';
      header.style.width = totalWidth() + 'px';
      var corner = document.createElement('div');
      corner.className = 'grid-cell grid-number';
      corner.style.width = NUMBER_WIDTH + 'px';
      header.appendChild(corner);
      columns.forEach(function (column, index) {
        var cell = document.createElement('div');
        var kind = kindOf(index);
        cell.className = 'grid-cell grid-head' + (column.numeric ? ' grid-numeric' : '');
        cell.style.width = widths[index] + 'px';
        cell.setAttribute('role', 'columnheader');
        var title = column.type;
        if (isKey(index)) {
          title += ' · ' + strings.key;
        }

        if (edit() && edit().editable && kind && LOCK_KEYS[kind]) {
          title += ' · ' + strings[LOCK_KEYS[kind]];
          cell.classList.add('grid-locked');
        }

        cell.title = title;
        var name = document.createElement('span');
        name.className = 'grid-head-name';
        name.textContent = column.name;
        if (isKey(index)) {
          cell.classList.add('grid-key');
        }

        cell.appendChild(name);
        if (column.masked) {
          var reveal = document.createElement('button');
          reveal.type = 'button';
          reveal.className = 'grid-reveal';
          reveal.textContent = strings.reveal;
          reveal.title = strings.masked;
          // Revealing reads the rows again: not while changes are pending.
          reveal.disabled = isBusy() || pendingCount(set) > 0;
          reveal.addEventListener('mousedown', function (event) { event.stopPropagation(); });
          reveal.addEventListener('click', function (event) {
            event.stopPropagation();
            if (!isBusy() && pendingCount(set) === 0) {
              onReveal(index);
            }
          });
          cell.appendChild(reveal);
        }

        header.appendChild(cell);
      });
    }

    // What a cell shows: the pending value when there is one, otherwise what the app sent.
    function cellValue(r, c) {
      var p = set && set.pending;
      if (r >= rows.length) {
        var added = p ? p.inserts[r - rows.length] : null;
        return added && Object.prototype.hasOwnProperty.call(added, c) ? { value: added[c], changed: true } : { value: undefined };
      }

      var updated = p ? p.updates[r] : null;
      if (updated && Object.prototype.hasOwnProperty.call(updated, c)) {
        return { value: updated[c], changed: true };
      }

      return { value: rows[r][c], changed: false };
    }

    function renderCell(cell, r, c, column) {
      var shown = cellValue(r, c);
      var value = shown.value;
      if (value === undefined) {
        cell.textContent = '';
        cell.classList.add('grid-default');
      } else if (value === null) {
        cell.textContent = strings.nullValue;
        cell.classList.add('grid-null');
      } else {
        cell.textContent = value;
        cell.title = value.length > 40 ? value : '';
      }

      if (shown.changed) {
        cell.classList.add('grid-changed');
      }

      var errors = set && set.pending ? set.pending.errors : null;
      var error = errors && (errors[r + ':' + c] || null);
      if (error) {
        cell.classList.add('grid-invalid');
        cell.title = error;
      }

      if (column && column.numeric) {
        cell.classList.add('grid-numeric');
      }

      if (r === focus && c === focusColumn && edit() && edit().editable) {
        cell.classList.add('grid-focus');
      }
    }

    function isSelected(index) {
      if (anchor < 0) {
        return false;
      }

      return index >= Math.min(anchor, focus) && index <= Math.max(anchor, focus);
    }

    function drawRows(force) {
      var count = rowCount();
      var top = scroller.scrollTop;
      var height = scroller.clientHeight || 300;
      var first = Math.max(0, Math.floor(top / ROW_HEIGHT) - OVERSCAN);
      var last = Math.min(count - 1, Math.ceil((top + height) / ROW_HEIGHT) + OVERSCAN);
      if (!force && first === rendered.first && last === rendered.last) {
        return;
      }

      if (editing) {
        commitEdit();
      }

      rendered.first = first;
      rendered.last = last;
      body.style.height = count * ROW_HEIGHT + 'px';
      body.style.width = totalWidth() + 'px';
      body.textContent = '';
      var p = set && set.pending;
      var fragment = document.createDocumentFragment();
      for (var r = first; r <= last; r++) {
        var line = document.createElement('div');
        var inserted = r >= rows.length;
        line.className = 'grid-row' + (isSelected(r) ? ' grid-selected' : '')
          + (inserted ? ' grid-inserted' : '')
          + (!inserted && p && p.deletes[r] ? ' grid-deleted' : '')
          + (p && p.errors[r + ':-1'] ? ' grid-row-invalid' : '');
        line.setAttribute('role', 'row');
        line.style.top = r * ROW_HEIGHT + 'px';
        line.dataset.row = String(r);
        var number = document.createElement('div');
        number.className = 'grid-cell grid-number';
        number.style.width = NUMBER_WIDTH + 'px';
        number.textContent = inserted ? '+' : String(r + 1);
        if (p && p.errors[r + ':-1']) {
          number.title = p.errors[r + ':-1'];
        }

        line.appendChild(number);
        for (var c = 0; c < columns.length; c++) {
          var cell = document.createElement('div');
          cell.className = 'grid-cell';
          cell.style.width = widths[c] + 'px';
          cell.setAttribute('role', 'gridcell');
          cell.dataset.column = String(c);
          renderCell(cell, r, c, columns[c]);
          line.appendChild(cell);
        }

        fragment.appendChild(line);
      }

      body.appendChild(fragment);
    }

    function revealColumn(index) {
      var left = columnLeft(index);
      var right = left + widths[index];
      if (left - NUMBER_WIDTH < scroller.scrollLeft) {
        scroller.scrollLeft = left - NUMBER_WIDTH;
      } else if (right > scroller.scrollLeft + scroller.clientWidth) {
        scroller.scrollLeft = right - scroller.clientWidth;
      }
    }

    function select(index, extend) {
      var count = rowCount();
      if (count === 0) {
        return;
      }

      index = Math.max(0, Math.min(count - 1, index));
      if (!extend || anchor < 0) {
        anchor = index;
      }

      focus = index;
      var top = index * ROW_HEIGHT;
      var headerHeight = header.offsetHeight;
      if (top < scroller.scrollTop) {
        scroller.scrollTop = top;
      } else if (top + ROW_HEIGHT > scroller.scrollTop + scroller.clientHeight - headerHeight) {
        scroller.scrollTop = top + ROW_HEIGHT - scroller.clientHeight + headerHeight;
      }

      drawRows(true);
    }

    function moveColumn(step) {
      if (columns.length === 0) {
        return;
      }

      focusColumn = Math.max(0, Math.min(columns.length - 1, focusColumn + step));
      revealColumn(focusColumn);
      drawRows(true);
    }

    // ---- Editing ---------------------------------------------------------------------------------------------------

    function canEditCell(r, c) {
      var p = set && set.pending;
      return !isBusy() && isEditableColumn(c) && r >= 0 && r < rowCount() && !(r < rows.length && p && p.deletes[r]);
    }

    function changed() {
      drawHeader();
      if (onChange) {
        onChange();
      }
    }

    function clearError(r, c) {
      var p = pending();
      delete p.errors[r + ':' + c];
      delete p.errors[r + ':-1'];
    }

    // Stores a value typed for a cell (null is SQL NULL); a value equal to the original drops the pending change.
    function setValue(r, c, value) {
      var p = pending();
      clearError(r, c);
      if (r >= rows.length) {
        p.inserts[r - rows.length][c] = value;
      } else if (value === rows[r][c]) {
        if (p.updates[r]) {
          delete p.updates[r][c];
          if (Object.keys(p.updates[r]).length === 0) {
            delete p.updates[r];
          }
        }
      } else {
        p.updates[r] = p.updates[r] || Object.create(null);
        p.updates[r][c] = value;
      }

      drawRows(true);
      changed();
    }

    function startEdit(initial) {
      if (focus < 0 || !canEditCell(focus, focusColumn)) {
        return false;
      }

      revealColumn(focusColumn);
      drawRows(true);
      var line = body.querySelector('.grid-row[data-row="' + focus + '"]');
      var cell = line && line.querySelector('.grid-cell[data-column="' + focusColumn + '"]');
      if (!cell) {
        return false;
      }

      var current = cellValue(focus, focusColumn).value;
      var input = document.createElement('input');
      input.type = 'text';
      input.className = 'grid-editor';
      input.maxLength = MAX_VALUE;
      input.spellcheck = false;
      input.value = initial !== undefined ? initial : (current === null || current === undefined ? '' : current);
      if (NUMERIC_KINDS.indexOf(kindOf(focusColumn)) >= 0) {
        input.classList.add('grid-numeric');
      }

      cell.textContent = '';
      cell.appendChild(input);
      editing = { row: focus, column: focusColumn, input: input, original: current };
      input.addEventListener('keydown', function (event) {
        if (event.key === 'Enter') {
          event.preventDefault();
          commitEdit();
          select(focus + 1, false);
          scroller.focus();
        } else if (event.key === 'Tab') {
          event.preventDefault();
          commitEdit();
          moveColumn(event.shiftKey ? -1 : 1);
          scroller.focus();
        } else if (event.key === 'Escape') {
          event.preventDefault();
          cancelEdit();
          scroller.focus();
        } else if ((event.ctrlKey || event.metaKey) && event.key === '0') {
          event.preventDefault();
          var target = editing;
          cancelEdit();
          setValue(target.row, target.column, null);
          scroller.focus();
        }

        event.stopPropagation();
      });
      input.addEventListener('blur', function () {
        if (editing && editing.input === input) {
          commitEdit();
        }
      });
      input.focus();
      if (initial === undefined) {
        input.select();
      }

      return true;
    }

    // Empty text is NULL for every kind but text (where it is an empty string).
    function commitEdit() {
      if (!editing) {
        return;
      }

      var target = editing;
      editing = null;
      var text = target.input.value;
      var kind = kindOf(target.column);
      var value = kind !== 'text' && text.trim() === '' ? null : text;
      // Opening a cell and leaving it untouched changes nothing (a NULL stays NULL, a new row's column keeps its default).
      var unchanged = value === target.original || (text === '' && (target.original === null || target.original === undefined));
      if (!unchanged) {
        setValue(target.row, target.column, value);
      } else {
        drawRows(true);
      }
    }

    function cancelEdit() {
      editing = null;
      drawRows(true);
    }

    scroller.addEventListener('scroll', function () { drawRows(false); });

    body.addEventListener('mousedown', function (event) {
      if (event.target.classList && event.target.classList.contains('grid-editor')) {
        return;
      }

      var line = event.target.closest('.grid-row');
      var cell = event.target.closest('.grid-cell');
      if (line) {
        if (cell && cell.dataset.column !== undefined) {
          focusColumn = Number(cell.dataset.column);
        }

        select(Number(line.dataset.row), event.shiftKey);
        scroller.focus();
        event.preventDefault();
      }
    });

    body.addEventListener('dblclick', function (event) {
      var cell = event.target.closest('.grid-cell');
      if (cell && cell.dataset.column !== undefined) {
        startEdit();
      }
    });

    scroller.addEventListener('keydown', function (event) {
      if (editing) {
        return;
      }

      var page = Math.max(1, Math.floor(scroller.clientHeight / ROW_HEIGHT) - 1);
      var handled = true;
      var info = edit();
      if ((event.ctrlKey || event.metaKey) && (event.key === 'c' || event.key === 'C')) {
        if (anchor >= 0) {
          onCopy(Math.min(anchor, focus), Math.max(anchor, focus));
        }
      } else if ((event.ctrlKey || event.metaKey) && (event.key === 'a' || event.key === 'A')) {
        if (rowCount() > 0) {
          anchor = 0;
          focus = rowCount() - 1;
          drawRows(true);
        }
      } else if ((event.ctrlKey || event.metaKey) && event.key === '0') {
        api.setNull();
      } else if (event.key === 'ArrowDown') {
        select(focus + 1, event.shiftKey);
      } else if (event.key === 'ArrowUp') {
        select(focus - 1, event.shiftKey);
      } else if (event.key === 'ArrowRight' && info && info.editable) {
        moveColumn(1);
      } else if (event.key === 'ArrowLeft' && info && info.editable) {
        moveColumn(-1);
      } else if (event.key === 'Tab' && info && info.editable) {
        moveColumn(event.shiftKey ? -1 : 1);
      } else if (event.key === 'PageDown') {
        select(focus + page, event.shiftKey);
      } else if (event.key === 'PageUp') {
        select(focus - page, event.shiftKey);
      } else if (event.key === 'Home' && event.ctrlKey) {
        select(0, event.shiftKey);
      } else if (event.key === 'End' && event.ctrlKey) {
        select(rowCount() - 1, event.shiftKey);
      } else if ((event.key === 'F2' || event.key === 'Enter') && info && info.editable) {
        handled = startEdit();
      } else if (event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey && info && info.editable) {
        handled = startEdit(event.key);
      } else {
        handled = false;
      }

      if (handled) {
        event.preventDefault();
      }
    });

    if (window.ResizeObserver) {
      new ResizeObserver(function () { drawRows(true); }).observe(scroller);
    }

    var api = {
      // Shows a result set (columns and every row received so far) from the top.
      show: function (next) {
        editing = null;
        set = next;
        columns = set.columns;
        rows = set.rows;
        anchor = -1;
        focus = -1;
        focusColumn = 0;
        scroller.setAttribute('aria-readonly', edit() && edit().editable ? 'false' : 'true');
        measure();
        drawHeader();
        scroller.scrollTop = 0;
        scroller.scrollLeft = 0;
        drawRows(true);
      },
      // More rows arrived for the set on screen, or its edit state changed: the header and the visible rows are drawn again.
      refresh: function () {
        if (set) {
          scroller.setAttribute('aria-readonly', edit() && edit().editable ? 'false' : 'true');
          drawHeader();
        }

        drawRows(true);
      },
      // The selected rows, as [from, to], or null.
      selection: function () {
        return anchor < 0 ? null : [Math.min(anchor, focus), Math.max(anchor, focus)];
      },
      // Confirms a value being typed (before a review), so it is not lost.
      commit: function () {
        commitEdit();
      },
      // A new row at the end, editing its first editable column.
      addRow: function () {
        var info = edit();
        if (!info || !info.editable || isBusy()) {
          return;
        }

        commitEdit();
        pending().inserts.push(Object.create(null));
        var first = 0;
        while (first < columns.length && !isEditableColumn(first)) {
          first++;
        }

        focusColumn = first < columns.length ? first : 0;
        select(rowCount() - 1, false);
        scroller.focus();
        startEdit();
        changed();
      },
      // Marks the selected rows as deleted (added rows are just dropped). Deleting rows already marked restores them.
      deleteRows: function () {
        var info = edit();
        var range = api.selection();
        if (!info || !info.editable || !range || isBusy()) {
          return;
        }

        commitEdit();
        var p = pending();
        var allDeleted = true;
        for (var r = range[0]; r <= Math.min(range[1], rows.length - 1); r++) {
          allDeleted = allDeleted && !!p.deletes[r];
        }

        for (var d = range[0]; d <= Math.min(range[1], rows.length - 1); d++) {
          if (allDeleted) {
            delete p.deletes[d];
          } else {
            p.deletes[d] = true;
            delete p.updates[d];
          }

          clearError(d, -1);
        }

        var firstAdded = Math.max(range[0], rows.length) - rows.length;
        var lastAdded = range[1] - rows.length;
        if (lastAdded >= firstAdded && lastAdded >= 0) {
          p.inserts.splice(firstAdded, lastAdded - firstAdded + 1);
          p.errors = Object.create(null);
        }

        anchor = Math.min(range[0], rowCount() - 1);
        focus = anchor;
        drawRows(true);
        changed();
      },
      // Sets the focused cell to NULL.
      setNull: function () {
        if (editing) {
          var target = editing;
          cancelEdit();
          setValue(target.row, target.column, null);
        } else if (focus >= 0 && canEditCell(focus, focusColumn)) {
          setValue(focus, focusColumn, null);
        }

        scroller.focus();
      },
      // Drops every pending change.
      discard: function () {
        editing = null;
        if (set) {
          set.pending = emptyPending();
        }

        focus = Math.min(focus, rows.length - 1);
        anchor = Math.min(anchor, rows.length - 1);
        drawRows(true);
        changed();
      },
      // Marks an error the app found: on a cell, or on the whole row (column -1).
      markError: function (row, column, text) {
        pending().errors[row + ':' + column] = text;
        drawRows(true);
      },
      element: scroller
    };

    return api;
  }

  // The pending changes of a set as the app expects them, with where each one is on screen (to place the app's errors).
  function collectChanges(set) {
    var p = set.pending;
    var changes = [];
    var places = [];
    if (!p) {
      return { changes: changes, places: places };
    }

    Object.keys(p.deletes).forEach(function (key) {
      changes.push({ op: 'delete', row: Number(key), cells: [] });
      places.push(Number(key));
    });

    Object.keys(p.updates).forEach(function (key) {
      var row = Number(key);
      if (p.deletes[row]) {
        return;
      }

      var cells = Object.keys(p.updates[row]).map(function (column) { return [Number(column), p.updates[row][column]]; });
      if (cells.length > 0) {
        changes.push({ op: 'update', row: row, cells: cells });
        places.push(row);
      }
    });

    p.inserts.forEach(function (added, index) {
      var cells = Object.keys(added).map(function (column) { return [Number(column), added[column]]; });
      changes.push({ op: 'insert', row: index, cells: cells });
      places.push(set.rows.length + index);
    });

    return { changes: changes, places: places };
  }

  function pendingCount(set) {
    var p = set && set.pending;
    if (!p) {
      return 0;
    }

    var updated = Object.keys(p.updates).filter(function (row) { return !p.deletes[row]; }).length;
    return Object.keys(p.deletes).length + updated + p.inserts.length;
  }

  window.doormanGrid = Object.freeze({
    create: createGrid,
    rowHeight: ROW_HEIGHT,
    collectChanges: collectChanges,
    pendingCount: pendingCount
  });
})();
