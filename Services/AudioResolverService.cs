using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos.Streams;

namespace SpotLite.Services;

public sealed record ResolvedAudio(Uri StreamUri, string SourceEngine, string VideoId, bool IsLocalFile);

/// <summary>
/// High-speed hybrid ad-free audio resolver:
/// 1) Instant hit from local Downloads or %TEMP%\SpotLiteCache (0ms)
/// 2) Instant stream-first playback via YoutubeExplode (starts in ~300-800ms) while
///    caching to disk in the background with parallel HTTP Range chunks (bypasses YT throttle)
/// 3) Fast fallback to yt-dlp when needed, plus in-flight deduplication &amp; next-2-track prefetch
/// 4) Save / Download tracks directly to user's Music\Spot-Lite folder
/// </summary>
public sealed class AudioResolverService
{
    private const int MaxCachedFiles = 50;
    private readonly YoutubeClient _yt = new();
    private readonly LibraryCacheDb _db;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Task<ResolvedAudio?>> _inFlightResolve = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlightCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (Uri Url, DateTimeOffset ExpiresUtc, string Engine, string VideoId)> _urlMemo = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (Uri Url, DateTimeOffset ExpiresUtc)> _videoUrlMemo = new(StringComparer.OrdinalIgnoreCase);

    public static string CacheDirectory => Path.Combine(Path.GetTempPath(), "SolanifyCache");

    public static string DefaultDownloadDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Solanify");

    public AudioResolverService(LibraryCacheDb db)
    {
        _db = db;
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        Directory.CreateDirectory(CacheDirectory);
    }

    public static string GetSafeCachePath(string trackId)
    {
        string safeId = Regex.Replace(trackId ?? "track", @"[^A-Za-z0-9_\-]", "_");
        return Path.Combine(CacheDirectory, $"{safeId}.m4a");
    }

    public static string GetDownloadFilePath(TrackItem track, string? folder = null)
    {
        string dir = string.IsNullOrWhiteSpace(folder) ? DefaultDownloadDirectory : folder;
        string rawName = $"{track.Artist} - {track.Title}";
        string clean = Regex.Replace(rawName, @"[<>:""/\\|?*\x00-\x1F]", "").Trim();
        if (clean.Length > 110) clean = clean[..110].Trim();
        if (string.IsNullOrWhiteSpace(clean)) clean = "track";
        return Path.Combine(dir, $"{clean}.m4a");
    }

    public static bool IsTrackDownloaded(TrackItem track, string? folder = null)
    {
        try
        {
            string p = GetDownloadFilePath(track, folder);
            return File.Exists(p) && new FileInfo(p).Length > 20 * 1024;
        }
        catch { return false; }
    }

    public (int Files, double SizeMb) GetCacheStats()
    {
        try
        {
            if (!Directory.Exists(CacheDirectory)) return (0, 0);
            var files = new DirectoryInfo(CacheDirectory).GetFiles("*.m4a");
            long bytes = files.Sum(f => f.Length);
            return (files.Length, bytes / (1024.0 * 1024.0));
        }
        catch { return (0, 0); }
    }

    public void ClearDiskCache()
    {
        try
        {
            _urlMemo.Clear();
            _videoUrlMemo.Clear();
            if (!Directory.Exists(CacheDirectory)) return;
            foreach (var f in Directory.GetFiles(CacheDirectory))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch (Exception ex) { AppLogger.Log("AudioResolver.ClearCache", ex); }
    }

    private static readonly string[] NonMusicKeywords =
    {
        "cooking", "recipe", "kitchen", "mukbang", "vlog", "podcast", "interview",
        "tutorial", "how to", "unboxing", "review", "gameplay", "walkthrough",
        "reaction", "asmr eating", "comedy skit", "stand up", "news", "documentary",
        "full album", "1 hour", "2 hours", "3 hours", "10 hours", "nonstop mix", "dj set"
    };

    private static bool LooksLikeMusicVideo(string title, double durationSec)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        if (durationSec > 0 && (durationSec < 55 || durationSec > 660)) return false;
        foreach (string bad in NonMusicKeywords)
        {
            if (title.Contains(bad, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    public async Task<List<string>> GetSearchSuggestionsAsync(string query, CancellationToken ct = default)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2) return list;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2000);
            string url = $"https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&q={Uri.EscapeDataString(query.Trim())}";
            string json = await _http.GetStringAsync(url, timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() >= 2)
            {
                var arr = doc.RootElement[1];
                if (arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? s = item.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
                            if (list.Count >= 6) break;
                        }
                    }
                }
            }
        }
        catch { }
        return list;
    }

    public Task<List<TrackItem>> SearchTracksFallbackAsync(string query, int limit, CancellationToken ct) =>
        SearchTracksFallbackAsync(query, limit, 0, ct);

    public async Task<List<TrackItem>> SearchTracksFallbackAsync(string query, int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        var results = new List<TrackItem>();
        int targetCount = Math.Clamp(limit, 1, 80);
        int skipCount = Math.Max(0, offset);
        int matched = 0;
        try
        {
            int scanned = 0;
            int maxScan = (targetCount + skipCount) * 3;
            await foreach (var video in _yt.Search.GetVideosAsync(query, ct))
            {
                scanned++;
                double durSec = video.Duration?.TotalSeconds ?? 0;
                if (!LooksLikeMusicVideo(video.Title, durSec))
                {
                    if (scanned >= maxScan) break;
                    continue;
                }
                matched++;
                if (matched <= skipCount)
                {
                    if (scanned >= maxScan) break;
                    continue;
                }
                string thumb = video.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url
                    ?? $"https://i.ytimg.com/vi/{video.Id.Value}/hqdefault.jpg";
                results.Add(new TrackItem
                {
                    Id = $"yt:{video.Id.Value}",
                    Title = video.Title,
                    Artist = video.Author.ChannelTitle,
                    Album = "YouTube Audio",
                    ThumbnailUrl = thumb,
                    SpotifyUrl = video.Url,
                    DurationMs = (int)(durSec * 1000),
                    YouTubeVideoId = video.Id.Value
                });
                if (results.Count >= targetCount || scanned >= maxScan) break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.YtExplodeSearch", ex);
        }

        if (results.Count > 0 || skipCount > 0) return results;

        try
        {
            string exe = FindYtDlpExecutable();
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--flat-playlist --dump-json --no-warnings \"ytsearch{limit}:{EscapeArg(query)}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string output = await proc.StandardOutput.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var r = doc.RootElement;
                        string vid = r.TryGetProperty("id", out var idP) ? (idP.GetString() ?? "") : "";
                        string title = r.TryGetProperty("title", out var tP) ? (tP.GetString() ?? "") : "";
                        if (string.IsNullOrWhiteSpace(vid) || string.IsNullOrWhiteSpace(title)) continue;
                        string artist = r.TryGetProperty("uploader", out var uP) ? (uP.GetString() ?? "YouTube") : "YouTube";
                        int durMs = r.TryGetProperty("duration", out var dP) && dP.ValueKind == JsonValueKind.Number
                            ? (int)(dP.GetDouble() * 1000)
                            : 0;
                        string thumb = r.TryGetProperty("thumbnail", out var thP) ? (thP.GetString() ?? "") : $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg";

                        results.Add(new TrackItem
                        {
                            Id = $"yt:{vid}",
                            Title = title,
                            Artist = artist,
                            Album = "YouTube Audio",
                            ThumbnailUrl = thumb,
                            SpotifyUrl = $"https://www.youtube.com/watch?v={vid}",
                            DurationMs = durMs,
                            YouTubeVideoId = vid
                        });
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.YtDlpSearch", ex);
        }

        return results;
    }

    /// <summary>
    /// Resolves audio with instant-start streaming by default (starts playing in ~300-800ms
    /// while caching in parallel chunks in background). Set forceLocalFile=true for disk-only fallback or downloads.
    /// </summary>
    public async Task<ResolvedAudio?> ResolveAudioAsync(
        TrackItem track,
        CancellationToken ct = default,
        bool forceLocalFile = false,
        string? downloadFolder = null)
    {
        Directory.CreateDirectory(CacheDirectory);

        if (!string.IsNullOrWhiteSpace(track.SpotifyUrl) &&
            !track.SpotifyUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(track.SpotifyUrl))
        {
            return new ResolvedAudio(new Uri(track.SpotifyUrl), "Saved", track.YouTubeVideoId ?? "", true);
        }

        string savedPath = GetDownloadFilePath(track, downloadFolder);
        if (File.Exists(savedPath) && IsValidMediaFoundationAudioFile(savedPath))
            return new ResolvedAudio(new Uri(savedPath), "Saved", track.YouTubeVideoId ?? "", true);

        string localPath = GetSafeCachePath(track.Id);
        if (File.Exists(localPath))
        {
            if (IsValidMediaFoundationAudioFile(localPath))
            {
                try { File.SetLastWriteTimeUtc(localPath, DateTime.UtcNow); } catch { }
                return new ResolvedAudio(new Uri(localPath), "Cached", track.YouTubeVideoId ?? "", true);
            }
            // Self-heal poisoned cache file (e.g. WebM/HTML previously saved with .m4a extension)
            try { File.Delete(localPath); } catch { }
        }

        string key = $"{track.Id}:{(forceLocalFile ? "L" : "S")}";
        if (_inFlightResolve.TryGetValue(key, out var existing))
            return await existing;

        var task = ResolveAudioCoreAsync(track, localPath, forceLocalFile, ct);
        _inFlightResolve[key] = task;
        try { return await task; }
        finally { _inFlightResolve.TryRemove(key, out _); }
    }

    public void InvalidateTrackCache(string trackId, bool deleteDiskCache = false)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return;
        _urlMemo.TryRemove(trackId, out _);
        if (deleteDiskCache)
        {
            try
            {
                string p = GetSafeCachePath(trackId);
                if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }
    }

    public static bool IsValidMediaFoundationAudioFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < 20 * 1024) return false;
            Span<byte> hdr = stackalloc byte[16];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int n = fs.Read(hdr);
            return n >= 12 && IsValidMediaFoundationHeader(hdr[..n]);
        }
        catch { return false; }
    }

    private static bool IsValidMediaFoundationHeader(ReadOnlySpan<byte> hdr)
    {
        if (hdr.Length < 8) return false;
        // Reject WebM/EBML (1A 45 DF A3), OGG ("OggS"), HTML ('<'), HLS ("#EXT")
        if (hdr[0] == 0x1A && hdr[1] == 0x45 && hdr[2] == 0xDF && hdr[3] == 0xA3) return false;
        if (hdr[0] == (byte)'O' && hdr[1] == (byte)'g' && hdr[2] == (byte)'g' && hdr[3] == (byte)'S') return false;
        if (hdr[0] == (byte)'<' || (hdr[0] == (byte)'#' && hdr[1] == (byte)'E')) return false;

        // MP4 / M4A container: bytes 4..7 == "ftyp" (or "moov"/"mdat"/"free"/"wide")
        if (hdr[4] == (byte)'f' && hdr[5] == (byte)'t' && hdr[6] == (byte)'y' && hdr[7] == (byte)'p') return true;
        if (hdr[4] == (byte)'m' && hdr[5] == (byte)'o' && hdr[6] == (byte)'o' && hdr[7] == (byte)'v') return true;
        // MP3 ("ID3" or MPEG frame sync) / AAC ADTS
        if (hdr[0] == (byte)'I' && hdr[1] == (byte)'D' && hdr[2] == (byte)'3') return true;
        if (hdr[0] == 0xFF && (hdr[1] & 0xE0) == 0xE0) return true;
        // RIFF/WAV or ASF/WMA
        if (hdr[0] == (byte)'R' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'F') return true;
        return false;
    }

    private static bool IsDirectHttpMediaUrl(Uri uri)
    {
        string s = uri.AbsoluteUri;
        if (s.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("/manifest/hls", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("/manifest/dash", StringComparison.OrdinalIgnoreCase))
            return false;
        return uri.Scheme is "http" or "https";
    }

    public void WarmTrackStreamUrlInBackground(TrackItem track)
    {
        if (track == null || string.IsNullOrWhiteSpace(track.Id)) return;
        if (_urlMemo.TryGetValue(track.Id, out var m) && m.ExpiresUtc > DateTimeOffset.UtcNow) return;
        string localPath = GetSafeCachePath(track.Id);
        if (File.Exists(localPath) && new FileInfo(localPath).Length > 30 * 1024) return;

        _ = Task.Run(async () =>
        {
            try { await ResolveAudioAsync(track, CancellationToken.None, forceLocalFile: false); }
            catch { }
        });
    }

    public void PrefetchInBackground(TrackItem track, string? downloadFolder = null)
    {
        if (track == null || string.IsNullOrWhiteSpace(track.Id)) return;
        string localPath = GetSafeCachePath(track.Id);
        if (File.Exists(localPath) && new FileInfo(localPath).Length > 30 * 1024) return;
        if (IsTrackDownloaded(track, downloadFolder)) return;

        _ = Task.Run(async () =>
        {
            try { await ResolveAudioAsync(track, CancellationToken.None, forceLocalFile: true, downloadFolder: downloadFolder); }
            catch { }
        });
    }

    public async Task<string?> DownloadTrackToFolderAsync(TrackItem track, string? folder = null, CancellationToken ct = default)
    {
        string dir = string.IsNullOrWhiteSpace(folder) ? DefaultDownloadDirectory : folder;
        Directory.CreateDirectory(dir);
        string destPath = GetDownloadFilePath(track, dir);

        if (!File.Exists(destPath) || new FileInfo(destPath).Length <= 30 * 1024)
        {
            string cachedPath = GetSafeCachePath(track.Id);
            if (File.Exists(cachedPath) && new FileInfo(cachedPath).Length > 30 * 1024)
            {
                File.Copy(cachedPath, destPath, overwrite: true);
            }
            else
            {
                var resolved = await ResolveAudioAsync(track, ct, forceLocalFile: true, downloadFolder: dir);
                if (resolved == null || !resolved.StreamUri.IsFile) return null;

                string src = resolved.StreamUri.LocalPath;
                if (!string.Equals(src, destPath, StringComparison.OrdinalIgnoreCase) && File.Exists(src))
                    File.Copy(src, destPath, overwrite: true);
            }
        }

        if (!File.Exists(destPath)) return null;

        await EmbedMetadataAndCoverArtAsync(destPath, track, ct);
        return destPath;
    }

    private async Task EmbedMetadataAndCoverArtAsync(string filePath, TrackItem track, CancellationToken ct)
    {
        try
        {
            byte[]? artBytes = null;
            string mime = "image/jpeg";
            if (!string.IsNullOrWhiteSpace(track.ThumbnailUrl) &&
                track.ThumbnailUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var resp = await _http.GetAsync(track.ThumbnailUrl, ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        artBytes = await resp.Content.ReadAsByteArrayAsync(ct);
                        string? ctHdr = resp.Content.Headers.ContentType?.MediaType;
                        if (!string.IsNullOrWhiteSpace(ctHdr)) mime = ctHdr;
                    }
                }
                catch { }
            }

            using var tfile = TagLib.File.Create(filePath);
            if (!string.IsNullOrWhiteSpace(track.Title)) tfile.Tag.Title = track.Title;
            if (!string.IsNullOrWhiteSpace(track.Artist)) tfile.Tag.Performers = new[] { track.Artist };
            if (!string.IsNullOrWhiteSpace(track.Album)) tfile.Tag.Album = track.Album;
            if (artBytes != null && artBytes.Length > 512)
            {
                tfile.Tag.Pictures = new TagLib.IPicture[]
                {
                    new TagLib.Picture(new TagLib.ByteVector(artBytes))
                    {
                        Type = TagLib.PictureType.FrontCover,
                        MimeType = mime,
                        Description = "Cover"
                    }
                };
            }
            tfile.Save();
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.EmbedMetadata", ex);
        }
    }

    private async Task<ResolvedAudio?> ResolveAudioCoreAsync(
        TrackItem track, string localPath, bool forceLocalFile, CancellationToken ct)
    {
        Uri? verifiedUri = null;
        string engine = "";
        string videoId = track.YouTubeVideoId ?? "";

        if (_urlMemo.TryGetValue(track.Id, out var memo) && memo.ExpiresUtc > DateTimeOffset.UtcNow)
        {
            verifiedUri = memo.Url;
            engine = memo.Engine;
            videoId = memo.VideoId;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(videoId) && track.Id.StartsWith("yt:", StringComparison.OrdinalIgnoreCase))
                videoId = track.Id[3..];
            if (string.IsNullOrWhiteSpace(videoId))
                videoId = _db.GetCachedYouTubeId(track.Id) ?? "";
            if (string.IsNullOrWhiteSpace(videoId))
            {
                videoId = await FindBestYouTubeVideoIdAsync(track, ct) ?? "";
                if (!string.IsNullOrWhiteSpace(videoId))
                {
                    track.YouTubeVideoId = videoId;
                    _db.SaveYouTubeMatch(track.Id, videoId);
                }
            }

            if (!string.IsNullOrWhiteSpace(videoId))
            {
                var candidate = await TryResolveViaYoutubeExplodeAsync(videoId, ct);
                if (candidate != null && await ProbeStreamFastAsync(candidate, ct))
                {
                    verifiedUri = candidate;
                    engine = "Stream";
                }
            }

            if (verifiedUri == null && !string.IsNullOrWhiteSpace(videoId))
            {
                var candidate = await TryResolveViaYtDlpAsync($"https://www.youtube.com/watch?v={videoId}", ct);
                if (candidate != null && await ProbeStreamFastAsync(candidate, ct))
                {
                    verifiedUri = candidate;
                    engine = "yt-dlp";
                }
            }

            // If cached videoId failed (e.g. removed/region-locked), retry fresh search via yt-dlp
            if (verifiedUri == null)
            {
                string searchTarget = $"ytsearch1:{CleanSearchTerm(track.Artist)} - {CleanSearchTerm(track.Title)} official audio";
                var candidate = await TryResolveViaYtDlpAsync(searchTarget, ct);
                if (candidate != null && await ProbeStreamFastAsync(candidate, ct))
                {
                    verifiedUri = candidate;
                    engine = "yt-dlp";
                }
            }

            if (verifiedUri != null)
                _urlMemo[track.Id] = (verifiedUri, DateTimeOffset.UtcNow.AddMinutes(20), engine, videoId);
        }

        if (verifiedUri == null) return null;

        if (!forceLocalFile)
        {
            StartBackgroundCacheDownload(track.Id, verifiedUri, localPath);
            return new ResolvedAudio(verifiedUri, engine, videoId, IsLocalFile: false);
        }

        bool ok = await DownloadToCacheParallelAsync(verifiedUri, localPath, ct);
        if (!ok)
        {
            // Evict potentially expired/403 memoized URL and try one fresh yt-dlp resolve
            _urlMemo.TryRemove(track.Id, out _);
            string retryTarget = !string.IsNullOrWhiteSpace(videoId)
                ? $"https://www.youtube.com/watch?v={videoId}"
                : $"ytsearch1:{CleanSearchTerm(track.Artist)} - {CleanSearchTerm(track.Title)} official audio";
            var fresh = await TryResolveViaYtDlpAsync(retryTarget, ct);
            if (fresh != null && await ProbeStreamFastAsync(fresh, ct))
            {
                ok = await DownloadToCacheParallelAsync(fresh, localPath, ct);
                if (ok) _urlMemo[track.Id] = (fresh, DateTimeOffset.UtcNow.AddMinutes(20), "yt-dlp", videoId);
            }
        }
        if (ok)
        {
            PruneCache();
            return new ResolvedAudio(new Uri(localPath), "Cached", videoId, IsLocalFile: true);
        }
        return null;
    }

    private static string CleanSearchTerm(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return text.Replace('\u00A0', ' ').Replace('\u200B', ' ').Trim();
    }

    private void StartBackgroundCacheDownload(string trackId, Uri uri, string localPath)
    {
        if (!_inFlightCache.TryAdd(trackId, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (File.Exists(localPath) && IsValidMediaFoundationAudioFile(localPath)) return;
                bool ok = await DownloadToCacheParallelAsync(uri, localPath, CancellationToken.None);
                if (ok) PruneCache();
            }
            catch { }
            finally { _inFlightCache.TryRemove(trackId, out _); }
        });
    }

    private async Task<bool> ProbeStreamFastAsync(Uri uri, CancellationToken ct)
    {
        if (!IsDirectHttpMediaUrl(uri)) return false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Range = new RangeHeaderValue(0, 15);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            if (resp.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                return false;

            string? mime = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mime) &&
                (mime.Contains("webm", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("ogg", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("text/", StringComparison.OrdinalIgnoreCase)))
                return false;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
            return IsValidMediaFoundationHeader(bytes);
        }
        catch { return false; }
    }

    private async Task<bool> DownloadToCacheParallelAsync(Uri uri, string finalPath, CancellationToken ct)
    {
        string partPath = $"{finalPath}.{Guid.NewGuid():N}.part";
        try
        {
            long totalLen = -1;
            using (var probeReq = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                probeReq.Headers.Range = new RangeHeaderValue(0, 0);
                using var probeResp = await _http.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!probeResp.IsSuccessStatusCode) return false;
                totalLen = probeResp.Content.Headers.ContentRange?.Length
                        ?? probeResp.Content.Headers.ContentLength
                        ?? -1;
            }

            if (totalLen > 256 * 1024 && totalLen < 80 * 1024 * 1024)
            {
                const int chunks = 4;
                long chunkSize = (totalLen + chunks - 1) / chunks;
                byte[][] buffers = new byte[chunks][];

                var tasks = Enumerable.Range(0, chunks).Select(async idx =>
                {
                    long start = idx * chunkSize;
                    if (start >= totalLen) { buffers[idx] = Array.Empty<byte>(); return; }
                    long end = Math.Min(totalLen - 1, start + chunkSize - 1);
                    using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                    req.Headers.Range = new RangeHeaderValue(start, end);
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                    resp.EnsureSuccessStatusCode();
                    buffers[idx] = await resp.Content.ReadAsByteArrayAsync(ct);
                });

                await Task.WhenAll(tasks);

                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                {
                    foreach (var buf in buffers)
                        if (buf.Length > 0) await fs.WriteAsync(buf, ct);
                }
            }
            else
            {
                using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) return false;
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
                await src.CopyToAsync(dst, ct);
            }

            if (!IsValidMediaFoundationAudioFile(partPath))
            {
                try { File.Delete(partPath); } catch { }
                return false;
            }

            File.Move(partPath, finalPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.Download", ex);
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            return false;
        }
    }

    private static void PruneCache()
    {
        try
        {
            var files = new DirectoryInfo(CacheDirectory)
                .GetFiles("*.m4a")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxCachedFiles)
                .ToList();
            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }

    private async Task<string?> FindBestYouTubeVideoIdAsync(TrackItem track, CancellationToken ct)
    {
        try
        {
            string query = $"{CleanSearchTerm(track.Artist)} - {CleanSearchTerm(track.Title)} official audio";
            double targetSec = track.DurationMs / 1000.0;
            bool wantRemix = track.Title.Contains("remix", StringComparison.OrdinalIgnoreCase);
            bool wantLive = track.Title.Contains("live", StringComparison.OrdinalIgnoreCase);

            var candidates = new List<(string Id, string Title, double DurSec)>();
            await foreach (var v in _yt.Search.GetVideosAsync(query, ct))
            {
                double dur = v.Duration?.TotalSeconds ?? 0;
                candidates.Add((v.Id.Value, v.Title, dur));

                // Fast-path: if the very first hit is a clean duration match, return immediately!
                if (candidates.Count == 1 && targetSec > 5 && Math.Abs(dur - targetSec) <= 4.0 &&
                    (wantRemix || !v.Title.Contains("remix", StringComparison.OrdinalIgnoreCase)) &&
                    (wantLive || !v.Title.Contains("live", StringComparison.OrdinalIgnoreCase)) &&
                    !v.Title.Contains("slowed", StringComparison.OrdinalIgnoreCase))
                {
                    return v.Id.Value;
                }

                if (candidates.Count >= 4) break;
            }
            if (candidates.Count == 0) return null;

            if (targetSec <= 5) return candidates[0].Id;

            string bestId = candidates[0].Id;
            double bestScore = double.MaxValue;

            foreach (var c in candidates)
            {
                double diff = Math.Abs(c.DurSec - targetSec);
                double penalty = 0;
                if (!wantRemix && c.Title.Contains("remix", StringComparison.OrdinalIgnoreCase)) penalty += 25;
                if (!wantLive && c.Title.Contains("live", StringComparison.OrdinalIgnoreCase)) penalty += 20;
                if (c.Title.Contains("slowed", StringComparison.OrdinalIgnoreCase) && !track.Title.Contains("slowed", StringComparison.OrdinalIgnoreCase)) penalty += 30;
                if (c.Title.Contains("official audio", StringComparison.OrdinalIgnoreCase) || c.Title.Contains("topic", StringComparison.OrdinalIgnoreCase)) penalty -= 4;

                double score = diff + penalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestId = c.Id;
                }
            }
            return bestId;
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.SearchMatch", ex);
            return null;
        }
    }

    public async Task<Uri?> ResolveVideoStreamAsync(string videoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoId)) return null;
        if (_videoUrlMemo.TryGetValue(videoId, out var memo) && memo.ExpiresUtc > DateTimeOffset.UtcNow)
            return memo.Url;

        try
        {
            var manifest = await _yt.Videos.Streams.GetManifestAsync(videoId, ct);

            var muxed = manifest.GetMuxedStreams()
                .Where(s => s.Container == Container.Mp4 && s.VideoQuality.MaxHeight <= 720)
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .FirstOrDefault();

            if (muxed != null)
            {
                var uri = new Uri(muxed.Url);
                _videoUrlMemo[videoId] = (uri, DateTimeOffset.UtcNow.AddMinutes(20));
                return uri;
            }

            var videoOnly = manifest.GetVideoOnlyStreams()
                .Where(s => s.Container == Container.Mp4
                    && s.VideoQuality.MaxHeight <= 720
                    && s.VideoCodec.StartsWith("avc", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .FirstOrDefault();

            if (videoOnly != null)
            {
                var uri = new Uri(videoOnly.Url);
                _videoUrlMemo[videoId] = (uri, DateTimeOffset.UtcNow.AddMinutes(20));
                return uri;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.VideoStream", ex);
        }
        return null;
    }

    private async Task<Uri?> TryResolveViaYoutubeExplodeAsync(string videoId, CancellationToken ct)
    {
        try
        {
            var manifest = await _yt.Videos.Streams.GetManifestAsync(videoId, ct);

            var mp4Audio = manifest.GetAudioOnlyStreams()
                .Where(s => s.Container == Container.Mp4)
                .OrderByDescending(s => s.Bitrate)
                .FirstOrDefault();

            if (mp4Audio != null) return new Uri(mp4Audio.Url);

            var muxed = manifest.GetMuxedStreams()
                .Where(s => s.Container == Container.Mp4)
                .OrderByDescending(s => s.Bitrate)
                .FirstOrDefault();

            return muxed != null ? new Uri(muxed.Url) : null;
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.YoutubeExplode", ex);
            return null;
        }
    }

    private static async Task<Uri?> TryResolveViaYtDlpAsync(string target, CancellationToken ct)
    {
        try
        {
            string exe = FindYtDlpExecutable();
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                // Strictly pick direct HTTP MP4/M4A/AAC streams (never WebM/Opus or HLS .m3u8 which fail MediaFoundation 0xC00D36C4)
                Arguments = $"--no-playlist --no-warnings -f \"bestaudio[ext=m4a][protocol^=http][protocol!*=m3u8]/bestaudio[acodec^=mp4a][protocol^=http][protocol!*=m3u8]/best[ext=mp4][protocol^=http][protocol!*=m3u8]/bestaudio[ext=mp4]\" -g \"{EscapeArg(target)}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            string output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            string? url = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase));

            return !string.IsNullOrWhiteSpace(url) ? new Uri(url.Trim()) : null;
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.YtDlpFallback", ex);
            return null;
        }
    }

    private static string FindYtDlpExecutable()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe");
        if (File.Exists(local)) return local;

        string miniconda = @"C:\Users\Admin\miniconda3\Scripts\yt-dlp.exe";
        if (File.Exists(miniconda)) return miniconda;

        string localPy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python");
        if (Directory.Exists(localPy))
        {
            var found = Directory.GetFiles(localPy, "yt-dlp.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (!string.IsNullOrEmpty(found)) return found;
        }

        return "yt-dlp";
    }

    private static string EscapeArg(string s) => s.Replace("\"", "\\\"");

    private static readonly string[] CuratedForYouQueries =
    {
        "dreamy indie pop hits",
        "late night r&b chill",
        "synthwave aesthetic night drive",
        "bedroom pop upbeat",
        "chill house electronic mix",
        "alternative pop trending",
        "lofi hip hop chill beats",
        "melodic trap wave",
        "k-rnb smooth vibes",
        "indie rock feel good"
    };

    public async Task<List<TrackItem>> SearchRelatedTracksAsync(TrackItem seed, int limit = 16, CancellationToken ct = default)
    {
        var results = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(seed.Id)) seen.Add(seed.Id);

        string[] queries =
        {
            $"{seed.Artist} radio mix",
            $"songs like {seed.Title} {seed.Artist}"
        };

        foreach (string q in queries)
        {
            var found = await SearchTracksFallbackAsync(q, Math.Max(8, limit), ct);
            foreach (var t in found)
            {
                string key = $"{t.Artist.ToLowerInvariant()}|{t.Title.ToLowerInvariant()}";
                if (seen.Add(t.Id) && seen.Add(key))
                {
                    results.Add(t);
                    if (results.Count >= limit) break;
                }
            }
            if (results.Count >= limit) break;
        }

        ShuffleInPlace(results);
        return results;
    }

    public async Task<List<TrackItem>> GenerateForYouTracksAsync(
        List<(string Title, string Artist)> seeds,
        int limit = 20,
        CancellationToken ct = default)
    {
        var queries = new List<string>();
        if (seeds.Count > 0)
        {
            var shuffledSeeds = seeds.OrderBy(_ => Random.Shared.Next()).Take(2).ToList();
            foreach (var (title, artist) in shuffledSeeds)
                queries.Add($"{artist} {title} mix");
        }

        int extraNeeded = Math.Max(1, 3 - queries.Count);
        foreach (string q in CuratedForYouQueries.OrderBy(_ => Random.Shared.Next()).Take(extraNeeded))
            queries.Add(q);

        var tasks = queries.Select(q => SearchTracksFallbackAsync(q, 10, ct)).ToArray();
        var batches = await Task.WhenAll(tasks);

        var merged = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in batches)
        {
            foreach (var t in batch)
            {
                string key = $"{t.Artist.ToLowerInvariant()}|{t.Title.ToLowerInvariant()}";
                if (seen.Add(t.Id) && seen.Add(key))
                    merged.Add(t);
            }
        }

        ShuffleInPlace(merged);
        if (merged.Count > limit) merged.RemoveRange(limit, merged.Count - limit);
        return merged;
    }

    private static void ShuffleInPlace<T>(IList<T> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}
