using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SpotLite.Services;

/// <summary>
/// Official Real-Browser Spotify OAuth 2.0 PKCE authentication.
/// Opens accounts.spotify.com in the user's pre-existing default browser, catches the
/// callback on http://127.0.0.1:27182/callback via non-admin TcpListener, and stores DPAPI-protected auto-refreshing tokens.
/// </summary>
public sealed class SpotifyAuthService
{
    public const string RedirectUri = "http://127.0.0.1:27182/callback";
    public const string DefaultBakedClientId = ""; // Optional: bake your Client ID here for zero-config friend builds

    private const string Scopes =
        "user-read-private user-top-read user-library-read user-library-modify " +
        "playlist-read-private playlist-read-collaborative " +
        "playlist-modify-public playlist-modify-private";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private AuthStore _store = new();

    public bool HasSavedSession =>
        (!string.IsNullOrWhiteSpace(_store.RefreshToken) && !string.IsNullOrWhiteSpace(_store.ClientId)) ||
        (!string.IsNullOrWhiteSpace(_store.AccessToken) && DateTimeOffset.UtcNow < _store.ExpiresAtUtc);

    public bool IsTokenValid =>
        !string.IsNullOrWhiteSpace(_store.AccessToken) && DateTimeOffset.UtcNow < _store.ExpiresAtUtc;

    private static string AuthPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Solanify", "auth.dat");

    private static string LegacyAuthPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spot-Lite", "auth.dat");

    public SpotifyAuthService()
    {
        LoadStore();
    }

    public string ResolveClientId(string settingsClientId)
    {
        if (!string.IsNullOrWhiteSpace(settingsClientId)) return settingsClientId.Trim();
        if (!string.IsNullOrWhiteSpace(DefaultBakedClientId)) return DefaultBakedClientId.Trim();
        return _store.ClientId;
    }

    public async Task<(bool Ok, string Message)> LoginInDefaultBrowserAsync(string clientId, CancellationToken ct = default)
    {
        clientId = clientId.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
            return (false, "Enter a Spotify Client ID first.");

        string codeVerifier = GenerateCodeVerifier();
        string codeChallenge = ComputeCodeChallenge(codeVerifier);
        string state = Guid.NewGuid().ToString("N");

        string authUrl =
            "https://accounts.spotify.com/authorize" +
            $"?client_id={Uri.EscapeDataString(clientId)}" +
            "&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            "&code_challenge_method=S256" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&scope={Uri.EscapeDataString(Scopes)}" +
            "&show_dialog=true";

        var listener = new TcpListener(IPAddress.Loopback, 27182);
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            AppLogger.Log("OAuth.ListenerStart", ex);
            return (false, "Port 27182 is busy — close other Spotify tools and try again.");
        }

        try
        {
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            try { listener.Stop(); } catch { }
            AppLogger.Log("OAuth.OpenBrowser", ex);
            return (false, "Could not open your default web browser.");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

            string? code = null;
            string? returnedState = null;
            string? error = null;

            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return ct.IsCancellationRequested
                        ? (false, "Spotify login cancelled.")
                        : (false, "Browser login timed out. Please try again.");
                }

                using (client)
                using (var stream = client.GetStream())
                {
                    client.ReceiveTimeout = 2000;
                    string requestLine = await ReadHttpRequestLineAsync(stream, timeoutCts.Token);
                    if (string.IsNullOrWhiteSpace(requestLine))
                        continue; // Ignore speculative empty browser preconnect

                    string[] parts = requestLine.Split(' ');
                    string target = parts.Length >= 2 ? parts[1] : "/";
                    int qIdx = target.IndexOf('?');
                    string path = qIdx >= 0 ? target[..qIdx] : target;
                    string queryStr = qIdx >= 0 ? target[(qIdx + 1)..] : "";

                    if (!path.StartsWith("/callback", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteHttpResponseAsync(stream, "204 No Content", "text/plain", "");
                        continue; // Skip /favicon.ico or stray requests
                    }

                    var qs = ParseQueryString(queryStr);
                    qs.TryGetValue("code", out code);
                    qs.TryGetValue("state", out returnedState);
                    qs.TryGetValue("error", out error);

                    string html = string.IsNullOrEmpty(error) && !string.IsNullOrEmpty(code)
                        ? "<html><body style='background:#0B0D11;color:#fff;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><div style='text-align:center'><h1 style='color:#FF5FA2'>Solanify Connected!</h1><p style='color:#b3b3b3'>You can close this tab and return to Solanify.</p></div></body></html>"
                        : "<html><body style='background:#0B0D11;color:#fff;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><div style='text-align:center'><h1 style='color:#ff5555'>Login Cancelled</h1><p style='color:#b3b3b3'>You can close this tab.</p></div></body></html>";

                    await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", html);
                    break;
                }
            }

            if (!string.IsNullOrEmpty(error))
                return (false, $"Spotify login declined: {error}");
            if (string.IsNullOrEmpty(code) || returnedState != state)
                return (false, "Invalid OAuth callback state.");

            var form = new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["code_verifier"] = codeVerifier
            };

            using var resp = await _http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form), ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                AppLogger.LogMessage("OAuth.Token", body);
                return (false, $"Token exchange failed ({(int)resp.StatusCode}). Ensure Redirect URI is {RedirectUri}.");
            }

            using var doc = JsonDocument.Parse(body);
            string access = doc.RootElement.GetProperty("access_token").GetString() ?? "";
            string refresh = doc.RootElement.TryGetProperty("refresh_token", out var rProp) ? (rProp.GetString() ?? "") : "";
            int expiresIn = doc.RootElement.TryGetProperty("expires_in", out var eProp) ? eProp.GetInt32() : 3600;

            _store = new AuthStore
            {
                ClientId = clientId,
                AccessToken = access,
                RefreshToken = refresh,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60))
            };
            SaveStore();
            return (true, "Connected to Spotify!");
        }
        catch (OperationCanceledException)
        {
            return (false, "Spotify login cancelled.");
        }
        catch (Exception ex)
        {
            AppLogger.Log("OAuth.Callback", ex);
            return (false, $"OAuth error: {ex.Message}");
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    private static async Task<string> ReadHttpRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        byte[] buf = new byte[1024];
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(1500);
        try
        {
            while (sb.Length < 8192)
            {
                int n = await stream.ReadAsync(buf, 0, buf.Length, readCts.Token);
                if (n <= 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                string s = sb.ToString();
                int eol = s.IndexOf('\n');
                if (eol >= 0)
                    return s[..eol].Trim('\r', '\n', ' ');
            }
        }
        catch { }
        return "";
    }

    private static async Task WriteHttpResponseAsync(NetworkStream stream, string status, string contentType, string body)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        string headers =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(hdrBytes, 0, hdrBytes.Length);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length);
        await stream.FlushAsync();
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return dict;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0)
                dict[Uri.UnescapeDataString(pair)] = "";
            else
                dict[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return dict;
    }

    public async Task<string?> GetValidAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && IsTokenValid)
            return _store.AccessToken;

        if (string.IsNullOrWhiteSpace(_store.RefreshToken) || string.IsNullOrWhiteSpace(_store.ClientId))
            return null;

        await _refreshLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && IsTokenValid)
                return _store.AccessToken;

            var form = new Dictionary<string, string>
            {
                ["client_id"] = _store.ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = _store.RefreshToken
            };

            using var resp = await _http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form), ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                _store.AccessToken = doc.RootElement.GetProperty("access_token").GetString() ?? "";
                if (doc.RootElement.TryGetProperty("refresh_token", out var rProp) && !string.IsNullOrWhiteSpace(rProp.GetString()))
                    _store.RefreshToken = rProp.GetString()!;
                int expiresIn = doc.RootElement.TryGetProperty("expires_in", out var eProp) ? eProp.GetInt32() : 3600;
                _store.ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
                SaveStore();
                return _store.AccessToken;
            }

            AppLogger.LogMessage("Auth.Refresh", $"HTTP {(int)resp.StatusCode}: {body}");
            if (resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized ||
                body.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
            {
                Logout();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Auth.Refresh", ex);
        }
        finally
        {
            _refreshLock.Release();
        }
        return IsTokenValid ? _store.AccessToken : null;
    }

    public void Logout()
    {
        _store = new AuthStore();
        try { if (File.Exists(AuthPath)) File.Delete(AuthPath); } catch { }
        try { if (File.Exists(LegacyAuthPath)) File.Delete(LegacyAuthPath); } catch { }
    }

    private static string GenerateCodeVerifier() => Base64UrlEncode(RandomNumberGenerator.GetBytes(64));

    private static string ComputeCodeChallenge(string verifier) =>
        Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void LoadStore()
    {
        try
        {
            if (!File.Exists(AuthPath) && File.Exists(LegacyAuthPath))
            {
                string? dir = Path.GetDirectoryName(AuthPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(LegacyAuthPath, AuthPath, overwrite: false);
            }
            if (!File.Exists(AuthPath)) return;
            byte[] enc = File.ReadAllBytes(AuthPath);
            byte[] plain = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            string json = Encoding.UTF8.GetString(plain);
            var loaded = JsonSerializer.Deserialize<AuthStore>(json);
            if (loaded != null) _store = loaded;
        }
        catch (Exception ex) { AppLogger.Log("Auth.LoadStore", ex); }
    }

    private void SaveStore()
    {
        try
        {
            string? dir = Path.GetDirectoryName(AuthPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_store);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] enc = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(AuthPath, enc);
        }
        catch (Exception ex) { AppLogger.Log("Auth.SaveStore", ex); }
    }

    private sealed class AuthStore
    {
        public string ClientId { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTimeOffset ExpiresAtUtc { get; set; } = DateTimeOffset.MinValue;
    }
}
