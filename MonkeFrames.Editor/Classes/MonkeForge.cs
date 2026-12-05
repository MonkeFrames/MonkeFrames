using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MonkeFrames.Editor.Components;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace MonkeFrames.Editor.Classes;

/// <summary>
/// Client for the MonkeForge API (https://monkeforge.org/docs/api/endpoints): MonkeFrames' extension listing and
/// downloads, and signing in to MonkeForge with OAuth 2 (authorization code + PKCE, no client secret).
/// Everything runs as coroutines on the main thread (UnityWebRequest), except the loopback listener that receives
/// the browser's sign-in redirect.
/// </summary>
public static class MonkeForge
{
    public const string Site = "https://monkeforge.org";
    public const string Api = Site + "/api/v1";

    /// <summary>MonkeFrames on MonkeForge. Either the GUID or the slug works wherever the API takes a mod.</summary>
    public const string ModGuid = "com.monkeframes.monkeframes";
    public const string ModSlug = "monkeframes";

    /// <summary>MonkeFrames' public OAuth client (PKCE, so no secret is shipped in the mod).</summary>
    public const string ClientId = "9e4a4d0f7282e9b903e38b27";

    /// <summary>
    /// The browser is sent back here after signing in. This exact URI must be one of the redirect URIs in the
    /// MonkeForge application's settings (Settings > Developers > Applications).
    /// </summary>
    public const int CallbackPort = 47613;
    public static readonly string RedirectUri = $"http://127.0.0.1:{CallbackPort}/callback";

    /// <summary>Signed-in access: reading as the user (owned / paid extensions). Publishing would need "publish".</summary>
    public const string Scope = "account";

    private const float SignInTimeoutSeconds = 300f;
    private const int RequestTimeoutSeconds = 30;

    public static string ModPageUrl => $"{Site}/view/{ModSlug}";

    /// <summary>"/media/x.webp" -> "https://monkeforge.org/media/x.webp"; absolute URLs are kept.</summary>
    public static string AbsoluteUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return url;
        return url.StartsWith("/") ? Site + url : Site + "/" + url;
    }

    // =====================================================================
    //  Session (tokens)
    // =====================================================================

    private class TokenSet
    {
        [JsonProperty("access_token")] public string AccessToken;
        [JsonProperty("refresh_token")] public string RefreshToken;
        [JsonProperty("expires_at")] public DateTime ExpiresAtUtc;
        [JsonProperty("scope")] public string Scope;
    }

    private static TokenSet _tokens;
    private static bool _loaded;
    private static bool _cancelSignIn;

    /// <summary>Waiting for the user to finish signing in in their browser.</summary>
    public static bool SigningIn { get; private set; }

    public static bool SignedIn
    {
        get
        {
            EnsureLoaded();
            return _tokens != null && (!string.IsNullOrEmpty(_tokens.RefreshToken) || !string.IsNullOrEmpty(_tokens.AccessToken));
        }
    }

    // Tokens are encrypted for the current Windows user (DPAPI), so copying the file elsewhere doesn't leak them.
    private static string SessionPath => Path.Combine(Constants.DataFolder, "monkeforge-session.bin");
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MonkeFrames/MonkeForge/session/v1");

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(SessionPath)) return;
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(SessionPath), Entropy, DataProtectionScope.CurrentUser);
            _tokens = JsonConvert.DeserializeObject<TokenSet>(Encoding.UTF8.GetString(plain));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MonkeFrames::MonkeForge] Couldn't read the saved sign-in, signing out: {ex.Message}");
            _tokens = null;
            TryDeleteSession();
        }
    }

    private static void SaveSession()
    {
        try
        {
            if (_tokens == null) { TryDeleteSession(); return; }
            byte[] secret = ProtectedData.Protect(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(_tokens)), Entropy,
                DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Constants.DataFolder);
            string temp = SessionPath + ".tmp";
            File.WriteAllBytes(temp, secret);
            if (File.Exists(SessionPath)) File.Delete(SessionPath);
            File.Move(temp, SessionPath);
        }
        catch (Exception ex)
        {
            // Never fall back to writing tokens in plain text: the sign-in just lasts until the game closes.
            Console.WriteLine($"[MonkeFrames::MonkeForge] Couldn't save the sign-in (it lasts until the game closes): {ex.Message}");
        }
    }

    private static void TryDeleteSession()
    {
        try { if (File.Exists(SessionPath)) File.Delete(SessionPath); } catch { }
    }

    public static void SignOut()
    {
        _cancelSignIn = true;
        _tokens = null;
        _loaded = true;
        TryDeleteSession();
    }

    public static void CancelSignIn() => _cancelSignIn = true;

    // =====================================================================
    //  Sign in (OAuth 2 authorization code + PKCE, loopback redirect)
    // =====================================================================

    /// <summary>Opens MonkeForge's sign-in page in the browser. <paramref name="done"/> gets null, or why it failed.</summary>
    public static void SignIn(Action<string> done)
    {
        if (SigningIn || UIManager.Instance == null) return;
        UIManager.Instance.StartCoroutine(SignInRoutine(done));
    }

    private static IEnumerator SignInRoutine(Action<string> done)
    {
        SigningIn = true;
        _cancelSignIn = false;

        string verifier = Base64Url(RandomBytes(64));                               // 86 chars (43..128 allowed)
        string challenge = Base64Url(Sha256(Encoding.ASCII.GetBytes(verifier)));
        string state = Base64Url(RandomBytes(24));

        string error = null, code = null;
        HttpListener listener = null;
        try
        {
            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{CallbackPort}/");
            listener.Start();
        }
        catch (Exception ex)
        {
            error = $"couldn't listen for the sign-in reply on port {CallbackPort} ({ex.Message}). Is another copy of the game signing in?";
        }

        if (error == null)
        {
            string url = Site + "/oauth/authorize"
                + "?response_type=code"
                + "&client_id=" + Uri.EscapeDataString(ClientId)
                + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                + "&scope=" + Uri.EscapeDataString(Scope)
                + "&state=" + Uri.EscapeDataString(state)
                + "&code_challenge=" + Uri.EscapeDataString(challenge)
                + "&code_challenge_method=S256";
            Application.OpenURL(url);

            float started = Time.unscaledTime;
            Task<HttpListenerContext> pending = listener.GetContextAsync();
            while (code == null && error == null)
            {
                if (_cancelSignIn) { error = "sign-in was cancelled."; break; }
                if (Time.unscaledTime - started > SignInTimeoutSeconds) { error = "sign-in timed out. Try again."; break; }
                if (!pending.IsCompleted) { yield return null; continue; }
                if (pending.IsFaulted || pending.IsCanceled) { error = "the sign-in reply couldn't be read."; break; }

                HttpListenerContext ctx = pending.Result;
                pending = null;
                string path = ctx.Request.Url?.AbsolutePath?.TrimEnd('/') ?? "";
                var query = ctx.Request.QueryString;

                if (!string.Equals(path, "/callback", StringComparison.OrdinalIgnoreCase))
                {
                    Respond(ctx, 404, "Not found", "");              // e.g. the browser asking for /favicon.ico
                }
                else if (query["state"] != state)
                {
                    // Not the reply to this sign-in (an old tab, or another page poking the port): ignore it.
                    Respond(ctx, 400, "Sign-in link expired", "This sign-in link is out of date. Start signing in again from MonkeFrames.");
                }
                else if (!string.IsNullOrEmpty(query["error"]))
                {
                    error = query["error"] == "access_denied" ? "you declined access on MonkeForge." : "MonkeForge said: " + query["error"];
                    Respond(ctx, 200, "Not signed in", "MonkeFrames wasn't given access. You can close this tab.");
                }
                else if (!string.IsNullOrEmpty(query["iss"]) && !string.Equals(query["iss"].TrimEnd('/'), Site, StringComparison.OrdinalIgnoreCase))
                {
                    error = "the sign-in reply came from an unexpected server.";
                    Respond(ctx, 400, "Not signed in", "The sign-in reply came from an unexpected server.");
                }
                else if (string.IsNullOrEmpty(query["code"]))
                {
                    error = "MonkeForge didn't send a sign-in code.";
                    Respond(ctx, 400, "Not signed in", "No sign-in code was received. Try again from MonkeFrames.");
                }
                else
                {
                    code = query["code"];
                    Respond(ctx, 200, "Signed in", "You're signed in to MonkeForge. You can close this tab and go back to the game.");
                }

                if (code == null && error == null)
                    pending = listener.GetContextAsync();
            }
        }

        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }

        if (error == null)
        {
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = ClientId,
                ["code_verifier"] = verifier,
            };
            yield return TokenRequest(form, e => error = e);
        }

        SigningIn = false;
        _cancelSignIn = false;
        done?.Invoke(error);
    }

    private static void Respond(HttpListenerContext ctx, int status, string title, string message)
    {
        try
        {
            string html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>" + WebUtility.HtmlEncode(title) +
                          " · MonkeFrames</title></head><body style=\"font-family:sans-serif;background:#111;color:#eee;" +
                          "display:flex;align-items:center;justify-content:center;height:100vh;margin:0\"><div><h2>" +
                          WebUtility.HtmlEncode(title) + "</h2><p>" + WebUtility.HtmlEncode(message) + "</p></div></body></html>";
            byte[] body = Encoding.UTF8.GetBytes(html);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = body.Length;
            ctx.Response.OutputStream.Write(body, 0, body.Length);
            ctx.Response.OutputStream.Close();
        }
        catch { }
    }

    /// <summary>POSTs to the token endpoint and stores the tokens. <paramref name="fail"/> gets a reason on failure.</summary>
    private static IEnumerator TokenRequest(Dictionary<string, string> form, Action<string> fail, Action<bool> invalidGrant = null)
    {
        using UnityWebRequest request = UnityWebRequest.Post(Api + "/oauth/token", form);
        request.timeout = RequestTimeoutSeconds;
        request.SetRequestHeader("Accept", "application/json");
        yield return request.SendWebRequest();

        string text = request.downloadHandler?.text ?? "";
        if (request.result != UnityWebRequest.Result.Success)
        {
            string code = ErrorCode(text);
            invalidGrant?.Invoke(code == "invalid_grant");
            fail(DescribeError(request, text));
            yield break;
        }

        try
        {
            JObject json = JObject.Parse(text);
            string access = (string)json["access_token"];
            if (string.IsNullOrEmpty(access)) { fail("MonkeForge didn't return an access token."); yield break; }
            int expiresIn = (int?)json["expires_in"] ?? 3600;
            _tokens = new TokenSet
            {
                AccessToken = access,
                // A refresh may or may not rotate the refresh token: keep the old one if no new one came back.
                RefreshToken = (string)json["refresh_token"] ?? _tokens?.RefreshToken,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn)),
                Scope = (string)json["scope"],
            };
            _loaded = true;
            SaveSession();
        }
        catch (Exception ex)
        {
            fail("MonkeForge's sign-in reply couldn't be read: " + ex.Message);
        }
    }

    /// <summary>
    /// A valid access token (refreshing it if it expired), or null when signed out. A refresh token MonkeForge
    /// rejects signs the user out; a network failure keeps the session for next time.
    /// </summary>
    private static IEnumerator AccessToken(Action<string> result)
    {
        EnsureLoaded();
        if (_tokens == null) { result(null); yield break; }
        if (!string.IsNullOrEmpty(_tokens.AccessToken) && _tokens.ExpiresAtUtc > DateTime.UtcNow.AddSeconds(60))
        {
            result(_tokens.AccessToken);
            yield break;
        }
        if (string.IsNullOrEmpty(_tokens.RefreshToken)) { SignOut(); result(null); yield break; }

        string error = null;
        bool rejected = false;
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _tokens.RefreshToken,
            ["client_id"] = ClientId,
        };
        yield return TokenRequest(form, e => error = e, bad => rejected = bad);
        if (error != null)
        {
            Console.WriteLine($"[MonkeFrames::MonkeForge] Couldn't refresh the sign-in: {error}");
            if (rejected) SignOut();
            result(null);
            yield break;
        }
        result(_tokens?.AccessToken);
    }

    // =====================================================================
    //  API requests
    // =====================================================================

    /// <summary>A failed request: what to show, and the HTTP status (0 = no response).</summary>
    public class Failure
    {
        public long Status;
        public string Message;
        public override string ToString() => Message;
    }

    /// <summary>GET <paramref name="path"/> (under /api/v1) as JSON, signed in when possible.</summary>
    public static IEnumerator GetJson(string path, Action<JToken> ok, Action<Failure> fail)
    {
        byte[] bytes = null;
        Failure failure = null;
        yield return Get(Api + path, "application/json", b => bytes = b, f => failure = f);
        if (failure != null) { fail(failure); yield break; }
        JToken json;
        try { json = JToken.Parse(Encoding.UTF8.GetString(bytes ?? Array.Empty<byte>())); }
        catch (Exception ex) { fail(new Failure { Status = 200, Message = "MonkeForge's reply couldn't be read: " + ex.Message }); yield break; }
        ok(json);
    }

    /// <summary>Downloads a file (a release download's url), signed in when possible (paid extensions need it).</summary>
    public static IEnumerator Download(string url, Action<byte[]> ok, Action<Failure> fail) =>
        Get(AbsoluteUrl(url), "*/*", ok, fail, timeout: 120);

    private static IEnumerator Get(string url, string accept, Action<byte[]> ok, Action<Failure> fail, int timeout = RequestTimeoutSeconds)
    {
        // Only ever send the token to MonkeForge itself (download URLs come from API data).
        bool ours = url.StartsWith(Site + "/", StringComparison.OrdinalIgnoreCase);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string token = null;
            if (ours) yield return AccessToken(t => token = t);

            using UnityWebRequest request = UnityWebRequest.Get(url);
            request.timeout = timeout;
            request.SetRequestHeader("Accept", accept);
            if (!string.IsNullOrEmpty(token))
                request.SetRequestHeader("Authorization", "Bearer " + token);
            yield return request.SendWebRequest();

            if (request.result == UnityWebRequest.Result.Success)
            {
                ok(request.downloadHandler.data);
                yield break;
            }

            // The access token was revoked or expired early: refresh once and try again.
            if (request.responseCode == 401 && token != null && attempt == 0 && _tokens != null)
            {
                _tokens.ExpiresAtUtc = DateTime.MinValue;
                continue;
            }

            fail(new Failure { Status = request.responseCode, Message = DescribeError(request, request.downloadHandler?.text) });
            yield break;
        }
    }

    private static string ErrorCode(string body)
    {
        try { return (string)JObject.Parse(body)["error"]; }
        catch { return null; }
    }

    /// <summary>MonkeForge's own error text ({"error": "..."} / error_description) when there is one.</summary>
    private static string DescribeError(UnityWebRequest request, string body)
    {
        string serverText = null;
        try
        {
            JObject json = JObject.Parse(body ?? "");
            serverText = (string)json["error_description"] ?? (string)json["error"];
            string errorId = (string)json["error_id"];
            if (!string.IsNullOrEmpty(errorId)) serverText += $" (error id {errorId})";
        }
        catch { }

        if (request.result == UnityWebRequest.Result.ConnectionError)
            return "couldn't reach MonkeForge (" + (request.error ?? "no connection") + ").";

        string fallback = request.responseCode switch
        {
            401 => "you need to sign in to MonkeForge.",
            402 => "this extension has to be bought on MonkeForge first.",
            403 => "MonkeForge doesn't allow this.",
            404 => "not found on MonkeForge (it may have been removed).",
            429 => "MonkeForge is getting too many requests. Wait a moment and try again.",
            503 => "this MonkeForge feature isn't available right now.",
            _ => request.error ?? "request failed",
        };
        return string.IsNullOrEmpty(serverText) ? fallback : serverText;
    }

    // =====================================================================
    //  Helpers
    // =====================================================================

    private static byte[] RandomBytes(int count)
    {
        byte[] bytes = new byte[count];
        using RandomNumberGenerator rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return bytes;
    }

    public static byte[] Sha256(byte[] data)
    {
        using SHA256 sha = SHA256.Create();
        return sha.ComputeHash(data);
    }

    public static string Hex(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (byte b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
