// Test page of phase 4.0: shows the connection the app picked, follows the app theme and checks the bridge with a round
// trip. Phase 4.1 replaces it with the editor.
(function () {
  'use strict';

  var bridge = window.doormanBridge;
  var environment = document.getElementById('environment');
  var name = document.getElementById('name');
  var status = document.getElementById('bridge');
  var probe = 'probe-' + Math.floor(Math.random() * 1e9).toString(36);

  bridge.on('connection', function (payload) {
    var connection = payload.connection;
    environment.dataset.environment = connection ? connection.environment : 'none';
    name.textContent = connection ? connection.name : '\u2014';
  });

  bridge.on('theme', function (payload) {
    document.documentElement.dataset.theme = payload.theme;
  });

  bridge.on('echo', function (payload, id) {
    if (id === probe && payload.text === probe) {
      status.dataset.state = 'ok';
    }
  });

  bridge.on('error', function () {
    status.dataset.state = 'error';
  });

  bridge.send('ready', {});
  bridge.send('echo', { text: probe }, probe);
})();
