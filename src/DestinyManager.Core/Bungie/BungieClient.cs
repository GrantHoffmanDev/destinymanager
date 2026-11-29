using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DestinyManager.Core.Config;

namespace DestinyManager.Core.Bungie;

public sealed class BungieException(int errorCode, string status, string message)
    : Exception($"Bungie API error {status} ({errorCode}): {message}")
{
    public int ErrorCode { get; } = errorCode;
    public string Status { get; } = status;
}

public sealed record ActionResult(bool Success, string Message, JsonElement Response);

/// <summary>Thin wrapper over the Bungie.net platform API: OAuth tokens, GET queries and item actions.</summary>
public sealed class BungieClient
{
    public const string Root = "https://www.bungie.net";
    const string Platform = Root + "/Platform";

    readonly HttpClient _http;
    readonly AppConfig _config;
    readonly TokenStore _store;
    readonly SemaphoreSlim _refreshLock = new(1, 1);
    AuthTokens? _tokens;

    public BungieClient(AppConfig config, TokenStore store)
    {
        _config = config;
        _store = store;
        // Browsers decompress downloads themselves (and don't allow changing how).
        _http = OperatingSystem.IsBrowser()
            ? new HttpClient()
            : new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });
        _http.Timeout = TimeSpan.FromMinutes(15);
        // Browsers set their own User-Agent (and refuse to let pages change it).
        if (!OperatingSystem.IsBrowser())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"DestinyManager/0.1 AppId/{config.ClientId}");
        _tokens = store.Load();
    }

    public HttpClient Http => _http;
    public AppConfig Config => _config;

    /// <summary>Called when the sign-in has expired and can't be refreshed; returns a new authorization code, or null.</summary>
    public Func<CancellationToken, Task<string?>>? Reauthorize { get; set; }

    public bool IsSignedIn =>_tokens is not null && _tokens.RefreshExpiresAt > DateTimeOffset.UtcNow;

    public string BuildAuthorizeUrl(string state) =>
        $"{_config.AuthUrl}?client_id={Uri.EscapeDataString(_config.ClientId)}&response_type=code&state={Uri.EscapeDataString(state)}";

    public Task CompleteSignInAsync(string code, CancellationToken ct = default) =>
        RequestTokensAsync([new("grant_type", "authorization_code"), new("code", code)], ct);

    public void SignOut()
    {
        _tokens = null;
        _store.Clear();
    }

    async Task RequestTokensAsync(IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        // Public clients send their client_id in the form; Confidential ones authenticate with id:secret.
        if (_config.IsPublic) form = form.Append(new("client_id", _config.ClientId));
        using var req = new HttpRequestMessage(HttpMethod.Post, _config.TokenUrl) { Content = new FormUrlEncodedContent(form) };
        if (!_config.IsPublic)
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_config.ClientId}:{_config.ClientSecret}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }
        req.Headers.Add("X-API-Key", _config.ApiKey);

        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"Bungie sign-in failed (HTTP {(int)res.StatusCode}): {Truncate(body)}");

        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        var now = DateTimeOffset.UtcNow;
        var accessExpires = now.AddSeconds(r.GetProperty("expires_in").GetInt32());
        var refresh = r.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
        var refreshExpires = r.TryGetProperty("refresh_expires_in", out var re) ? now.AddSeconds(re.GetInt32()) : accessExpires;
        var membership = r.TryGetProperty("membership_id", out var m) ? m.GetString() : null;

        _tokens = new AuthTokens(r.GetProperty("access_token").GetString()!, accessExpires, refresh, refreshExpires, membership);
        _store.Save(_tokens);
    }

    async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var tokens = _tokens ?? throw new InvalidOperationException("Not signed in to Bungie.");
        if (!forceRefresh && tokens.AccessExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60)) return tokens.AccessToken;

        await _refreshLock.WaitAsync(ct);
        try
        {
            tokens = _tokens ?? throw new InvalidOperationException("Not signed in to Bungie.");
            if (!forceRefresh && tokens.AccessExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60)) return tokens.AccessToken;
            if (string.IsNullOrEmpty(tokens.RefreshToken) || tokens.RefreshExpiresAt <= DateTimeOffset.UtcNow)
            {
                // Public clients get no refresh token: sign in again (Bungie usually remembers you,
                // so the sign-in window closes by itself or needs one click).
                if (Reauthorize is not null && await Reauthorize(ct) is { } code)
                {
                    await CompleteSignInAsync(code, ct);
                    return _tokens!.AccessToken;
                }
                SignOut();
                throw new InvalidOperationException("Your Bungie sign-in expired. Please sign in again.");
            }
            await RequestTokensAsync([new("grant_type", "refresh_token"), new("refresh_token", tokens.RefreshToken)], ct);
            return _tokens!.AccessToken;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, bool auth, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, Platform + path);
            req.Headers.Add("X-API-Key", _config.ApiKey);
            if (auth) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(attempt > 0, ct));
            if (body is not null) req.Content = JsonContent.Create(body);

            using var res = await _http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && auth && attempt == 0) continue;

            var text = await res.Content.ReadAsStringAsync(ct);
            JsonElement root;
            try
            {
                using var doc = JsonDocument.Parse(text);
                root = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new InvalidOperationException($"Bungie returned HTTP {(int)res.StatusCode}: {Truncate(text)}");
            }

            var throttle = root.TryGetProperty("ThrottleSeconds", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;
            if (throttle > 0) await Task.Delay(TimeSpan.FromSeconds(throttle), ct);
            return root;
        }
    }

    /// <summary>GET a platform path (e.g. "/Destiny2/Manifest/") and return its Response element.</summary>
    public async Task<JsonElement> GetAsync(string path, bool auth = true, CancellationToken ct = default)
    {
        var root = await SendAsync(HttpMethod.Get, path, null, auth, ct);
        var code = root.TryGetProperty("ErrorCode", out var c) ? c.GetInt32() : 0;
        if (code != 1)
        {
            throw new BungieException(code,
                root.TryGetProperty("ErrorStatus", out var s) ? s.GetString() ?? "" : "",
                root.TryGetProperty("Message", out var m) ? m.GetString() ?? "" : "");
        }
        return root.GetProperty("Response");
    }

    /// <summary>POST an item action. Never throws for Bungie-level errors; check Success.</summary>
    public async Task<ActionResult> PostActionAsync(string path, object body, CancellationToken ct = default)
    {
        try
        {
            var root = await SendAsync(HttpMethod.Post, path, body, auth: true, ct);
            var code = root.TryGetProperty("ErrorCode", out var c) ? c.GetInt32() : 0;
            var message = root.TryGetProperty("Message", out var m) ? m.GetString() ?? "" : "";
            var status = root.TryGetProperty("ErrorStatus", out var s) ? s.GetString() ?? "" : "";
            var response = root.TryGetProperty("Response", out var r) ? r : default;
            return new ActionResult(code == 1, code == 1 ? "OK" : $"{status}: {message}", response);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ActionResult(false, ex.Message, default);
        }
    }

    static string Truncate(string s) => s.Length > 400 ? s[..400] + "..." : s;
}
