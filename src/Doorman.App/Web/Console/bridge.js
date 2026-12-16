// Typed bridge to the Doorman app (WebView2 postMessage, JSON strings both ways).
// Envelope: {"v": 1, "type": string, "id"?: string, "payload": object}. Mirrors ConsoleBridge.cs: messages from the app
// are checked here the same way the app checks ours, and anything else is dropped. The page never gets secrets.
(function () {
  'use strict';

  var VERSION = 1;
  var MAX_LENGTH = 64 * 1024;
  var MAX_TEXT = 4000;
  var ID_PATTERN = /^[A-Za-z0-9_-]{1,64}$/;
  var KINDS = ['Oracle', 'SqlServer', 'PostgreSql', 'MySql'];
  var ENVIRONMENTS = ['Development', 'Staging', 'Production'];

  var webview = window.chrome && window.chrome.webview;
  var handlers = Object.create(null);

  function isObject(value) {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
  }

  function hasOnly(value, keys) {
    return Object.keys(value).every(function (key) { return keys.indexOf(key) >= 0; });
  }

  function isText(value, max) {
    return typeof value === 'string' && value.length <= max;
  }

  // Payload checks per type the app may send.
  var validators = {
    connection: function (payload) {
      if (!hasOnly(payload, ['connection']) || !('connection' in payload)) {
        return false;
      }

      var connection = payload.connection;
      if (connection === null) {
        return true;
      }

      return isObject(connection)
        && hasOnly(connection, ['name', 'kind', 'environment'])
        && isText(connection.name, 200)
        && KINDS.indexOf(connection.kind) >= 0
        && ENVIRONMENTS.indexOf(connection.environment) >= 0;
    },
    theme: function (payload) {
      return hasOnly(payload, ['theme']) && (payload.theme === 'light' || payload.theme === 'dark');
    },
    echo: function (payload) {
      return hasOnly(payload, ['text']) && isText(payload.text, MAX_TEXT);
    },
    error: function (payload) {
      return hasOnly(payload, ['code']) && isText(payload.code, 64);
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

    if ('id' in message && (typeof message.id !== 'string' || !ID_PATTERN.test(message.id))) {
      return null;
    }

    var validate = Object.prototype.hasOwnProperty.call(validators, message.type) ? validators[message.type] : null;
    return validate && validate(message.payload) ? message : null;
  }

  function send(type, payload, id) {
    if (!webview) {
      return false;
    }

    var message = { v: VERSION, type: type, payload: payload || {} };
    if (id !== undefined) {
      if (!ID_PATTERN.test(id)) {
        return false;
      }

      message.id = id;
    }

    webview.postMessage(JSON.stringify(message));
    return true;
  }

  function on(type, handler) {
    handlers[type] = handler;
  }

  if (webview) {
    webview.addEventListener('message', function (event) {
      var message = parse(event.data);
      if (message && handlers[message.type]) {
        handlers[message.type](message.payload, message.id);
      }
    });
  }

  window.doormanBridge = Object.freeze({ send: send, on: on, parse: parse });
})();
