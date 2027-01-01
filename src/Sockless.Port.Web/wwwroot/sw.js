// Makes Sockless Port installable, and shows a page of its own when the server can't be reached. It keeps only the files below. Never let it
// keep pages or answers: they would stay on the device after signing out, and show a state that is no longer true.
const name = 'offline-1'; // another number when the list changes
const files = [
  '/offline.html',
  '/favicon.svg',
  '/css/workshop.css',
  '/css/app.css',
  '/fonts/oswald-latin-wght-normal.woff2',
  '/fonts/raleway-latin-wght-normal.woff2',
];

self.addEventListener('install', event => event.waitUntil(
  caches.open(name).then(cache => cache.addAll(files.map(file => new Request(file, { cache: 'reload' })))).then(() => self.skipWaiting())));

self.addEventListener('activate', event => event.waitUntil((async () => {
  for (const key of await caches.keys()) if (key !== name) await caches.delete(key);
  await self.registration.navigationPreload?.enable(); // the page doesn't have to wait for this script
  await self.clients.claim();
})()));

self.addEventListener('fetch', event => {
  const { request } = event;
  if (request.method !== 'GET') return;
  if (request.mode === 'navigate')
    event.respondWith((async () => {
      try {
        return await event.preloadResponse ?? await fetch(request);
      } catch {
        return await caches.match('/offline.html') ?? Response.error();
      }
    })());
  else if (files.includes(new URL(request.url).pathname))
    event.respondWith(fetch(request).catch(async () => await caches.match(request) ?? Response.error()));
});
