// Consoles: xterm.js terminals bridged to exec sessions through the hub. They belong to the browser
// tab, not to a page: a console docks into its container's console page (terminal.js), floats in a
// window over any page, or runs on out of sight, listed in the top bar. Everything lives in a layer
// next to <body>, which htmx never swaps. The server keeps a session for two minutes without a
// connection, so consoles also come back after a page reload.
(() => {
  'use strict';

  const STORE = 'sockless-port.consoles';
  const EDGE = 16;
  const STEP = 24;
  const STATES = {
    starting: ['Starting', 'info'],
    active: ['Active', 'success'],
    reconnecting: ['Reconnecting', 'warning'],
    ended: ['Ended', null],
  };

  const connection = SocklessPort.connection;
  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const consoles = [];
  let front = 0;

  const layer = document.createElement('div');
  layer.className = 'console-layer';
  layer.setAttribute('hx-boost', 'true');
  const parking = document.createElement('div');
  parking.hidden = true;
  layer.append(parking);
  document.documentElement.append(layer);

  // ---------------------------------------------------------------- sessions

  // Output is pushed per session id. It can arrive before the call that opens or returns to a
  // session has answered, so while such a call is under way, unknown sessions are buffered.
  const sessions = new Map();
  const early = new Map();
  let calls = 0;

  function buffered(id) {
    if (calls === 0) return null;
    if (!early.has(id)) early.set(id, { output: '', exited: false, code: null });
    return early.get(id);
  }

  connection.on('terminalOutput', (id, data) => {
    const item = sessions.get(id);
    if (item) {
      item.term.write(data);
      return;
    }
    const wait = buffered(id);
    if (wait) wait.output += data;
  });
  connection.on('terminalExit', (id, code) => {
    const item = sessions.get(id);
    if (item) {
      finish(item, exitText(code));
      return;
    }
    const wait = buffered(id);
    if (wait) Object.assign(wait, { exited: true, code });
  });
  connection.on('terminalMoved', (id) => {
    const item = sessions.get(id);
    if (item) finish(item, 'This console is now shown in another tab.');
  });

  const exitText = (code) => (code == null ? 'The session ended.' : `The command exited with code ${code}.`);
  const connectedText = (item) => `Connected to ${item.command}. It goes on when you leave this page; type exit or use Disconnect to end it.`;

  // Runs a call that opens or returns to a session, then hands over what arrived meanwhile.
  async function call(item, invoke) {
    calls++;
    try {
      await SocklessPort.ready;
      const output = await invoke();
      if (item.removed) {
        // Closed while it was starting.
        if (item.id) connection.invoke('CloseTerminal', item.id).catch(() => {});
        return;
      }
      if (output === null) {
        finish(item, 'The session ended while you were away.');
        return;
      }
      sessions.set(item.id, item);
      if (output) {
        // Programs ask the terminal questions (busybox's prompt asks for the cursor's place). The
        // answers to replayed ones went out long ago; sent again, they'd be typed into the shell.
        item.replaying = true;
        item.term.write(output, () => { item.replaying = false; });
      }
      const wait = early.get(item.id);
      if (wait?.output) item.term.write(wait.output);
      item.state = 'active';
      item.message = connectedText(item);
      if (wait?.exited) finish(item, exitText(wait.code));
      else fit(item);
    } finally {
      calls--;
      if (calls === 0) early.clear();
      changed(item);
    }
  }

  async function open(item) {
    try {
      await call(item, async () => {
        item.id = await connection.invoke('OpenTerminal', item.endpoint, item.container, item.command, item.user, item.term.cols, item.term.rows);
        return '';
      });
    } catch (err) {
      finish(item, `Couldn't start the command: ${SocklessPort.message(err)}`);
    }
  }

  async function reattach(item) {
    sessions.delete(item.id);
    try {
      await call(item, async () => {
        const attached = await connection.invoke('AttachTerminal', item.id);
        if (!attached) return null;
        item.term.reset();
        // The output was written for this size; the real one follows with fit().
        if (attached.columns > 1 && attached.rows > 1) item.term.resize(attached.columns, attached.rows);
        return attached.output;
      });
    } catch (err) {
      // Dropped again: the next reconnect tries once more.
      if (connection.state === signalR.HubConnectionState.Connected) finish(item, `Couldn't return to the console: ${SocklessPort.message(err)}`);
    }
  }

  connection.onreconnecting(() => {
    for (const item of [...sessions.values()]) {
      sessions.delete(item.id);
      item.state = 'reconnecting';
      item.message = 'The connection to Sockless Port dropped. Reconnecting…';
      changed(item);
    }
  });
  document.addEventListener('sockless:reconnected', () => {
    for (const item of consoles.filter((c) => c.state === 'reconnecting')) reattach(item);
  });
  connection.onclose(() => {
    for (const item of consoles.filter((c) => c.state === 'active' || c.state === 'reconnecting')) {
      sessions.delete(item.id);
      item.state = 'reconnecting';
      item.message = 'The connection to Sockless Port is lost. Reload the page to try again.';
      changed(item);
    }
  });

  // ---------------------------------------------------------------- one console

  function theme() {
    const css = (name) => getComputedStyle(document.documentElement).getPropertyValue(name).trim();
    return {
      background: css('--sp-iron'),
      foreground: css('--sl-text'),
      cursor: css('--sl-accent'),
      cursorAccent: css('--sp-iron'),
      selectionBackground: `rgb(${css('--sl-accent-rgb')} / 0.35)`,
    };
  }

  // details: endpoint, endpointName, container, name, command, user and url (its container's console page).
  function create(details) {
    const host = document.createElement('div');
    host.className = 'console-host';
    parking.append(host);
    const term = new Terminal({
      cursorBlink: !reducedMotion,
      fontFamily: '"Roboto Mono", ui-monospace, monospace',
      fontSize: 13,
      scrollback: 5000,
      theme: theme(),
    });
    const fitAddon = new FitAddon.FitAddon();
    term.loadAddon(fitAddon);
    const item = { id: null, ...details, state: 'starting', message: 'Connecting…', place: 'parked', host, term, fitAddon, view: null, win: null };
    term.onData((data) => {
      if (item.state === 'active' && !item.replaying) connection.invoke('TerminalInput', item.id, data).catch(() => {});
    });
    term.onResize(({ cols, rows }) => {
      if (item.state === 'active') connection.invoke('TerminalResize', item.id, cols, rows).catch(() => {});
    });
    item.observer = new ResizeObserver(() => fit(item));
    item.observer.observe(host);
    consoles.push(item);
    return item;
  }

  // Only while it's on screen: a hidden terminal has no size, and keeps the one it had.
  function fit(item) {
    if (!item.term.element || item.host.clientWidth === 0 || item.host.clientHeight === 0) return;
    item.fitAddon.fit();
  }

  function putInto(item, element) {
    element.append(item.host);
    if (!item.term.element) item.term.open(item.host);
    fit(item);
    item.term.refresh(0, item.term.rows - 1);
  }

  function finish(item, message) {
    if (item.id) sessions.delete(item.id);
    item.state = 'ended';
    item.message = message;
    changed(item);
  }

  // Ends the session and leaves its output where it's shown.
  function end(item, message) {
    const { id, state } = item;
    finish(item, message);
    if (id && state === 'active') connection.invoke('CloseTerminal', id).catch(() => {});
  }

  // Ends the session and takes the console away.
  function remove(item) {
    if (item.removed) return;
    item.removed = true;
    const view = item.view;
    item.view = null;
    view?.released();
    if (item.state !== 'ended') end(item, 'Disconnected.');
    consoles.splice(consoles.indexOf(item), 1);
    item.observer.disconnect();
    item.term.dispose();
    item.host.remove();
    item.win?.remove();
    changed(item);
  }

  function changed(item) {
    if (item.win) renderWindow(item);
    item.view?.changed();
    renderTrays();
    save();
  }

  // ---------------------------------------------------------------- where it shows

  function leavePlace(item) {
    if (item.win) item.win.hidden = true;
    const view = item.view;
    item.view = null;
    view?.released();
  }

  // Out of sight, still running.
  function park(item) {
    leavePlace(item);
    item.place = 'parked';
    parking.append(item.host);
    changed(item);
  }

  // Into a page. view: { changed(), released() }.
  function dock(item, element, view) {
    leavePlace(item);
    item.place = 'page';
    item.view = view;
    putInto(item, element);
    changed(item);
  }

  function float(item) {
    if (item.place !== 'window') {
      item.place = 'window';
      leavePlace(item);
    }
    if (!item.win) buildWindow(item);
    item.win.hidden = false;
    placeWindow(item, item.rect ?? defaultRect());
    putInto(item, item.win.querySelector('[data-console-screen]'));
    raise(item);
    changed(item);
  }

  // From the top bar: wherever it is, bring it to the user.
  function show(item) {
    if (item.place === 'page') item.host.scrollIntoView({ block: 'nearest' });
    else float(item);
    item.term.focus();
  }

  // ---------------------------------------------------------------- windows

  function raise(item) {
    item.win.style.zIndex = String(++front);
  }

  function defaultRect() {
    const width = Math.min(680, innerWidth - 2 * EDGE);
    const height = Math.min(420, innerHeight - 2 * EDGE);
    const offset = (consoles.filter((c) => c.place === 'window').length - 1) * 32;
    return { left: innerWidth - width - EDGE - offset, top: innerHeight - height - EDGE - offset, width, height };
  }

  // Always within the browser window, so its title bar stays in reach.
  function placeWindow(item, rect) {
    const width = Math.min(rect.width, innerWidth);
    const height = Math.min(rect.height, innerHeight);
    const left = Math.max(0, Math.min(rect.left, innerWidth - width));
    const top = Math.max(0, Math.min(rect.top, innerHeight - height));
    item.rect = { left, top, width, height };
    for (const [side, value] of Object.entries(item.rect)) item.win.style[side] = `${value}px`;
  }

  function buildWindow(item) {
    const win = document.getElementById('console-window-template').content.firstElementChild.cloneNode(true);
    const $ = (selector) => win.querySelector(selector);
    const bar = $('[data-console-bar]');
    item.win = win;
    win.setAttribute('aria-label', `Console: ${item.name} on ${item.endpointName}`);
    $('[data-console-name]').textContent = item.name;
    $('[data-console-detail]').textContent = `${item.endpointName} · ${item.command}${item.user ? ` as ${item.user}` : ''}`;

    const page = $('[data-console-page]');
    page.href = item.url;
    // Following the link docks it there; opening it in a new tab leaves this one alone.
    page.addEventListener('click', (event) => {
      if (event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey) park(item);
    });
    $('[data-console-hide]').addEventListener('click', () => {
      park(item);
      document.querySelector('[data-console-tray] > summary')?.focus();
    });
    $('[data-console-end]').addEventListener('click', () => remove(item));

    win.addEventListener('pointerdown', () => raise(item), true);
    win.addEventListener('focusin', () => raise(item));

    bar.addEventListener('pointerdown', (event) => {
      if (event.button !== 0 || event.target.closest('a, button')) return;
      const from = { x: event.clientX, y: event.clientY, ...item.rect };
      bar.setPointerCapture(event.pointerId);
      const move = (e) => placeWindow(item, { ...item.rect, left: from.left + e.clientX - from.x, top: from.top + e.clientY - from.y });
      const stop = () => {
        bar.removeEventListener('pointermove', move);
        save();
      };
      bar.addEventListener('pointermove', move);
      bar.addEventListener('lostpointercapture', stop, { once: true });
    });
    // Without a pointer: arrows move the window, Shift and arrows resize it.
    bar.addEventListener('keydown', (event) => {
      const step = { ArrowLeft: [-STEP, 0], ArrowRight: [STEP, 0], ArrowUp: [0, -STEP], ArrowDown: [0, STEP] }[event.key];
      if (!step || event.target !== bar) return;
      event.preventDefault();
      const { left, top, width, height } = item.rect;
      placeWindow(item, event.shiftKey
        ? { left, top, width: Math.max(320, width + step[0]), height: Math.max(192, height + step[1]) }
        : { left: left + step[0], top: top + step[1], width, height });
      save();
    });

    // The corner handle (CSS resize) sets the size itself.
    new ResizeObserver(() => {
      if (win.hidden || !item.rect || (win.offsetWidth === Math.round(item.rect.width) && win.offsetHeight === Math.round(item.rect.height))) return;
      Object.assign(item.rect, { width: win.offsetWidth, height: win.offsetHeight });
      save();
    }).observe(win);

    layer.append(win);
    htmx.process(win);
  }

  function renderWindow(item) {
    const ended = item.state === 'ended';
    const status = item.win.querySelector('[data-console-status]');
    status.textContent = item.message;
    // While it works there's nothing to say, and the room is better spent on the terminal.
    status.hidden = item.state === 'active';
    item.win.querySelector('[data-console-end]').textContent = ended ? 'Close' : 'End';
  }

  // All of them, next to each other in the page's content area, for comparing.
  function sideBySide() {
    for (const item of [...consoles]) float(item);
    const main = document.getElementById('main-content')?.getBoundingClientRect()
      ?? { left: 0, top: 0, width: innerWidth, height: innerHeight };
    const columns = Math.ceil(Math.sqrt(consoles.length));
    const rows = Math.ceil(consoles.length / columns);
    const gap = 8;
    const width = (main.width - gap * (columns + 1)) / columns;
    const height = (main.height - gap * (rows + 1)) / rows;
    consoles.forEach((item, i) => placeWindow(item, {
      left: main.left + gap + (i % columns) * (width + gap),
      top: main.top + gap + Math.floor(i / columns) * (height + gap),
      width,
      height,
    }));
    save();
    consoles[0]?.term.focus();
  }

  addEventListener('resize', () => {
    for (const item of consoles) if (item.place === 'window') placeWindow(item, item.rect);
  });

  // ---------------------------------------------------------------- the top bar's list

  function renderTray(tray) {
    // One that ended where the user can see it needs no entry.
    const listed = consoles.filter((c) => c.state !== 'ended' || c.place !== 'page');
    const running = listed.filter((c) => c.state !== 'ended').length;
    tray.hidden = listed.length === 0;
    if (tray.hidden) tray.open = false;
    tray.querySelector('[data-console-count]').textContent = String(running);
    tray.querySelector('[data-console-count-text]').textContent = `, ${running} active`;
    tray.querySelector('[data-console-tile]').hidden = listed.length < 2;

    const template = document.getElementById('console-item-template').content.firstElementChild;
    tray.querySelector('[data-console-list]').replaceChildren(...listed.map((item) => {
      const row = template.cloneNode(true);
      const $ = (selector) => row.querySelector(selector);
      const [word, tone] = STATES[item.state];
      $('[data-console-name]').textContent = item.name;
      $('[data-console-detail]').textContent = `${item.endpointName} · ${item.command}${item.user ? ` as ${item.user}` : ''}`;
      const badge = $('[data-console-state]');
      badge.textContent = word;
      badge.className = tone ? `badge ${tone}` : 'badge-stat';
      $('[data-console-show]').addEventListener('click', () => {
        tray.open = false;
        show(item);
      });
      const endButton = $('[data-console-end]');
      const label = item.state === 'ended' ? 'Close' : 'End';
      endButton.textContent = label;
      endButton.setAttribute('aria-label', `${label} the console in ${item.name}`);
      endButton.addEventListener('click', (event) => {
        // The row goes with the click; to the menu it would look like a click outside.
        event.stopPropagation();
        remove(item);
        if (!tray.hidden) tray.querySelector('summary').focus();
      });
      return row;
    }));
  }

  function renderTrays() {
    for (const tray of document.querySelectorAll('[data-console-tray]')) renderTray(tray);
  }

  // ---------------------------------------------------------------- page reloads

  function save() {
    const kept = consoles.filter((c) => c.id && (c.state === 'active' || c.state === 'reconnecting'))
      .map(({ id, endpoint, endpointName, container, name, command, user, url, place, rect }) =>
        ({ id, endpoint, endpointName, container, name, command, user, url, rect, window: place === 'window' }));
    try {
      if (kept.length > 0) sessionStorage.setItem(STORE, JSON.stringify(kept));
      else sessionStorage.removeItem(STORE);
    } catch {
      // No storage: consoles then last until the page is reloaded.
    }
  }

  function restore() {
    let kept = [];
    try {
      kept = JSON.parse(sessionStorage.getItem(STORE)) ?? [];
    } catch {
      // Nothing usable.
    }
    const items = kept.map(({ window: floating, ...details }) => {
      const item = create(details);
      item.state = 'reconnecting';
      item.message = 'Returning to the console…';
      item.floating = floating;
      return item;
    });
    for (const item of items) {
      if (item.floating) float(item);
      reattach(item);
    }
  }

  // Signing out ends them. The form isn't boosted, so the page and its connection go too.
  document.addEventListener('submit', (event) => {
    if (!event.target.matches?.('[data-end-consoles]')) return;
    for (const item of [...consoles]) remove(item);
  });

  SocklessPort.consoles = {
    create, open, dock, float, park, end, remove,
    // The console a container's page shows: the latest one that isn't in a window.
    forPage: (endpoint, container) => consoles.findLast((c) => c.endpoint === endpoint && c.container === container && c.place === 'parked'),
    inWindow: (endpoint, container) => consoles.some((c) => c.endpoint === endpoint && c.container === container && c.place === 'window'),
  };

  restore();
  SocklessPort.component('[data-console-tray]', (tray) => {
    tray.querySelector('[data-console-tile]').addEventListener('click', () => {
      tray.open = false;
      sideBySide();
    });
    renderTray(tray);
  });
})();
