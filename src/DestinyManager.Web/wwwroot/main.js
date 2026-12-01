// Starts the .NET app, and gives it a few browser features it can't reach on its own (globalThis.dmInterop).

// --- Bungie sign-in ---------------------------------------------------------------------------------
// Bungie sends people back to this page with ?code=...&state=... after they approve the app.
const params = new URLSearchParams(location.search);
const returnedCode = params.get("code");
const returnedState = params.get("state");

if (returnedCode && window.opener && window.opener !== window) {
  // We're the sign-in pop-up: hand the code to the app window and close. Nothing else loads here.
  try {
    window.opener.postMessage({ type: "dm-signin", code: returnedCode, state: returnedState }, location.origin);
  } finally {
    window.close();
  }
  document.body.textContent = "Signed in. You can close this window.";
  throw new Error("sign-in pop-up done"); // stop here (module top-level)
}

let pendingCode = null;
if (returnedCode) {
  // The pop-up was blocked, so the whole page went to Bungie and came back.
  if (returnedState && returnedState === sessionStorage.getItem("dm:pendingState")) pendingCode = returnedCode;
  sessionStorage.removeItem("dm:pendingState");
  history.replaceState(null, "", location.pathname); // don't leave the code in the address bar
}

// --- Staying signed in ----------------------------------------------------------------------------------
// The app renews its sign-in quietly for 90 days (through the site's /api/token function). Once that has run
// out (or on a copy of the site without the function, where sign-ins last about an hour), go straight back
// through Bungie's sign-in page before the app loads: if you're still signed in on bungie.net, Bungie sends
// you right back here signed in again.
const SIGNIN_KEY = "dm:file:tokens.bin"; // where the app keeps its sign-in (see TokenStore)
const CLIENT_ID = "57186";               // the website's Bungie registration (AppConfig.Web)

function signInExpired() {
  try {
    const t = JSON.parse(localStorage.getItem(SIGNIN_KEY));
    return !!t && new Date(t.RefreshExpiresAt).getTime() <= Date.now() + 60_000;
  } catch {
    return false; // never signed in here (or signed out): show the normal sign-in screen
  }
}

function renewSignIn() {
  // Only try once every few minutes, so backing out of Bungie's page doesn't loop.
  const last = Number(sessionStorage.getItem("dm:renewTried") || 0);
  if (Date.now() - last < 3 * 60_000) return false;
  sessionStorage.setItem("dm:renewTried", String(Date.now()));
  const state = crypto.getRandomValues(new Uint32Array(4)).join("");
  sessionStorage.setItem("dm:pendingState", state);
  location.replace(`https://www.bungie.net/en/OAuth/Authorize?client_id=${CLIENT_ID}&response_type=code&state=${state}`);
  return true;
}

if (!returnedCode && signInExpired() && renewSignIn()) {
  document.body.textContent = "Renewing your Bungie sign-in...";
  throw new Error("renewing sign-in"); // stop here; the page comes back with a new code
}

// Coming back to a tab left open past the hour: renew straight away rather than failing on the next click.
document.addEventListener("visibilitychange", () => {
  if (document.visibilityState === "visible" && signInExpired()) renewSignIn();
});

function signIn(url) {
  const state = new URL(url).searchParams.get("state");
  sessionStorage.setItem("dm:pendingState", state);
  const popup = window.open(url, "dmBungieSignIn", "popup,width=560,height=780");
  if (!popup) {
    // Pop-up blocked: go to Bungie in this tab; the code is picked up when the page reloads.
    location.href = url;
    return new Promise(() => {});
  }
  return new Promise(resolve => {
    let done = false;
    const finish = code => {
      if (done) return;
      done = true;
      window.removeEventListener("message", onMessage);
      clearInterval(timer);
      sessionStorage.removeItem("dm:pendingState");
      resolve(code);
    };
    const onMessage = e => {
      if (e.origin !== location.origin || e.data?.type !== "dm-signin") return;
      finish(e.data.state === state ? e.data.code : "");
    };
    window.addEventListener("message", onMessage);
    const timer = setInterval(() => { if (popup.closed) setTimeout(() => finish(""), 300); }, 500);
  });
}

// --- What the .NET side calls ------------------------------------------------------------------------
globalThis.dmInterop = {
  siteBase: () => new URL(".", document.baseURI).href,
  storageGet: key => { try { return localStorage.getItem(key); } catch { return null; } },
  storageSet: (key, value) => localStorage.setItem(key, value),
  storageRemove: key => { try { localStorage.removeItem(key); } catch { } },
  storageKeys: () => { try { return Object.keys(localStorage); } catch { return []; } },
  signIn,
  openUrl: url => window.open(url, "_blank", "noopener"),
  takePendingCode: () => { const c = pendingCode; pendingCode = null; return c; },
};

// --- Start the app -------------------------------------------------------------------------------------
performance.setResourceTimingBufferSize?.(2000); // so the list of loaded app files below is complete
// "?v=dev" is replaced with the build number when the site is published, so a browser that cached the
// previous version's startup file can't mix it with the new version's files.
import { dotnet } from "./_framework/dotnet.js?v=dev";

// Cloudflare Pages refuses files over 25 MB and the app's main WebAssembly file is bigger, so the Cloudflare copy
// of the site has it gzipped (name + ".gz") and the browser unpacks it here. The deploy step switches this on.
const PACKED_WASM = false;

// The main WebAssembly file is most of the download, so it's fetched here (rather than by .NET) to count its bytes
// for the loading bar. On the Cloudflare copy it's also unpacked here.
function loadResource(type, name, defaultUri) {
  if (type !== "dotnetwasm") return null; // everything else loads normally
  return (async () => {
    const res = await fetch(PACKED_WASM ? defaultUri + ".gz" : defaultUri);
    if (!res.ok) throw new Error(`Couldn't download the app (${res.status}). Please reload the page.`);
    const bytes = await readWithProgress(res);
    const gzipped = bytes[0] === 0x1f && bytes[1] === 0x8b; // unless the server already unpacked it
    const body = gzipped ? new Blob([bytes]).stream().pipeThrough(new DecompressionStream("gzip")) : bytes;
    return new Response(body, { headers: { "content-type": "application/wasm" } });
  })();
}

// --- Loading bar ------------------------------------------------------------------------------------------
// Shows real progress: the main file's bytes (most of the download) plus how many of the other files are in.
const progress = { wasm: 0, wasmTotal: 0, files: 0, filesTotal: 0 };
const splashBar = document.querySelector("#avalonia-splash .bar");
const splashText = document.querySelector("#avalonia-splash p");

async function readWithProgress(res) {
  progress.wasmTotal = Number(res.headers.get("content-length")) || 12_000_000;
  const reader = res.body.getReader();
  const chunks = [];
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    chunks.push(value);
    progress.wasm += value.length;
    showProgress();
  }
  const bytes = new Uint8Array(progress.wasm);
  let at = 0;
  for (const c of chunks) { bytes.set(c, at); at += c.length; }
  return bytes;
}

function showProgress() {
  if (!splashBar) return;
  const wasm = progress.wasmTotal ? Math.min(1, progress.wasm / progress.wasmTotal) : 0;
  const files = progress.filesTotal ? progress.files / progress.filesTotal : 0;
  const share = Math.round((wasm * 0.8 + files * 0.2) * 100);
  splashBar.classList.add("determinate");
  splashBar.firstElementChild.style.width = share + "%";
  if (splashText) splashText.textContent = share < 100
    ? `Downloading the app... ${share}%` + (progress.wasm ? ` (${(progress.wasm / 1e6).toFixed(1)} MB)` : "")
    : "Starting the app...";
}

// The app's files get new names with every build, so the browser can keep them without asking the server
// each visit (.NET re-checks every file by default).
const runtime = await dotnet.withDiagnosticTracing(false)
  .withConfig({ disableNoCacheFetch: true })
  .withModuleConfig({
    onDownloadResourceProgress: (loaded, total) => {
      progress.files = loaded;
      progress.filesTotal = total;
      showProgress();
    },
  })
  .withResourceLoader(loadResource)
  .create();
const config = runtime.getConfig();
keepAppOnDevice();
await runtime.runMain(config.mainAssemblyName, []);

// --- Offline copy -----------------------------------------------------------------------------------------
// sw.js keeps the app's files on this device, so the next visit starts without downloading them again.
// Once this visit's files have loaded, tell it which ones are current so it can drop older builds' files.
function keepAppOnDevice() {
  if (!("serviceWorker" in navigator) || !window.isSecureContext) return; // https, or localhost while testing
  navigator.serviceWorker.register("sw.js").then(async reg => {
    await navigator.serviceWorker.ready;
    const files = performance.getEntriesByType("resource").map(e => e.name).filter(n => n.includes("/_framework/"));
    (reg.active || navigator.serviceWorker.controller)?.postMessage({ type: "dm-in-use", files });
  }).catch(() => {}); // the site works the same without it, just with longer loads
}
