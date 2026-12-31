// A container's console page: starts consoles (consoles.js) and shows the container's running one.
// Leaving the page leaves the console running.
(() => {
  'use strict';

  const consoles = SocklessPort.consoles;

  SocklessPort.component('[data-terminal]', (root) => {
    const $ = (selector) => root.querySelector(selector);
    const form = $('[data-terminal-form]');
    const screen = $('[data-terminal-screen]');
    const status = $('[data-terminal-status]');
    const command = $('[data-terminal-command]');
    const user = $('[data-terminal-user]');
    const connectButton = $('[data-terminal-connect]');
    const runningButtons = $('[data-terminal-running]');
    const idleText = status.textContent;
    const endpoint = Number(root.dataset.endpoint);
    const container = root.dataset.container;

    let item = null;

    const view = {
      changed() {
        const running = item.state !== 'ended';
        connectButton.hidden = running;
        runningButtons.hidden = !running;
        command.disabled = user.disabled = running;
        status.textContent = item.message;
      },
      // It went to a window, or away.
      released() {
        item = null;
        screen.hidden = true;
        connectButton.hidden = false;
        runningButtons.hidden = true;
        command.disabled = user.disabled = false;
        status.textContent = consoles.inWindow(endpoint, container)
          ? 'This container has a console in a window. Connect starts another one here.'
          : idleText;
      },
    };

    function show(next) {
      item = next;
      command.value = item.command;
      user.value = item.user;
      screen.hidden = false;
      consoles.dock(item, screen, view);
      item.term.focus();
    }

    form.addEventListener('submit', (event) => {
      event.preventDefault();
      // The one that ended here makes room.
      if (item) {
        consoles.remove(item);
      }
      show(consoles.create({
        endpoint,
        endpointName: root.dataset.endpointName,
        container,
        name: root.dataset.name,
        command: command.value,
        user: user.value,
        url: location.pathname,
      }));
      consoles.open(item);
    });
    $('[data-terminal-disconnect]').addEventListener('click', () => consoles.end(item, 'Disconnected.'));
    $('[data-terminal-float]').addEventListener('click', () => {
      const floating = item;
      consoles.float(floating);
      floating.term.focus();
    });

    const running = consoles.forPage(endpoint, container);
    if (running) show(running);
    else if (consoles.inWindow(endpoint, container)) view.released();

    return () => {
      if (!item) return;
      const leaving = item;
      item = null;
      leaving.view = null;
      if (leaving.state === 'ended') consoles.remove(leaving);
      else consoles.park(leaving);
    };
  });
})();
