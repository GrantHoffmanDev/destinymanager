// POST /api/token: the website's Bungie sign-in, done on Cloudflare's side.
//
// Bungie gives long sign-ins (a 90-day refresh token) only to "Confidential" registrations, which prove
// who they are with a client secret. A web page can't keep a secret, so the page sends its sign-in code
// (or refresh token) here, and this adds the secret, kept as the Cloudflare secret BUNGIE_CLIENT_SECRET.
//
// Without that secret set, it passes the request through unchanged (the registration is then Public and
// sign-ins last about an hour), so the site works either way.

const BUNGIE_TOKEN_URL = "https://www.bungie.net/platform/app/oauth/token/";
const CLIENT_ID = "57186"; // the website's Bungie registration
const ALLOWED_GRANTS = new Set(["authorization_code", "refresh_token"]);

export async function onRequest({ request, env }) {
  if (request.method !== "POST") return text("Use POST.", 405);

  // Only the site itself may use this (browsers always send Origin with a POST).
  const origin = request.headers.get("Origin");
  if (origin !== new URL(request.url).origin) return text("Not allowed.", 403);

  // A sign-in code or refresh token is well under 4 KB; refuse anything bigger.
  const body = await request.text();
  if (body.length > 4096) return text("Too large.", 413);
  const form = new URLSearchParams(body);
  if (!ALLOWED_GRANTS.has(form.get("grant_type") || "")) return text("Unsupported grant_type.", 400);

  const headers = { "Content-Type": "application/x-www-form-urlencoded" };
  const apiKey = request.headers.get("X-API-Key");
  if (apiKey) headers["X-API-Key"] = apiKey;

  const secret = env.BUNGIE_CLIENT_SECRET;
  if (secret) {
    // Confidential: authenticate with id:secret instead of client_id in the form.
    form.delete("client_id");
    headers["Authorization"] = "Basic " + btoa(`${CLIENT_ID}:${secret}`);
  } else {
    form.set("client_id", CLIENT_ID);
  }

  const res = await fetch(BUNGIE_TOKEN_URL, { method: "POST", headers, body: form.toString() });
  return new Response(await res.text(), {
    status: res.status,
    headers: { "Content-Type": res.headers.get("Content-Type") || "application/json", "Cache-Control": "no-store" },
  });
}

function text(body, status) {
  return new Response(body, { status, headers: { "Content-Type": "text/plain", "Cache-Control": "no-store" } });
}
