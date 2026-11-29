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
// "?v=dev" is replaced with the build number when the site is published, so a browser that cached the
// previous version's startup file can't mix it with the new version's files.
import { dotnet } from "./_framework/dotnet.js?v=dev";

const runtime = await dotnet.withDiagnosticTracing(false).create();
const config = runtime.getConfig();
await runtime.runMain(config.mainAssemblyName, []);
