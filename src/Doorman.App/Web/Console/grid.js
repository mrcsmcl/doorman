// Read-only virtual grid for the Console results: only the rows on screen exist in the DOM, so 100k rows scroll smoothly.
// Rows are arrays of display strings (or null) as the app sent them. A row is selected with a click, a range with
// Shift+click or Shift+arrows, all with Ctrl+A; Ctrl+C asks the app to copy the selection (the app holds the real values).
// Cells are drawn by renderCell, so a later phase can make them editable without changing the scrolling.
(function () {
  'use strict';

  var ROW_HEIGHT = 24;
  var OVERSCAN = 8;
  var MIN_WIDTH = 64;
  var MAX_WIDTH = 420;
  var CHAR_WIDTH = 7.4;
  var NUMBER_WIDTH = 56;
  var SAMPLE_ROWS = 200;

  function createGrid(host, options) {
    var strings = options.strings;
    var onCopy = options.onCopy;
    var columns = [];
    var widths = [];
    var rows = [];
    var anchor = -1;
    var focus = -1;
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

    function measure() {
      widths = columns.map(function (column, index) {
        var longest = column.name.length;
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

    function drawHeader() {
      header.textContent = '';
      header.style.width = totalWidth() + 'px';
      var corner = document.createElement('div');
      corner.className = 'grid-cell grid-number';
      corner.style.width = NUMBER_WIDTH + 'px';
      header.appendChild(corner);
      columns.forEach(function (column, index) {
        var cell = document.createElement('div');
        cell.className = 'grid-cell' + (column.numeric ? ' grid-numeric' : '');
        cell.style.width = widths[index] + 'px';
        cell.setAttribute('role', 'columnheader');
        cell.title = column.type + (column.masked ? ' · ' + strings.masked : '');
        cell.textContent = column.name;
        if (column.masked) {
          var badge = document.createElement('span');
          badge.className = 'grid-masked';
          badge.textContent = strings.masked;
          cell.appendChild(badge);
        }

        header.appendChild(cell);
      });
    }

    function renderCell(cell, value, column) {
      if (value === null || value === undefined) {
        cell.textContent = strings.nullValue;
        cell.classList.add('grid-null');
      } else {
        cell.textContent = value;
        cell.title = value.length > 40 ? value : '';
      }

      if (column && column.numeric) {
        cell.classList.add('grid-numeric');
      }
    }

    function isSelected(index) {
      if (anchor < 0) {
        return false;
      }

      return index >= Math.min(anchor, focus) && index <= Math.max(anchor, focus);
    }

    function drawRows(force) {
      var top = scroller.scrollTop;
      var height = scroller.clientHeight || 300;
      var first = Math.max(0, Math.floor(top / ROW_HEIGHT) - OVERSCAN);
      var last = Math.min(rows.length - 1, Math.ceil((top + height) / ROW_HEIGHT) + OVERSCAN);
      if (!force && first === rendered.first && last === rendered.last) {
        return;
      }

      rendered.first = first;
      rendered.last = last;
      body.style.height = rows.length * ROW_HEIGHT + 'px';
      body.style.width = totalWidth() + 'px';
      body.textContent = '';
      var fragment = document.createDocumentFragment();
      for (var r = first; r <= last; r++) {
        var line = document.createElement('div');
        line.className = 'grid-row' + (isSelected(r) ? ' grid-selected' : '');
        line.setAttribute('role', 'row');
        line.style.top = r * ROW_HEIGHT + 'px';
        line.dataset.row = String(r);
        var number = document.createElement('div');
        number.className = 'grid-cell grid-number';
        number.style.width = NUMBER_WIDTH + 'px';
        number.textContent = String(r + 1);
        line.appendChild(number);
        var row = rows[r];
        for (var c = 0; c < columns.length; c++) {
          var cell = document.createElement('div');
          cell.className = 'grid-cell';
          cell.style.width = widths[c] + 'px';
          cell.setAttribute('role', 'gridcell');
          renderCell(cell, row[c], columns[c]);
          line.appendChild(cell);
        }

        fragment.appendChild(line);
      }

      body.appendChild(fragment);
    }

    function select(index, extend) {
      if (rows.length === 0) {
        return;
      }

      index = Math.max(0, Math.min(rows.length - 1, index));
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

    scroller.addEventListener('scroll', function () { drawRows(false); });

    body.addEventListener('mousedown', function (event) {
      var line = event.target.closest('.grid-row');
      if (line) {
        select(Number(line.dataset.row), event.shiftKey);
        scroller.focus();
      }
    });

    scroller.addEventListener('keydown', function (event) {
      var page = Math.max(1, Math.floor(scroller.clientHeight / ROW_HEIGHT) - 1);
      var handled = true;
      if ((event.ctrlKey || event.metaKey) && (event.key === 'c' || event.key === 'C')) {
        if (anchor >= 0) {
          onCopy(Math.min(anchor, focus), Math.max(anchor, focus));
        }
      } else if ((event.ctrlKey || event.metaKey) && (event.key === 'a' || event.key === 'A')) {
        if (rows.length > 0) {
          anchor = 0;
          focus = rows.length - 1;
          drawRows(true);
        }
      } else if (event.key === 'ArrowDown') {
        select(focus + 1, event.shiftKey);
      } else if (event.key === 'ArrowUp') {
        select(focus - 1, event.shiftKey);
      } else if (event.key === 'PageDown') {
        select(focus + page, event.shiftKey);
      } else if (event.key === 'PageUp') {
        select(focus - page, event.shiftKey);
      } else if (event.key === 'Home' && event.ctrlKey) {
        select(0, event.shiftKey);
      } else if (event.key === 'End' && event.ctrlKey) {
        select(rows.length - 1, event.shiftKey);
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

    return {
      // Shows a result set (columns and every row received so far) from the top.
      show: function (set) {
        columns = set.columns;
        rows = set.rows;
        anchor = -1;
        focus = -1;
        measure();
        drawHeader();
        scroller.scrollTop = 0;
        scroller.scrollLeft = 0;
        drawRows(true);
      },
      // More rows arrived for the set on screen: only the scroll height and the visible rows change.
      refresh: function () {
        drawRows(true);
      },
      // The selected rows, as [from, to], or null.
      selection: function () {
        return anchor < 0 ? null : [Math.min(anchor, focus), Math.max(anchor, focus)];
      },
      element: scroller
    };
  }

  window.doormanGrid = Object.freeze({ create: createGrid, rowHeight: ROW_HEIGHT });
})();
