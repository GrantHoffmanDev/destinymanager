// Keeps the website's files on the device, so repeat visits start without downloading the app again
// (and the site opens offline, though signing in and loading gear still need the internet).
//
// - _framework/ (the app itself): file names change with every build, so a saved copy is always right.
//   Served from the device; old builds' files are deleted once the page reports which ones it now uses.
// - The page, main.js, app.css: always asked for fresh, so updates show up straight away; the saved copy
//   is only used offline.
// - data/ (item data, builds, quests): fresh when online, saved copy when offline.
// - Anything else (Bungie, the sign-in function) is left alone.

const APP = "dm-app";     // _framework files
const PAGES = "dm-pages"; // the page, its scripts, data files

self.addEventListener("install", () => self.skipWaiting());
self.addEventListener("activate", event => event.waitUntil(self.clients.claim()));

self.addEventListener("fetch", event => {
  const req = event.request;
  if (req.method !== "GET") return;
  const url = new URL(req.url);
  if (url.origin !== location.origin || url.pathname.startsWith("/api/")) return;

  const scope = new URL(self.registration.scope).pathname;
  const path = url.pathname.startsWith(scope) ? url.pathname.slice(scope.length) : url.pathname;
  if (path.startsWith("_framework/")) event.respondWith(fromDeviceFirst(req));
  else event.respondWith(fromNetworkFirst(req));
});

async function fromDeviceFirst(req) {
  const cache = await caches.open(APP);
  const saved = await cache.match(req); // exact address: dotnet.js?v=<build> differs per build
  if (saved) return saved;
  const res = await fetch(req);
  if (res.ok && res.type === "basic") cache.put(req, res.clone()).catch(() => {});
  return res;
}

async function fromNetworkFirst(req) {
  const cache = await caches.open(PAGES);
  try {
    const res = await fetch(req);
    if (res.ok && res.type === "basic") cache.put(req, res.clone()).catch(() => {});
    return res;
  } catch (err) {
    const saved = await cache.match(req, { ignoreSearch: true });
    if (saved) return saved;
    throw err;
  }
}

// The page sends the list of app files it loaded; anything else saved is from an older build.
self.addEventListener("message", event => {
  if (event.data?.type !== "dm-in-use" || !Array.isArray(event.data.files)) return;
  const inUse = new Set(event.data.files.map(f => new URL(f, location.href).href));
  event.waitUntil((async () => {
    const cache = await caches.open(APP);
    for (const req of await cache.keys())
      if (!inUse.has(req.url)) await cache.delete(req);
  })());
});
