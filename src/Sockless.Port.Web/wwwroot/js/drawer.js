// On a phone, the sidebar is a menu that slides in over the page. Without scripts, the navigation is part of the page.
(() => {
  const open = () => document.body.classList.contains('drawer-open');
  const button = () => document.querySelector('[data-drawer-open]');

  function show(on) {
    document.body.classList.toggle('drawer-open', on);
    button()?.setAttribute('aria-expanded', on);
    for (const part of document.querySelectorAll('[data-drawer-behind], .skip-link')) part.inert = on;
  }
  function close() {
    if (!open()) return;
    show(false);
    button()?.focus({ preventScroll: true });
  }

  SocklessPort.component('[data-drawer]', (sidebar) => {
    button().addEventListener('click', () => {
      show(true);
      (sidebar.querySelector('nav [aria-current]') ?? sidebar.querySelector('nav a')).focus();
    });
    for (const part of document.querySelectorAll('[data-drawer-close]')) part.addEventListener('click', close);
    sidebar.addEventListener('click', (event) => { if (event.target.closest('a')) close(); });
    // The class is on <body>, which stays when a boosted link brings another page.
    return () => document.body.classList.remove('drawer-open');
  });

  document.addEventListener('keydown', (event) => { if (event.key === 'Escape') close(); });
  // Turning the phone or widening the window can bring the sidebar back.
  matchMedia('(max-width: 768px), (max-height: 500px) and (pointer: coarse)').addEventListener('change', () => { if (open()) show(false); });
})();
