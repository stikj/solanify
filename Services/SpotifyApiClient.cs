using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SpotLite.Services;

/// <summary>
/// Real-time Spotify Web API client supporting:
/// - User profile, Liked Songs, Playlists, Playlist Tracks (updated for 2026 Spotify Web API routes)
/// - Two-way real-time Like / Unlike sync (/v1/me/library with legacy fallback)
/// - Spotify catalog search (paginated at limit=10)
/// - Public Spotify URL / short link import &amp; Exportify CSV parsing
/// </summary>
public sealed class SpotifyApiClient
{
    private readonly SpotifyAuthService _auth;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public bool LastApiOk { get; private set; }
    public HttpStatusCode LastStatus { get; private set; }
    public string LastError { get; private set; } = "";

    public SpotifyApiClient(SpotifyAuthService auth)
    {
        _auth = auth;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    private async Task<HttpResponseMessage?> SendAuthedAsync(HttpMethod method, string url, CancellationToken ct)
    {
        string? token = await _auth.GetValidAccessTokenAsync(forceRefresh: false, ct);
        if (string.IsNullOrWhiteSpace(token)) return null;

        var resp = await SendOnceAsync(method, url, token, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            resp.Dispose();
            token = await _auth.GetValidAccessTokenAsync(forceRefresh: true, ct);
            if (string.IsNullOrWhiteSpace(token)) return null;
            resp = await SendOnceAsync(method, url, token, ct);
        }
        return resp;
    }

    private Task<HttpResponseMessage> SendOnceAsync(HttpMethod method, string url, string token, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("Accept", "application/json");
        return _http.SendAsync(req, ct);
    }

    private async Task<(bool Ok, HttpStatusCode Status, string? Error, JsonDocument? Doc)> GetJsonDetailedAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var resp = await SendAuthedAsync(HttpMethod.Get, url, ct);
            if (resp == null)
            {
                LastApiOk = false;
                LastStatus = 0;
                LastError = "Not signed in to Spotify";
                return (false, 0, LastError, null);
            }

            if (resp.StatusCode == (HttpStatusCode)429 && attempt == 0)
            {
                int sec = (int)(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 2);
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(sec, 1, 5)), ct);
                continue;
            }

            string body = await resp.Content.ReadAsStringAsync(ct);
            LastStatus = resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
            {
                LastApiOk = false;
                LastError = $"HTTP {(int)resp.StatusCode}";
                AppLogger.LogMessage("SpotifyApi.Http", $"{(int)resp.StatusCode} {url} :: {body}");
                return (false, resp.StatusCode, LastError, null);
            }

            LastApiOk = true;
            LastError = "";
            return (true, resp.StatusCode, null, JsonDocument.Parse(body));
        }

        LastApiOk = false;
        LastError = "Rate limited (429)";
        return (false, (HttpStatusCode)429, LastError, null);
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        var (_, _, _, doc) = await GetJsonDetailedAsync(url, ct);
        return doc;
    }

    public async Task<UserProfile?> GetCurrentUserAsync(CancellationToken ct = default)
    {
        try
        {
            using var doc = await GetJsonAsync("https://api.spotify.com/v1/me", ct);
            if (doc == null) return null;
            var root = doc.RootElement;
            string avatar = "";
            if (root.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0 && imgs[0].ValueKind == JsonValueKind.Object)
                avatar = imgs[0].TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "";

            return new UserProfile
            {
                Id = root.TryGetProperty("id", out var id) ? (id.GetString() ?? "") : "",
                DisplayName = root.TryGetProperty("display_name", out var dn) ? (dn.GetString() ?? "Spotify User") : "Spotify User",
                AvatarUrl = avatar,
                Product = root.TryGetProperty("product", out var pr) ? (pr.GetString() ?? "free") : "free"
            };
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.Me", ex);
            return null;
        }
    }

    public async Task<List<TrackItem>> GetLikedSongsAsync(int maxTracks = 2000, CancellationToken ct = default)
    {
        var results = new List<TrackItem>();
        string? nextUrl = "https://api.spotify.com/v1/me/tracks?limit=50";
        bool anyOk = false;

        try
        {
            while (!string.IsNullOrEmpty(nextUrl) && results.Count < maxTracks)
            {
                var (ok, _, _, doc) = await GetJsonDetailedAsync(nextUrl, ct);
                if (!ok || doc == null) break;
                anyOk = true;

                using (doc)
                {
                    if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in items.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            JsonElement tr = default;
                            if (item.TryGetProperty("track", out var t1) && t1.ValueKind == JsonValueKind.Object) tr = t1;
                            else if (item.TryGetProperty("item", out var t2) && t2.ValueKind == JsonValueKind.Object) tr = t2;
                            if (tr.ValueKind == JsonValueKind.Object)
                            {
                                var parsed = ParseTrack(tr, isLiked: true);
                                if (parsed != null) results.Add(parsed);
                            }
                        }
                    }

                    nextUrl = doc.RootElement.TryGetProperty("next", out var nProp) && nProp.ValueKind == JsonValueKind.String
                        ? nProp.GetString()
                        : null;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.LikedSongs", ex);
        }
        LastApiOk = anyOk;
        return results;
    }

    public async Task<List<PlaylistItem>> GetUserPlaylistsAsync(CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        string? nextUrl = "https://api.spotify.com/v1/me/playlists?limit=50";
        bool anyOk = false;

        try
        {
            while (!string.IsNullOrEmpty(nextUrl) && list.Count < 250)
            {
                var (ok, _, _, doc) = await GetJsonDetailedAsync(nextUrl, ct);
                if (!ok || doc == null) break;
                anyOk = true;

                using (doc)
                {
                    if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in items.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            string id = item.TryGetProperty("id", out var idP) ? (idP.GetString() ?? "") : "";
                            string name = item.TryGetProperty("name", out var nP) ? (nP.GetString() ?? "Untitled") : "Untitled";
                            if (string.IsNullOrWhiteSpace(id)) continue;

                            string thumb = "";
                            if (item.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0 && imgs[0].ValueKind == JsonValueKind.Object)
                                thumb = imgs[0].TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "";

                            string owner = "";
                            if (item.TryGetProperty("owner", out var ow) && ow.ValueKind == JsonValueKind.Object)
                                owner = ow.TryGetProperty("display_name", out var dn) ? (dn.GetString() ?? "") : "";

                            int count = 0;
                            if (item.TryGetProperty("items", out var itObj) && itObj.ValueKind == JsonValueKind.Object &&
                                itObj.TryGetProperty("total", out var itTot) && itTot.ValueKind == JsonValueKind.Number)
                                count = itTot.GetInt32();
                            else if (item.TryGetProperty("tracks", out var trObj) && trObj.ValueKind == JsonValueKind.Object &&
                                     trObj.TryGetProperty("total", out var trTot) && trTot.ValueKind == JsonValueKind.Number)
                                count = trTot.GetInt32();

                            string snap = item.TryGetProperty("snapshot_id", out var sn) ? (sn.GetString() ?? "") : "";

                            list.Add(new PlaylistItem
                            {
                                Id = id,
                                Name = name,
                                Owner = owner,
                                ThumbnailUrl = thumb,
                                TrackCount = count,
                                SnapshotId = snap
                            });
                        }
                    }

                    nextUrl = doc.RootElement.TryGetProperty("next", out var nProp) && nProp.ValueKind == JsonValueKind.String
                        ? nProp.GetString()
                        : null;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.Playlists", ex);
        }
        LastApiOk = anyOk;
        return list;
    }

    public async Task<List<TrackItem>> GetPlaylistTracksAsync(string playlistId, int maxTracks = 1000, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        string escapedId = Uri.EscapeDataString(playlistId);
        string? nextUrl = $"https://api.spotify.com/v1/playlists/{escapedId}/items?limit=50";

        try
        {
            bool triedLegacyRoute = false;
            while (!string.IsNullOrEmpty(nextUrl) && list.Count < maxTracks)
            {
                var (ok, status, _, doc) = await GetJsonDetailedAsync(nextUrl, ct);
                if (!ok && !triedLegacyRoute && status == HttpStatusCode.NotFound)
                {
                    triedLegacyRoute = true;
                    nextUrl = $"https://api.spotify.com/v1/playlists/{escapedId}/tracks?limit=50";
                    continue;
                }
                if (!ok && status == HttpStatusCode.Forbidden && list.Count == 0)
                {
                    // 2026 Dev Mode blocks followed/editorial playlists; fall back to public embed
                    var (_, embedTracks) = await ScrapePublicEmbedAsync("playlist", playlistId, ct);
                    return embedTracks;
                }
                if (!ok || doc == null) break;

                using (doc)
                {
                    if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var entry in items.EnumerateArray())
                        {
                            if (entry.ValueKind != JsonValueKind.Object) continue;
                            JsonElement tr = default;
                            if (entry.TryGetProperty("item", out var t1) && t1.ValueKind == JsonValueKind.Object) tr = t1;
                            else if (entry.TryGetProperty("track", out var t2) && t2.ValueKind == JsonValueKind.Object) tr = t2;
                            if (tr.ValueKind == JsonValueKind.Object)
                            {
                                var parsed = ParseTrack(tr);
                                if (parsed != null) list.Add(parsed);
                            }
                        }
                    }

                    nextUrl = doc.RootElement.TryGetProperty("next", out var nProp) && nProp.ValueKind == JsonValueKind.String
                        ? nProp.GetString()
                        : null;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.PlaylistTracks", ex);
        }
        return list;
    }

    public Task<List<TrackItem>> SearchTracksAsync(string query, int limit, CancellationToken ct) =>
        SearchTracksAsync(query, limit, 0, ct);

    public async Task<List<TrackItem>> SearchTracksAsync(string query, int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        int target = Math.Clamp(limit, 1, 100);
        int baseOffset = Math.Max(0, offset);
        try
        {
            // 2026 Spotify Web API search limit max = 10 per request.
            // Fetch pages concurrently in batches of 5 for fast 50-track loading.
            var pageOffsets = new List<(int Offset, int PageSize)>();
            int rem = target;
            int cur = baseOffset;
            while (rem > 0)
            {
                int page = Math.Min(10, rem);
                pageOffsets.Add((cur, page));
                cur += page;
                rem -= page;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int b = 0; b < pageOffsets.Count; b += 5)
            {
                var batch = pageOffsets.Skip(b).Take(5).ToArray();
                var tasks = batch.Select(async p =>
                {
                    string url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track&limit={p.PageSize}&offset={p.Offset}";
                    using var doc = await GetJsonAsync(url, ct);
                    var pageTracks = new List<TrackItem>();
                    if (doc != null &&
                        doc.RootElement.TryGetProperty("tracks", out var tracks) &&
                        tracks.ValueKind == JsonValueKind.Object &&
                        tracks.TryGetProperty("items", out var items) &&
                        items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tr in items.EnumerateArray())
                        {
                            if (tr.ValueKind != JsonValueKind.Object) continue;
                            var parsed = ParseTrack(tr);
                            if (parsed != null) pageTracks.Add(parsed);
                        }
                    }
                    return pageTracks;
                }).ToArray();

                var results = await Task.WhenAll(tasks);
                bool hitEnd = false;
                for (int i = 0; i < results.Length; i++)
                {
                    foreach (var tr in results[i])
                    {
                        string key = !string.IsNullOrWhiteSpace(tr.Id) ? tr.Id : $"{tr.Title}|{tr.Artist}";
                        if (seen.Add(key)) list.Add(tr);
                    }
                    if (results[i].Count < batch[i].PageSize) hitEnd = true;
                }
                if (hitEnd || list.Count >= target) break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.Search", ex);
        }
        return list;
    }

    public async Task<List<PlaylistItem>> SearchPlaylistsAsync(string query, int limit = 12, int offset = 0, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        int target = Math.Clamp(limit, 1, 50);
        int baseOffset = Math.Max(0, offset);
        try
        {
            var pageOffsets = new List<(int Offset, int PageSize)>();
            int rem = target;
            int cur = baseOffset;
            while (rem > 0)
            {
                int page = Math.Min(10, rem);
                pageOffsets.Add((cur, page));
                cur += page;
                rem -= page;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int b = 0; b < pageOffsets.Count; b += 4)
            {
                var batch = pageOffsets.Skip(b).Take(4).ToArray();
                var tasks = batch.Select(async p =>
                {
                    string url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=playlist&limit={p.PageSize}&offset={p.Offset}";
                    using var doc = await GetJsonAsync(url, ct);
                    var pagePls = new List<PlaylistItem>();
                    if (doc != null &&
                        doc.RootElement.TryGetProperty("playlists", out var pls) &&
                        pls.ValueKind == JsonValueKind.Object &&
                        pls.TryGetProperty("items", out var items) &&
                        items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in items.EnumerateArray())
                        {
                            if (el.ValueKind != JsonValueKind.Object) continue;
                            var pl = ParsePlaylist(el);
                            if (pl != null) pagePls.Add(pl);
                        }
                    }
                    return pagePls;
                }).ToArray();

                var results = await Task.WhenAll(tasks);
                bool hitEnd = false;
                for (int i = 0; i < results.Length; i++)
                {
                    foreach (var pl in results[i])
                    {
                        if (seen.Add(pl.Id)) list.Add(pl);
                    }
                    if (results[i].Count == 0) hitEnd = true;
                }
                if (hitEnd || list.Count >= target) break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.SearchPlaylists", ex);
        }
        return list;
    }

    private static PlaylistItem? ParsePlaylist(JsonElement el)
    {
        string id = el.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.String ? (idP.GetString() ?? "") : "";
        string name = el.TryGetProperty("name", out var nP) && nP.ValueKind == JsonValueKind.String ? (nP.GetString() ?? "") : "";
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;

        string owner = "";
        if (el.TryGetProperty("owner", out var own) && own.ValueKind == JsonValueKind.Object)
        {
            if (own.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String)
                owner = dn.GetString() ?? "";
            else if (own.TryGetProperty("id", out var oid) && oid.ValueKind == JsonValueKind.String)
                owner = oid.GetString() ?? "";
        }

        string thumb = "";
        if (el.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0)
        {
            var chosen = imgs.GetArrayLength() > 1 ? imgs[1] : imgs[0];
            if (chosen.ValueKind == JsonValueKind.Object && chosen.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                thumb = u.GetString() ?? "";
        }

        int total = 0;
        if (el.TryGetProperty("items", out var itObj) && itObj.ValueKind == JsonValueKind.Object &&
            itObj.TryGetProperty("total", out var tot1) && tot1.ValueKind == JsonValueKind.Number)
            total = tot1.GetInt32();
        else if (el.TryGetProperty("tracks", out var trObj) && trObj.ValueKind == JsonValueKind.Object &&
            trObj.TryGetProperty("total", out var tot2) && tot2.ValueKind == JsonValueKind.Number)
            total = tot2.GetInt32();

        string extUrl = $"https://open.spotify.com/playlist/{id}";
        if (el.TryGetProperty("external_urls", out var ext) && ext.ValueKind == JsonValueKind.Object &&
            ext.TryGetProperty("spotify", out var spu) && spu.ValueKind == JsonValueKind.String)
            extUrl = spu.GetString() ?? extUrl;

        return new PlaylistItem
        {
            Id = id,
            Name = name,
            Owner = string.IsNullOrWhiteSpace(owner) ? "Spotify" : owner,
            ThumbnailUrl = thumb,
            TrackCount = total,
            Source = "spotify",
            ExternalUrl = extUrl,
            IsLocalOnly = true
        };
    }

    public async Task<(List<TrackItem> Tracks, bool HasMore)> SearchPublicCatalogTracksAsync(
        string query, int limit = 100, int offset = 0, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        bool hasMore = false;
        int target = Math.Clamp(limit, 1, 150);
        int baseIndex = Math.Max(0, offset);
        try
        {
            var pages = new List<(int Index, int Size)>();
            int rem = target;
            int cur = baseIndex;
            while (rem > 0)
            {
                int sz = Math.Min(50, rem);
                pages.Add((cur, sz));
                cur += sz;
                rem -= sz;
            }

            var tasks = pages.Select(async p =>
            {
                string url = $"https://api.deezer.com/search/track?q={Uri.EscapeDataString(query)}&limit={p.Size}&index={p.Index}";
                using var resp = await _http.GetAsync(url, ct);
                var pageTracks = new List<TrackItem>();
                bool pageNext = false;
                if (!resp.IsSuccessStatusCode) return (pageTracks, false);

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = doc.RootElement;

                if (root.TryGetProperty("next", out var nextP) && nextP.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nextP.GetString()))
                    pageNext = true;

                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var tr = ParseDeezerTrack(item);
                        if (tr != null) pageTracks.Add(tr);
                    }
                }
                return (pageTracks, pageNext);
            }).ToArray();

            var results = await Task.WhenAll(tasks);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (baseIndex == 0)
            {
                var artistTop = await TryFetchMatchedArtistTopTracksAsync(query, ct);
                foreach (var tr in artistTop)
                {
                    if (seen.Add($"{tr.Title}|{tr.Artist}"))
                        list.Add(tr);
                }
            }

            foreach (var (pageTracks, pageNext) in results)
            {
                foreach (var tr in pageTracks)
                {
                    if (seen.Add($"{tr.Title}|{tr.Artist}"))
                        list.Add(tr);
                }
                hasMore = pageNext;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.PublicCatalogTracks", ex);
        }
        return (list, hasMore);
    }

    private async Task<List<TrackItem>> TryFetchMatchedArtistTopTracksAsync(string query, CancellationToken ct)
    {
        var list = new List<TrackItem>();
        try
        {
            string qNorm = NormalizeSearchKey(query);
            if (qNorm.Length < 2) return list;

            string aUrl = $"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(query)}&limit=3";
            using var resp = await _http.GetAsync(aUrl, ct);
            if (!resp.IsSuccessStatusCode) return list;

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return list;

            long matchedArtistId = 0;
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string name = item.TryGetProperty("name", out var nP) && nP.ValueKind == JsonValueKind.String ? (nP.GetString() ?? "") : "";
                long id = item.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.Number ? idP.GetInt64() : 0;
                if (id <= 0 || string.IsNullOrWhiteSpace(name)) continue;

                string aNorm = NormalizeSearchKey(name);
                if (aNorm == qNorm || aNorm.StartsWith(qNorm, StringComparison.Ordinal))
                {
                    matchedArtistId = id;
                    break;
                }
            }
            if (matchedArtistId <= 0) return list;

            string topUrl = $"https://api.deezer.com/artist/{matchedArtistId}/top?limit=25";
            using var topResp = await _http.GetAsync(topUrl, ct);
            if (!topResp.IsSuccessStatusCode) return list;

            using var topStream = await topResp.Content.ReadAsStreamAsync(ct);
            using var topDoc = await JsonDocument.ParseAsync(topStream, cancellationToken: ct);
            if (topDoc.RootElement.TryGetProperty("data", out var topData) && topData.ValueKind == JsonValueKind.Array)
            {
                foreach (var trEl in topData.EnumerateArray())
                {
                    if (trEl.ValueKind != JsonValueKind.Object) continue;
                    var tr = ParseDeezerTrack(trEl);
                    if (tr != null) list.Add(tr);
                }
            }
        }
        catch { }
        return list;
    }

    private static string NormalizeSearchKey(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == ' ') sb.Append(c);
        }
        return Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
    }

    private static List<TrackItem> RankTracksForQuery(List<TrackItem> tracks, string query)
    {
        string q = NormalizeSearchKey(query);
        if (string.IsNullOrWhiteSpace(q) || tracks.Count <= 1) return tracks;
        string[] qWords = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        int ScoreTrack(TrackItem t)
        {
            string title = NormalizeSearchKey(t.Title);
            string artist = NormalizeSearchKey(t.Artist);
            string primaryArtist = NormalizeSearchKey(t.Artist.Split(',')[0]);

            int score = 0;
            if (primaryArtist == q || artist == q) score += 120;
            else if (primaryArtist.StartsWith(q, StringComparison.Ordinal) || artist.StartsWith(q, StringComparison.Ordinal)) score += 90;
            else if (artist.Contains(q, StringComparison.Ordinal)) score += 65;

            if (title == q) score += 130;
            else if (title.StartsWith(q, StringComparison.Ordinal)) score += 85;
            else if (title.Contains(q, StringComparison.Ordinal)) score += 55;

            if (score == 0 && qWords.Length > 1)
            {
                string combined = $"{artist} {title}";
                int hits = qWords.Count(w => combined.Contains(w, StringComparison.Ordinal));
                if (hits == qWords.Length) score += 50;
                else score += hits * 12;
            }
            return score;
        }

        return tracks
            .Select((t, idx) => (Track: t, Score: ScoreTrack(t), Index: idx))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Select(x => x.Track)
            .ToList();
    }

    private static List<PlaylistItem> RankPlaylistsForQuery(List<PlaylistItem> playlists, string query)
    {
        string q = NormalizeSearchKey(query);
        if (string.IsNullOrWhiteSpace(q) || playlists.Count <= 1) return playlists;

        int ScorePlaylist(PlaylistItem p)
        {
            string name = NormalizeSearchKey(p.Name);
            int score = 0;
            if (name == q) score += 100;
            else if (name.StartsWith(q, StringComparison.Ordinal)) score += 75;
            else if (name.Contains(q, StringComparison.Ordinal)) score += 50;
            if (p.TrackCount >= 10) score += 10;
            return score;
        }

        return playlists
            .Select((p, idx) => (Pl: p, Score: ScorePlaylist(p), Index: idx))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Select(x => x.Pl)
            .ToList();
    }

    public async Task<(List<PlaylistItem> Playlists, bool HasMore)> SearchPublicCatalogPlaylistsAsync(
        string query, int limit = 30, int offset = 0, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        bool hasMore = false;
        int target = Math.Clamp(limit, 1, 60);
        int baseIndex = Math.Max(0, offset);
        try
        {
            var pages = new List<(int Index, int Size)>();
            int rem = target;
            int cur = baseIndex;
            while (rem > 0)
            {
                int sz = Math.Min(25, rem);
                pages.Add((cur, sz));
                cur += sz;
                rem -= sz;
            }

            var tasks = pages.Select(async p =>
            {
                string url = $"https://api.deezer.com/search/playlist?q={Uri.EscapeDataString(query)}&limit={p.Size}&index={p.Index}";
                using var resp = await _http.GetAsync(url, ct);
                var pagePls = new List<PlaylistItem>();
                bool pageNext = false;
                if (!resp.IsSuccessStatusCode) return (pagePls, false);

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = doc.RootElement;

                if (root.TryGetProperty("next", out var nextP) && nextP.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nextP.GetString()))
                    pageNext = true;

                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        long idNum = item.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.Number ? idP.GetInt64() : 0;
                        string title = item.TryGetProperty("title", out var tP) && tP.ValueKind == JsonValueKind.String ? (tP.GetString() ?? "") : "";
                        if (idNum <= 0 || string.IsNullOrWhiteSpace(title)) continue;

                        int nbTracks = item.TryGetProperty("nb_tracks", out var nbP) && nbP.ValueKind == JsonValueKind.Number ? nbP.GetInt32() : 0;
                        string thumb = "";
                        if (item.TryGetProperty("picture_medium", out var pm) && pm.ValueKind == JsonValueKind.String)
                            thumb = pm.GetString() ?? "";
                        else if (item.TryGetProperty("picture_big", out var pb) && pb.ValueKind == JsonValueKind.String)
                            thumb = pb.GetString() ?? "";

                        string owner = "Curated";
                        if (item.TryGetProperty("user", out var uObj) && uObj.ValueKind == JsonValueKind.Object &&
                            uObj.TryGetProperty("name", out var un) && un.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(un.GetString()))
                            owner = un.GetString()!;

                        string link = item.TryGetProperty("link", out var lP) && lP.ValueKind == JsonValueKind.String ? (lP.GetString() ?? "") : "";

                        pagePls.Add(new PlaylistItem
                        {
                            Id = $"dz_pl:{idNum}",
                            Name = title,
                            Owner = owner,
                            ThumbnailUrl = thumb,
                            TrackCount = nbTracks,
                            Source = "deezer",
                            ExternalUrl = link,
                            IsLocalOnly = true
                        });
                    }
                }
                return (pagePls, pageNext);
            }).ToArray();

            var results = await Task.WhenAll(tasks);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (pagePls, pageNext) in results)
            {
                foreach (var pl in pagePls)
                {
                    if (seen.Add(pl.Id)) list.Add(pl);
                }
                hasMore = pageNext;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.PublicCatalogPlaylists", ex);
        }
        return (list, hasMore);
    }

    public async Task<List<TrackItem>> GetPublicCatalogPlaylistTracksAsync(string playlistId, int maxTracks = 200, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        string rawId = playlistId.StartsWith("dz_pl:", StringComparison.OrdinalIgnoreCase)
            ? playlistId[6..]
            : playlistId;
        if (string.IsNullOrWhiteSpace(rawId)) return list;

        string? nextUrl = $"https://api.deezer.com/playlist/{Uri.EscapeDataString(rawId)}/tracks?limit=100";
        try
        {
            while (!string.IsNullOrEmpty(nextUrl) && list.Count < maxTracks)
            {
                using var resp = await _http.GetAsync(nextUrl, ct);
                if (!resp.IsSuccessStatusCode) break;

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = doc.RootElement;

                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var tr = ParseDeezerTrack(item);
                        if (tr != null) list.Add(tr);
                        if (list.Count >= maxTracks) break;
                    }
                }

                nextUrl = root.TryGetProperty("next", out var nP) && nP.ValueKind == JsonValueKind.String
                    ? nP.GetString()
                    : null;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.PublicCatalogPlaylistTracks", ex);
        }
        return list;
    }

    private static TrackItem? ParseDeezerTrack(JsonElement item)
    {
        long idNum = item.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.Number ? idP.GetInt64() : 0;
        string title = item.TryGetProperty("title", out var tP) && tP.ValueKind == JsonValueKind.String ? (tP.GetString() ?? "") : "";
        if (idNum <= 0 || string.IsNullOrWhiteSpace(title)) return null;

        string artist = "Unknown Artist";
        if (item.TryGetProperty("artist", out var aObj) && aObj.ValueKind == JsonValueKind.Object &&
            aObj.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(an.GetString()))
            artist = an.GetString()!;

        string album = "";
        string thumb = "";
        if (item.TryGetProperty("album", out var albObj) && albObj.ValueKind == JsonValueKind.Object)
        {
            if (albObj.TryGetProperty("title", out var at) && at.ValueKind == JsonValueKind.String)
                album = at.GetString() ?? "";
            if (albObj.TryGetProperty("cover_medium", out var cm) && cm.ValueKind == JsonValueKind.String)
                thumb = cm.GetString() ?? "";
            else if (albObj.TryGetProperty("cover_big", out var cb) && cb.ValueKind == JsonValueKind.String)
                thumb = cb.GetString() ?? "";
        }

        int durSec = item.TryGetProperty("duration", out var dP) && dP.ValueKind == JsonValueKind.Number ? dP.GetInt32() : 0;
        string link = item.TryGetProperty("link", out var lP) && lP.ValueKind == JsonValueKind.String ? (lP.GetString() ?? "") : "";

        return new TrackItem
        {
            Id = $"dz:{idNum}",
            Title = title,
            Artist = artist,
            Album = album,
            ThumbnailUrl = thumb,
            SpotifyUrl = link,
            DurationMs = durSec * 1000
        };
    }

    public async Task<SearchPageResult> SearchCombinedAsync(
        string query,
        int trackLimit = 50,
        int trackOffset = 0,
        int playlistLimit = 12,
        int playlistOffset = 0,
        bool fetchTracks = true,
        bool fetchPlaylists = true,
        CancellationToken ct = default)
    {
        var tracks = new List<TrackItem>();
        var playlists = new List<PlaylistItem>();
        bool hasMoreTracks = false;
        bool hasMorePlaylists = false;
        string sourceLabel = "";

        if (_auth.HasSavedSession)
        {
            var tTask = fetchTracks
                ? SearchTracksAsync(query, trackLimit, trackOffset, ct)
                : Task.FromResult(new List<TrackItem>());
            var pTask = fetchPlaylists
                ? SearchPlaylistsAsync(query, playlistLimit, playlistOffset, ct)
                : Task.FromResult(new List<PlaylistItem>());

            await Task.WhenAll(tTask, pTask);
            tracks = tTask.Result;
            playlists = pTask.Result;
            hasMoreTracks = fetchTracks && tracks.Count >= Math.Max(10, trackLimit - 5);
            hasMorePlaylists = fetchPlaylists && playlists.Count >= Math.Max(4, playlistLimit - 2);
            if (tracks.Count > 0 || playlists.Count > 0)
                sourceLabel = "Spotify";
        }

        // Public music catalog fallback (for non-logged-in users or if Spotify returns empty/restricted)
        bool needPublicTracks = fetchTracks && tracks.Count == 0;
        bool needPublicPlaylists = fetchPlaylists && playlists.Count == 0;
        if (needPublicTracks || needPublicPlaylists)
        {
            var ptTask = needPublicTracks
                ? SearchPublicCatalogTracksAsync(query, trackLimit, trackOffset, ct)
                : Task.FromResult((new List<TrackItem>(), false));
            var ppTask = needPublicPlaylists
                ? SearchPublicCatalogPlaylistsAsync(query, playlistLimit, playlistOffset, ct)
                : Task.FromResult((new List<PlaylistItem>(), false));

            await Task.WhenAll(ptTask, ppTask);
            if (needPublicTracks)
            {
                tracks = ptTask.Result.Item1;
                hasMoreTracks = ptTask.Result.Item2;
            }
            if (needPublicPlaylists)
            {
                playlists = ppTask.Result.Item1;
                hasMorePlaylists = ppTask.Result.Item2;
            }

            if (string.IsNullOrEmpty(sourceLabel) && (tracks.Count > 0 || playlists.Count > 0))
                sourceLabel = "Music Catalog";
            else if (!string.IsNullOrEmpty(sourceLabel) && (needPublicTracks || needPublicPlaylists) && (ptTask.Result.Item1.Count > 0 || ppTask.Result.Item1.Count > 0))
                sourceLabel = "Spotify + Catalog";
        }

        if (trackOffset == 0 && tracks.Count > 1)
            tracks = RankTracksForQuery(tracks, query);
        if (playlistOffset == 0 && playlists.Count > 1)
            playlists = RankPlaylistsForQuery(playlists, query);

        return new SearchPageResult
        {
            Tracks = tracks,
            Playlists = playlists,
            HasMoreTracks = hasMoreTracks,
            HasMorePlaylists = hasMorePlaylists,
            SourceLabel = sourceLabel
        };
    }

    public async Task<List<TrackItem>> GetSearchPlaylistTracksAsync(PlaylistItem playlist, int maxTracks = 200, CancellationToken ct = default)
    {
        if (playlist.Id.StartsWith("dz_pl:", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(playlist.Source, "deezer", StringComparison.OrdinalIgnoreCase))
        {
            return await GetPublicCatalogPlaylistTracksAsync(playlist.Id, maxTracks, ct);
        }

        string spId = playlist.Id;
        if (spId.StartsWith("pub_pl:", StringComparison.OrdinalIgnoreCase))
            spId = spId[7..];

        if (_auth.HasSavedSession)
        {
            var authedTracks = await GetPlaylistTracksAsync(spId, maxTracks, ct);
            if (authedTracks.Count > 0) return authedTracks;
        }

        var (_, embedTracks) = await ScrapePublicEmbedAsync("playlist", spId, ct);
        return embedTracks;
    }

    public async Task<bool> SetTrackLikedAsync(string trackId, bool liked, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trackId) || trackId.StartsWith("yt:", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            string uri = Uri.EscapeDataString($"spotify:track:{trackId}");
            using var resp = await SendAuthedAsync(
                liked ? HttpMethod.Put : HttpMethod.Delete,
                $"https://api.spotify.com/v1/me/library?uris={uri}", ct);
            if (resp != null && resp.IsSuccessStatusCode) return true;
            if (resp != null && resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.BadRequest)
            {
                using var legacyResp = await SendAuthedAsync(
                    liked ? HttpMethod.Put : HttpMethod.Delete,
                    $"https://api.spotify.com/v1/me/tracks?ids={Uri.EscapeDataString(trackId)}", ct);
                return legacyResp != null && legacyResp.IsSuccessStatusCode;
            }
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.SetLike", ex);
            return false;
        }
    }

    public async Task<string> ResolveSpotifyShortLinkAsync(string input, CancellationToken ct = default)
    {
        if (!input.Contains("spotify.link/", StringComparison.OrdinalIgnoreCase) &&
            !input.Contains("spotify.app.link/", StringComparison.OrdinalIgnoreCase))
            return input;
        try
        {
            using var resp = await _http.GetAsync(input.Trim(), HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.RequestMessage?.RequestUri?.AbsoluteUri ?? input;
        }
        catch
        {
            return input;
        }
    }

    public static (string Kind, string Id)? ParseSpotifyUrl(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var match = Regex.Match(
            input,
            @"(?:open\.spotify\.com/(?:embed/|intl-[a-zA-Z0-9-]+/)?(?:user/[^/]+/)?|spotify:)(track|album|playlist)[/:]([A-Za-z0-9]+)",
            RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return (match.Groups[1].Value.ToLowerInvariant(), match.Groups[2].Value);
    }

    public async Task<(string Title, List<TrackItem> Tracks)> ImportSpotifyUrlAsync(string input, CancellationToken ct = default)
    {
        string resolvedUrl = await ResolveSpotifyShortLinkAsync(input, ct);
        var parsedUrl = ParseSpotifyUrl(resolvedUrl);
        if (parsedUrl == null)
            return ("", new List<TrackItem>());

        var (kind, id) = parsedUrl.Value;

        if (_auth.HasSavedSession)
        {
            if (kind == "track")
            {
                using var doc = await GetJsonAsync($"https://api.spotify.com/v1/tracks/{id}", ct);
                if (doc != null)
                {
                    var t = ParseTrack(doc.RootElement);
                    if (t != null) return (t.Title, new List<TrackItem> { t });
                }
            }
            else if (kind == "playlist")
            {
                string plName = "Imported Playlist";
                using (var meta = await GetJsonAsync($"https://api.spotify.com/v1/playlists/{id}?fields=name", ct))
                {
                    if (meta != null && meta.RootElement.TryGetProperty("name", out var np))
                        plName = np.GetString() ?? plName;
                }
                var tracks = await GetPlaylistTracksAsync(id, 1000, ct);
                if (tracks.Count > 0) return (plName, tracks);
            }
            else if (kind == "album")
            {
                using var doc = await GetJsonAsync($"https://api.spotify.com/v1/albums/{id}", ct);
                if (doc != null)
                {
                    var root = doc.RootElement;
                    string albumName = root.TryGetProperty("name", out var an) ? (an.GetString() ?? "Album") : "Album";
                    string thumb = "";
                    if (root.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0 && imgs[0].ValueKind == JsonValueKind.Object)
                        thumb = imgs[0].TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "";

                    var list = new List<TrackItem>();
                    if (root.TryGetProperty("tracks", out var trObj) &&
                        trObj.TryGetProperty("items", out var items) &&
                        items.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tr in items.EnumerateArray())
                        {
                            var parsed = ParseTrack(tr, fallbackAlbum: albumName, fallbackThumb: thumb);
                            if (parsed != null) list.Add(parsed);
                        }
                    }
                    if (list.Count > 0) return (albumName, list);
                }
            }
        }

        return await ScrapePublicEmbedAsync(kind, id, ct);
    }

    private async Task<(string Title, List<TrackItem> Tracks)> ScrapePublicEmbedAsync(string kind, string id, CancellationToken ct)
    {
        var tracks = new List<TrackItem>();
        string title = "Spotify Import";
        try
        {
            string html = await _http.GetStringAsync($"https://open.spotify.com/embed/{kind}/{id}", ct);
            var m = Regex.Match(html, @"<script id=""__NEXT_DATA__""[^>]*>(.*?)</script>", RegexOptions.Singleline);
            if (!m.Success) return (title, tracks);

            using var doc = JsonDocument.Parse(m.Groups[1].Value);
            if (!doc.RootElement.TryGetProperty("props", out var props) ||
                !props.TryGetProperty("pageProps", out var pageProps) ||
                !pageProps.TryGetProperty("state", out var state) ||
                !state.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("entity", out var entity))
                return (title, tracks);

            title = entity.TryGetProperty("name", out var nP) ? (nP.GetString() ?? title) : title;
            string cover = "";
            if (entity.TryGetProperty("coverArt", out var ca) && ca.TryGetProperty("sources", out var srcs) && srcs.GetArrayLength() > 0)
                cover = srcs[0].TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "";
            else if (entity.TryGetProperty("visualIdentity", out var vi) && vi.TryGetProperty("image", out var viImgs) && viImgs.GetArrayLength() > 0)
                cover = viImgs[0].TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "";

            if (kind == "track")
            {
                string artist = "";
                if (entity.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array)
                    artist = string.Join(", ", arts.EnumerateArray().Select(a => a.TryGetProperty("name", out var nm) ? nm.GetString() : "").Where(s => !string.IsNullOrEmpty(s)));
                int dur = entity.TryGetProperty("duration", out var dP) ? dP.GetInt32() : 0;
                tracks.Add(new TrackItem
                {
                    Id = id,
                    Title = title,
                    Artist = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist,
                    Album = title,
                    ThumbnailUrl = cover,
                    SpotifyUrl = $"https://open.spotify.com/track/{id}",
                    DurationMs = dur
                });
            }
            else if (entity.TryGetProperty("trackList", out var tl) && tl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tl.EnumerateArray())
                {
                    string uri = item.TryGetProperty("uri", out var uP) ? (uP.GetString() ?? "") : "";
                    string tid = uri.Contains(':') ? uri.Split(':').Last() : Guid.NewGuid().ToString("N")[..12];
                    string tTitle = (item.TryGetProperty("title", out var tt) ? (tt.GetString() ?? "") : "").Replace('\u00A0', ' ').Trim();
                    string tArtist = (item.TryGetProperty("subtitle", out var ts) ? (ts.GetString() ?? "") : "").Replace('\u00A0', ' ').Trim();
                    int dur = item.TryGetProperty("duration", out var dP) ? dP.GetInt32() : 0;
                    if (string.IsNullOrWhiteSpace(tTitle)) continue;

                    tracks.Add(new TrackItem
                    {
                        Id = tid,
                        Title = tTitle,
                        Artist = string.IsNullOrWhiteSpace(tArtist) ? "Unknown Artist" : tArtist,
                        Album = title,
                        ThumbnailUrl = cover,
                        SpotifyUrl = $"https://open.spotify.com/track/{tid}",
                        DurationMs = dur
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("SpotifyApi.EmbedScrape", ex);
        }
        return (title, tracks);
    }

    private static readonly string[] CuratedSpotifyPlaylistUrls =
    {
        "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", // Today's Top Hits
        "https://open.spotify.com/playlist/37i9dQZEVXbMDoHDwVN2tF", // Global Top 50
        "https://open.spotify.com/playlist/37i9dQZF1DX4WYpdgoIcn6", // Chill Hits
        "https://open.spotify.com/playlist/37i9dQZF1DWUa8ZRTfalHk", // Pop Rising
        "https://open.spotify.com/playlist/37i9dQZF1DWWEcRhUVtL8n", // Indie Pop
        "https://open.spotify.com/playlist/37i9dQZF1DX0XUsuxWHRQd", // RapCaviar
        "https://open.spotify.com/playlist/37i9dQZF1DX4SBhb3fqCJd", // Are & Be
        "https://open.spotify.com/playlist/37i9dQZF1DWWQRwui0ExPn", // Lo-Fi Beats
        "https://open.spotify.com/playlist/37i9dQZF1DX3rxVfibe1L0", // Mood Booster
        "https://open.spotify.com/playlist/37i9dQZF1DXbYM3nMM0oS5"  // Mega Hit Mix
    };

    /// <summary>
    /// Builds a randomized personalized For You feed from real Spotify tracks:
    /// - When logged in: uses Spotify Top Tracks + Recently Played + artist searches
    /// - When logged out: pulls randomized tracks from official public Spotify curated playlists
    /// </summary>
    public async Task<List<TrackItem>> GetSpotifyForYouTracksAsync(
        List<(string Title, string Artist)> seeds,
        int limit = 24,
        CancellationToken ct = default)
    {
        var merged = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(IEnumerable<TrackItem> list)
        {
            foreach (var t in list)
            {
                if (string.IsNullOrWhiteSpace(t.Title)) continue;
                string key = $"{t.Artist.ToLowerInvariant()}|{t.Title.ToLowerInvariant()}";
                if (seen.Add(t.Id) && seen.Add(key))
                    merged.Add(t);
            }
        }

        if (_auth.HasSavedSession)
        {
            try
            {
                using var topDoc = await GetJsonAsync("https://api.spotify.com/v1/me/top/tracks?limit=25&time_range=short_term", ct);
                if (topDoc != null && topDoc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    var topTracks = items.EnumerateArray().Select(el => ParseTrack(el)).Where(t => t != null).Cast<TrackItem>().ToList();
                    AddUnique(topTracks);
                }

                foreach (var (_, artist) in seeds.OrderBy(_ => Random.Shared.Next()).Take(2))
                {
                    if (string.IsNullOrWhiteSpace(artist)) continue;
                    var artistHits = await SearchTracksAsync(artist, 10, ct);
                    AddUnique(artistHits);
                }
            }
            catch (Exception ex) { AppLogger.Log("SpotifyApi.ForYouAuthed", ex); }
        }

        if (merged.Count < limit)
        {
            var chosenUrls = CuratedSpotifyPlaylistUrls.OrderBy(_ => Random.Shared.Next()).Take(3).ToArray();
            var tasks = chosenUrls.Select(u => ImportSpotifyUrlAsync(u, ct)).ToArray();
            var batches = await Task.WhenAll(tasks);
            foreach (var (_, tracks) in batches)
                AddUnique(tracks);
        }

        // Fisher-Yates shuffle
        for (int i = merged.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (merged[i], merged[j]) = (merged[j], merged[i]);
        }

        if (merged.Count > limit) merged.RemoveRange(limit, merged.Count - limit);
        return merged;
    }

    /// <summary>
    /// Smart Liked-Songs-learning For You generator (works logged in OR logged out):
    /// - ~65% personalized from user's Liked Songs, Play History &amp; Saved Playlists
    /// - ~35% fresh Spotify curated playlist discovery
    /// </summary>
    public async Task<List<TrackItem>> GetSmartForYouTracksAsync(
        List<(string Title, string Artist)> likedAndPlayedSeeds,
        AudioResolverService resolver,
        int limit = 24,
        CancellationToken ct = default)
    {
        var merged = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(IEnumerable<TrackItem> list, int cap = int.MaxValue)
        {
            int added = 0;
            foreach (var t in list)
            {
                if (added >= cap) break;
                if (string.IsNullOrWhiteSpace(t.Title)) continue;
                string key = $"{t.Artist.ToLowerInvariant()}|{t.Title.ToLowerInvariant()}";
                if (seen.Add(t.Id) && seen.Add(key))
                {
                    merged.Add(t);
                    added++;
                }
            }
        }

        int personalBudget = likedAndPlayedSeeds.Count > 0 ? (int)Math.Round(limit * 0.65) : 0;

        if (likedAndPlayedSeeds.Count > 0)
        {
            var distinctArtists = likedAndPlayedSeeds
                .Select(s => s.Artist.Split(',')[0].Trim())
                .Where(a => !string.IsNullOrWhiteSpace(a) && !a.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase) && !a.Equals("Saved Audio", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(_ => Random.Shared.Next())
                .Take(4)
                .ToList();

            if (_auth.HasSavedSession)
            {
                try
                {
                    using var topDoc = await GetJsonAsync("https://api.spotify.com/v1/me/top/tracks?limit=20&time_range=short_term", ct);
                    if (topDoc != null && topDoc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        var topTracks = items.EnumerateArray().Select(el => ParseTrack(el)).Where(t => t != null).Cast<TrackItem>().ToList();
                        AddUnique(topTracks, Math.Max(6, personalBudget / 2));
                    }

                    foreach (string artist in distinctArtists.Take(3))
                    {
                        var hits = await SearchTracksAsync(artist, 8, ct);
                        AddUnique(hits, 5);
                    }
                }
                catch (Exception ex) { AppLogger.Log("SpotifyApi.SmartForYouAuthed", ex); }
            }
            else if (distinctArtists.Count > 0)
            {
                var artistTasks = distinctArtists.Take(3)
                    .Select(a => resolver.SearchTracksFallbackAsync($"{a} official audio", 6, ct))
                    .ToArray();
                var artistBatches = await Task.WhenAll(artistTasks);
                foreach (var batch in artistBatches)
                    AddUnique(batch, 5);
            }
        }

        // Fill remaining ~35% (or 100% if no liked/played history yet) with fresh Spotify curated tracks
        int discoveryNeeded = Math.Max(6, limit - merged.Count);
        var chosenUrls = CuratedSpotifyPlaylistUrls.OrderBy(_ => Random.Shared.Next()).Take(2).ToArray();
        var curTasks = chosenUrls.Select(u => ImportSpotifyUrlAsync(u, ct)).ToArray();
        var curBatches = await Task.WhenAll(curTasks);
        foreach (var (_, tracks) in curBatches)
            AddUnique(tracks, discoveryNeeded);

        // Fisher-Yates shuffle
        for (int i = merged.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (merged[i], merged[j]) = (merged[j], merged[i]);
        }

        if (merged.Count > limit) merged.RemoveRange(limit, merged.Count - limit);
        return merged;
    }

    public static bool LooksLikeSpotifyUrl(string input) =>
        !string.IsNullOrWhiteSpace(input) &&
        (input.Contains("open.spotify.com/", StringComparison.OrdinalIgnoreCase) ||
         input.Contains("spotify.link/", StringComparison.OrdinalIgnoreCase) ||
         input.Contains("spotify.app.link/", StringComparison.OrdinalIgnoreCase) ||
         input.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase));

    public static List<TrackItem> ParseExportifyCsv(string csvPath)
    {
        var tracks = new List<TrackItem>();
        if (!File.Exists(csvPath)) return tracks;

        var rows = new List<List<string>>();
        string text = File.ReadAllText(csvPath, Encoding.UTF8);
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else cell.Append(c);
            }
            else
            {
                if (c == '"') inQuotes = true;
                else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
                else if (c == '\r') { }
                else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); if (row.Count > 1 || !string.IsNullOrWhiteSpace(row[0])) rows.Add(row); row = new List<string>(); }
                else cell.Append(c);
            }
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        if (rows.Count < 2) return tracks;

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int FindCol(params string[] names)
        {
            foreach (string n in names)
            {
                int idx = header.FindIndex(h => h == n || h.Contains(n));
                if (idx >= 0) return idx;
            }
            return -1;
        }

        int iUri = FindCol("track uri", "spotify uri", "uri", "track id");
        int iTitle = FindCol("track name", "title", "name");
        int iArtist = FindCol("artist name", "artists", "artist");
        int iAlbum = FindCol("album name", "album");
        int iDur = FindCol("duration (ms)", "duration_ms", "duration");
        int iImg = FindCol("album image url", "image url", "cover");

        if (iTitle < 0) return tracks;

        for (int r = 1; r < rows.Count; r++)
        {
            var cols = rows[r];
            string Get(int idx) => idx >= 0 && idx < cols.Count ? cols[idx].Trim() : "";
            string title = Get(iTitle);
            if (string.IsNullOrWhiteSpace(title)) continue;

            string artist = Get(iArtist);
            if (string.IsNullOrWhiteSpace(artist)) artist = "Unknown Artist";
            artist = artist.Replace(";", ", ");

            string album = Get(iAlbum);
            string uri = Get(iUri);
            string id = "";
            if (!string.IsNullOrWhiteSpace(uri))
            {
                id = uri.Contains(':') ? uri.Split(':').Last() : uri;
            }
            if (string.IsNullOrWhiteSpace(id))
            {
                byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes($"{artist}|{title}"));
                id = "csv_" + Convert.ToHexString(h)[..12];
            }

            int durMs = 0;
            string durStr = Get(iDur);
            if (int.TryParse(durStr, out int parsedDur)) durMs = parsedDur;

            string img = Get(iImg);
            string spUrl = id.StartsWith("csv_") ? "" : $"https://open.spotify.com/track/{id}";

            tracks.Add(new TrackItem
            {
                Id = id,
                Title = title,
                Artist = artist,
                Album = album,
                ThumbnailUrl = img,
                SpotifyUrl = spUrl,
                DurationMs = durMs
            });
        }
        return tracks;
    }

    private static TrackItem? ParseTrack(JsonElement tr, bool isLiked = false, string fallbackAlbum = "", string fallbackThumb = "")
    {
        if (tr.TryGetProperty("is_local", out var locP) && locP.ValueKind == JsonValueKind.True)
            return null;
        if (tr.TryGetProperty("type", out var typeP) && typeP.ValueKind == JsonValueKind.String &&
            !string.Equals(typeP.GetString(), "track", StringComparison.OrdinalIgnoreCase))
            return null;

        string id = tr.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.String ? (idP.GetString() ?? "") : "";
        string title = tr.TryGetProperty("name", out var nameP) && nameP.ValueKind == JsonValueKind.String ? (nameP.GetString() ?? "") : "";
        if (string.IsNullOrWhiteSpace(title)) return null;

        string artist = "Unknown Artist";
        if (tr.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array)
        {
            var names = arts.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.Object)
                .Select(a => a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null)
                .Where(n => !string.IsNullOrWhiteSpace(n));
            string joined = string.Join(", ", names);
            if (!string.IsNullOrWhiteSpace(joined)) artist = joined;
        }

        string album = fallbackAlbum;
        string thumb = fallbackThumb;
        if (tr.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object)
        {
            album = alb.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String ? (an.GetString() ?? album) : album;
            if (alb.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0)
            {
                var chosen = imgs.GetArrayLength() > 1 ? imgs[1] : imgs[0];
                if (chosen.ValueKind == JsonValueKind.Object)
                    thumb = chosen.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? (u.GetString() ?? thumb) : thumb;
            }
        }

        int dur = tr.TryGetProperty("duration_ms", out var dP) && dP.ValueKind == JsonValueKind.Number ? dP.GetInt32() : 0;
        string url = string.IsNullOrWhiteSpace(id) ? "" : $"https://open.spotify.com/track/{id}";
        if (tr.TryGetProperty("external_urls", out var ext) && ext.ValueKind == JsonValueKind.Object &&
            ext.TryGetProperty("spotify", out var spu) && spu.ValueKind == JsonValueKind.String)
            url = spu.GetString() ?? url;

        if (string.IsNullOrWhiteSpace(id))
        {
            byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes($"{artist}|{title}"));
            id = "loc_" + Convert.ToHexString(h)[..12];
        }

        return new TrackItem
        {
            Id = id,
            Title = title,
            Artist = artist,
            Album = album,
            ThumbnailUrl = thumb,
            SpotifyUrl = url,
            DurationMs = dur,
            IsLiked = isLiked
        };
    }
}
