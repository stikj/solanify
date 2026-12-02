using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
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
    private readonly ConcurrentDictionary<string, (Uri Url, DateTimeOffset ExpiresUtc, string Engine, string VideoId, bool NeedsDashFix)> _urlMemo = new(StringComparer.OrdinalIgnoreCase);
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

    public static string GetSafeMp3CachePath(string trackId)
    {
        string safeId = Regex.Replace(trackId ?? "track", @"[^A-Za-z0-9_\-]", "_");
        return Path.Combine(CacheDirectory, $"{safeId}.mp3");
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
            var files = new DirectoryInfo(CacheDirectory).GetFiles("*.m4a")
                .Concat(new DirectoryInfo(CacheDirectory).GetFiles("*.mp3"))
                .ToArray();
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
            string output = await RunYtDlpCaptureStdoutAsync(
                new[] { "--flat-playlist", "--dump-json", "--no-warnings", $"ytsearch{limit}:{query}" },
                TimeSpan.FromSeconds(12), ct);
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
                PatchDashEditListInPlace(localPath);
                try { File.SetLastWriteTimeUtc(localPath, DateTime.UtcNow); } catch { }
                return new ResolvedAudio(new Uri(localPath), "Cached", track.YouTubeVideoId ?? "", true);
            }
            // Self-heal poisoned cache file (e.g. WebM/HTML previously saved with .m4a extension)
            try { File.Delete(localPath); } catch { }
        }

        string mp3Path = GetSafeMp3CachePath(track.Id);
        if (File.Exists(mp3Path))
        {
            if (IsValidMediaFoundationAudioFile(mp3Path))
            {
                try { File.SetLastWriteTimeUtc(mp3Path, DateTime.UtcNow); } catch { }
                return new ResolvedAudio(new Uri(mp3Path), "Preview", track.YouTubeVideoId ?? "", true);
            }
            try { File.Delete(mp3Path); } catch { }
        }

        if (!ct.CanBeCanceled)
        {
            string key = $"{track.Id}:{(forceLocalFile ? "L" : "S")}";
            if (_inFlightResolve.TryGetValue(key, out var existing))
                return await existing;

            var sharedTask = ResolveAudioCoreAsync(track, localPath, mp3Path, forceLocalFile, ct);
            _inFlightResolve[key] = sharedTask;
            try { return await sharedTask; }
            finally { _inFlightResolve.TryRemove(key, out _); }
        }

        return await ResolveAudioCoreAsync(track, localPath, mp3Path, forceLocalFile, ct);
    }

    public void InvalidateTrackCache(string trackId, bool deleteDiskCache = false)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return;
        _urlMemo.TryRemove(trackId, out _);
        if (deleteDiskCache)
        {
            _db.DeleteYouTubeMatch(trackId);
            try
            {
                string p = GetSafeCachePath(trackId);
                if (File.Exists(p)) File.Delete(p);
                string mp3 = GetSafeMp3CachePath(trackId);
                if (File.Exists(mp3)) File.Delete(mp3);
            }
            catch { }
        }
    }

    public static bool PatchDashEditListInPlace(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            int maxRead = (int)Math.Min(8192, fs.Length);
            if (maxRead < 64) return false;
            byte[] buf = new byte[maxRead];
            int n = fs.Read(buf, 0, maxRead);
            if (n < 64) return false;

            // Must be an MP4 ('ftyp' at bytes 4..7)
            if (buf[4] != (byte)'f' || buf[5] != (byte)'t' || buf[6] != (byte)'y' || buf[7] != (byte)'p')
                return false;

            int moovIdx = -1;
            for (int i = 8; i <= n - 8; i++)
            {
                if (buf[i] == (byte)'m' && buf[i + 1] == (byte)'o' && buf[i + 2] == (byte)'o' && buf[i + 3] == (byte)'v' && i >= 4)
                {
                    moovIdx = i - 4;
                    break;
                }
            }
            if (moovIdx < 0) return false;

            uint moovSize = ((uint)buf[moovIdx] << 24) | ((uint)buf[moovIdx + 1] << 16) | ((uint)buf[moovIdx + 2] << 8) | buf[moovIdx + 3];
            int moovEnd = moovSize >= 16 && moovIdx + (long)moovSize <= n
                ? moovIdx + (int)moovSize
                : n;

            bool patched = false;
            for (int i = moovIdx + 8; i <= moovEnd - 8; i++)
            {
                if (buf[i] == 0x65 && buf[i + 1] == 0x64 && buf[i + 2] == 0x74 && buf[i + 3] == 0x73) // "edts"
                {
                    uint boxSize = ((uint)buf[i - 4] << 24) | ((uint)buf[i - 3] << 16) | ((uint)buf[i - 2] << 8) | buf[i - 1];
                    if (boxSize >= 16 && boxSize <= 512)
                    {
                        buf[i] = 0x66;     // 'f'
                        buf[i + 1] = 0x72; // 'r'
                        buf[i + 2] = 0x65; // 'e'
                        buf[i + 3] = 0x65; // 'e'
                        patched = true;
                    }
                }
            }

            if (patched)
            {
                fs.Position = 0;
                fs.Write(buf, 0, n);
                fs.Flush();
            }
            return patched;
        }
        catch { return false; }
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

    private static bool IsExplicitlyUnsupportedHeader(ReadOnlySpan<byte> hdr)
    {
        if (hdr.Length < 4) return false;
        // Reject WebM/EBML (1A 45 DF A3), OGG ("OggS"), HTML ('<'), HLS ("#EXT"), JSON ('{')
        if (hdr[0] == 0x1A && hdr[1] == 0x45 && hdr[2] == 0xDF && hdr[3] == 0xA3) return true;
        if (hdr[0] == (byte)'O' && hdr[1] == (byte)'g' && hdr[2] == (byte)'g' && hdr[3] == (byte)'S') return true;
        if (hdr[0] == (byte)'<' || hdr[0] == (byte)'{') return true;
        if (hdr[0] == (byte)'#' && hdr[1] == (byte)'E' && hdr[2] == (byte)'X' && hdr[3] == (byte)'T') return true;
        return false;
    }

    private static bool IsValidMediaFoundationHeader(ReadOnlySpan<byte> hdr)
    {
        if (hdr.Length < 8) return false;
        if (IsExplicitlyUnsupportedHeader(hdr)) return false;

        // MP4 / M4A ISO-BMFF container boxes at bytes 4..7
        if (hdr[4] == (byte)'f' && hdr[5] == (byte)'t' && hdr[6] == (byte)'y' && hdr[7] == (byte)'p') return true;
        if (hdr[4] == (byte)'s' && hdr[5] == (byte)'t' && hdr[6] == (byte)'y' && hdr[7] == (byte)'p') return true;
        if (hdr[4] == (byte)'s' && hdr[5] == (byte)'i' && hdr[6] == (byte)'d' && hdr[7] == (byte)'x') return true;
        if (hdr[4] == (byte)'m' && hdr[5] == (byte)'o' && hdr[6] == (byte)'o' && hdr[7] == (byte)'v') return true;
        if (hdr[4] == (byte)'m' && hdr[5] == (byte)'o' && hdr[6] == (byte)'o' && hdr[7] == (byte)'f') return true;
        if (hdr[4] == (byte)'m' && hdr[5] == (byte)'d' && hdr[6] == (byte)'a' && hdr[7] == (byte)'t') return true;
        if (hdr[4] == (byte)'f' && hdr[5] == (byte)'r' && hdr[6] == (byte)'e' && hdr[7] == (byte)'e') return true;
        if (hdr[4] == (byte)'w' && hdr[5] == (byte)'i' && hdr[6] == (byte)'d' && hdr[7] == (byte)'e') return true;

        // MP3 ("ID3" or MPEG frame sync) / AAC ADTS
        if (hdr[0] == (byte)'I' && hdr[1] == (byte)'D' && hdr[2] == (byte)'3') return true;
        if (hdr[0] == 0xFF && (hdr[1] & 0xE0) == 0xE0) return true;
        // RIFF/WAV
        if (hdr[0] == (byte)'R' && hdr[1] == (byte)'I' && hdr[2] == (byte)'F' && hdr[3] == (byte)'F') return true;
        // ASF/WMA (30 26 B2 75)
        if (hdr[0] == 0x30 && hdr[1] == 0x26 && hdr[2] == 0xB2 && hdr[3] == 0x75) return true;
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
        TrackItem track, string localPath, string mp3Path, bool forceLocalFile, CancellationToken ct)
    {
        Uri? verifiedUri = null;
        string engine = "";
        string videoId = track.YouTubeVideoId ?? "";
        bool needsDashFix = false;

        if (_urlMemo.TryGetValue(track.Id, out var memo) && memo.ExpiresUtc > DateTimeOffset.UtcNow)
        {
            verifiedUri = memo.Url;
            engine = memo.Engine;
            videoId = memo.VideoId;
            needsDashFix = memo.NeedsDashFix;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(videoId) && track.Id.StartsWith("yt:", StringComparison.OrdinalIgnoreCase))
                videoId = track.Id[3..];
            if (string.IsNullOrWhiteSpace(videoId))
                videoId = _db.GetCachedYouTubeId(track.Id) ?? "";
            if (string.IsNullOrWhiteSpace(videoId))
            {
                if (ct.IsCancellationRequested) return null;
                videoId = await FindBestYouTubeVideoIdAsync(track, ct) ?? "";
                if (!string.IsNullOrWhiteSpace(videoId))
                {
                    track.YouTubeVideoId = videoId;
                    _db.SaveYouTubeMatch(track.Id, videoId);
                }
            }

            if (!string.IsNullOrWhiteSpace(videoId))
            {
                if (ct.IsCancellationRequested) return null;
                var candidate = await TryResolveViaYoutubeExplodeAsync(videoId, ct);
                if (candidate != null)
                {
                    var (probeOk, dashEdts) = await ProbeStreamFastAsync(candidate, ct);
                    if (probeOk)
                    {
                        verifiedUri = candidate;
                        engine = "Stream";
                        needsDashFix = dashEdts;
                    }
                }
            }

            if (verifiedUri == null && !string.IsNullOrWhiteSpace(videoId))
            {
                if (ct.IsCancellationRequested) return null;
                var candidate = await TryResolveViaYtDlpAsync($"https://www.youtube.com/watch?v={videoId}", ct);
                if (candidate != null)
                {
                    var (probeOk, dashEdts) = await ProbeStreamFastAsync(candidate, ct);
                    if (probeOk)
                    {
                        verifiedUri = candidate;
                        engine = "yt-dlp";
                        needsDashFix = dashEdts;
                    }
                }
            }

            // Fallback to SoundCloud (works for indie/lo-fi/remixes + HLS-only uploads) whenever YouTube didn't resolve
            if (verifiedUri == null)
            {
                if (ct.IsCancellationRequested) return null;
                var (scUri, downloadedLocal) = await TryResolveOrDownloadSoundCloudMatchedAsync(track, localPath, ct);
                if (downloadedLocal && scUri != null)
                {
                    PruneCache();
                    return new ResolvedAudio(scUri, "SoundCloud", videoId, IsLocalFile: true);
                }
                if (scUri != null)
                {
                    var (probeOk, dashEdts) = await ProbeStreamFastAsync(scUri, ct);
                    if (probeOk)
                    {
                        verifiedUri = scUri;
                        engine = "SoundCloud";
                        needsDashFix = dashEdts;
                    }
                }
            }

            // Last resort for Spotify-exclusive tracks (no YouTube or SoundCloud upload anywhere): 30s Spotify Embed preview
            if (verifiedUri == null)
            {
                if (ct.IsCancellationRequested) return null;
                var previewUri = await GetSpotifyEmbedPreviewUrlAsync(track, ct);
                if (previewUri != null)
                {
                    var (probeOk, _) = await ProbeStreamFastAsync(previewUri, ct);
                    if (probeOk)
                    {
                        verifiedUri = previewUri;
                        engine = "Preview";
                        needsDashFix = false;
                    }
                }
            }

            if (verifiedUri != null)
                _urlMemo[track.Id] = (verifiedUri, DateTimeOffset.UtcNow.AddMinutes(20), engine, videoId, needsDashFix);
        }

        if (verifiedUri == null || ct.IsCancellationRequested) return null;

        string targetDiskPath = engine == "Preview" || verifiedUri.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
            ? mp3Path
            : localPath;

        if (!forceLocalFile && !needsDashFix)
        {
            StartBackgroundCacheDownload(track.Id, verifiedUri, targetDiskPath);
            return new ResolvedAudio(verifiedUri, engine, videoId, IsLocalFile: false);
        }

        bool ok = await DownloadToCacheParallelAsync(verifiedUri, targetDiskPath, ct);
        if (!ok && !ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(videoId) && engine != "Preview")
        {
            _urlMemo.TryRemove(track.Id, out _);
            var fresh = await TryResolveViaYtDlpAsync($"https://www.youtube.com/watch?v={videoId}", ct);
            if (fresh != null)
            {
                var (probeOk, dashEdts) = await ProbeStreamFastAsync(fresh, ct);
                if (probeOk)
                {
                    ok = await DownloadToCacheParallelAsync(fresh, localPath, ct);
                    if (ok)
                    {
                        _urlMemo[track.Id] = (fresh, DateTimeOffset.UtcNow.AddMinutes(20), "yt-dlp", videoId, dashEdts);
                        targetDiskPath = localPath;
                    }
                }
            }
        }
        if (!ok && !ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(videoId) && engine != "Preview")
        {
            ok = await TryDownloadViaYoutubeExplodeAsync(videoId, localPath, ct);
            if (ok) targetDiskPath = localPath;
        }
        if (ok)
        {
            PruneCache();
            return new ResolvedAudio(new Uri(targetDiskPath), engine == "Preview" ? "Preview" : "Cached", videoId, IsLocalFile: true);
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

    private async Task<(bool Ok, bool NeedsDashFix)> ProbeStreamFastAsync(Uri uri, CancellationToken ct)
    {
        if (!IsDirectHttpMediaUrl(uri)) return (false, false);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Range = new RangeHeaderValue(0, 8191);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            if (resp.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                return (false, false);

            string? mime = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mime) &&
                (mime.Contains("webm", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("ogg", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("text/", StringComparison.OrdinalIgnoreCase) ||
                 mime.Contains("json", StringComparison.OrdinalIgnoreCase)))
                return (false, false);

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
            if (bytes.Length == 0 || IsExplicitlyUnsupportedHeader(bytes)) return (false, false);

            bool hasEdts = false;
            bool isMp4 = bytes.Length >= 8 && bytes[4] == (byte)'f' && bytes[5] == (byte)'t' && bytes[6] == (byte)'y' && bytes[7] == (byte)'p';
            if (isMp4)
            {
                for (int i = 8; i <= bytes.Length - 4; i++)
                {
                    if (bytes[i] == 0x65 && bytes[i + 1] == 0x64 && bytes[i + 2] == 0x74 && bytes[i + 3] == 0x73) // "edts"
                    {
                        hasEdts = true;
                        break;
                    }
                }
            }
            return (true, hasEdts);
        }
        catch { return (false, false); }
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

            PatchDashEditListInPlace(partPath);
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
            var dir = new DirectoryInfo(CacheDirectory);
            var files = dir.GetFiles("*.m4a").Concat(dir.GetFiles("*.mp3"))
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

    private static readonly HashSet<string> MatchStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "you", "feat", "official", "audio", "video", "music", "version", "remastered", "edit", "with"
    };

    private static string RemoveDiacritics(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string formD = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static string StripDecorativeSymbols(string? text)
    {
        string cleaned = CleanSearchTerm(text);
        if (string.IsNullOrWhiteSpace(cleaned)) return "";
        var sb = new StringBuilder(cleaned.Length);
        foreach (char c in cleaned)
        {
            if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) || c == '\'' || c == '’' || c == '-')
                sb.Append(c);
            else
                sb.Append(' ');
        }
        return Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
    }

    private static List<string> GetAllArtists(string? artist)
    {
        string cleaned = CleanSearchTerm(artist);
        if (string.IsNullOrWhiteSpace(cleaned)) return new List<string>();
        string[] seps = { ",", ";", " feat. ", " ft. ", " feat ", " ft ", " & ", " x " };
        return cleaned.Split(seps, StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.Trim())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string GetPrimaryArtist(string? artist)
    {
        var all = GetAllArtists(artist);
        return all.Count > 0 ? all[0] : CleanSearchTerm(artist);
    }

    private static string StripTitleNoise(string? title)
    {
        string cleaned = CleanSearchTerm(title);
        if (string.IsNullOrWhiteSpace(cleaned)) return "";
        // Remove noise tags like (Official Audio), [Official Video], (feat. X), - Remastered, [Explicit], - Radio Edit
        // while keeping variation keywords (remix, live, acoustic, slowed, sped up, instrumental, nightcore)
        string s = Regex.Replace(cleaned, @"\s*[\(\[]\s*(?:feat\.?|ft\.?|with|official[^\]\)]*|explicit|remaster(?:ed)?[^\]\)]*|radio edit|album version)[^\]\)]*[\)\]]", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s*-\s*(?:remaster(?:ed)?(?:\s*\d+)?|radio edit|explicit|single version|album version).*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(s) ? cleaned : s;
    }

    private static string NormalizeMatchText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string folded = RemoveDiacritics(s).ToLowerInvariant();
        var sb = new StringBuilder(folded.Length);
        foreach (char c in folded)
        {
            if (char.IsLetterOrDigit(c) || c == ' ') sb.Append(c);
            else if (c == '\'' || c == '’') { }
            else sb.Append(' ');
        }
        return Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
    }

    private static bool IsCandidateRelevant(
        string videoTitle, string channelTitle, string trackTitle, string trackArtist, double videoDurSec, double targetSec)
    {
        string vTitleNorm = NormalizeMatchText(videoTitle);
        string vChanNorm = NormalizeMatchText(channelTitle);
        if (string.IsNullOrWhiteSpace(vTitleNorm)) return false;

        string tTitleNorm = NormalizeMatchText(StripTitleNoise(trackTitle));
        string combinedMeta = $"{vTitleNorm} {vChanNorm}";
        var allArtists = GetAllArtists(trackArtist);

        bool artistOk = false;
        foreach (string art in allArtists)
        {
            string aNorm = NormalizeMatchText(art);
            if (string.IsNullOrWhiteSpace(aNorm)) continue;
            var words = aNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToArray();
            if (words.Length == 0) words = aNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 0 && words.Any(w => combinedMeta.Contains(w, StringComparison.Ordinal)))
            {
                artistOk = true;
                break;
            }
        }

        // Handle symbol-only titles (e.g. "♡", "///", "???") using artist + duration match
        if (string.IsNullOrWhiteSpace(tTitleNorm))
            return artistOk && (targetSec <= 5 || (videoDurSec > 0 && Math.Abs(videoDurSec - targetSec) <= 8.0));

        string vTitleCompact = vTitleNorm.Replace(" ", "");
        string tTitleCompact = tTitleNorm.Replace(" ", "");

        var titleWords = tTitleNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && !MatchStopWords.Contains(w))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (titleWords.Length == 0)
            titleWords = tTitleNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        int titleHits = titleWords.Count(w => vTitleNorm.Contains(w, StringComparison.Ordinal));
        int minTitleHits = Math.Max(1, (titleWords.Length + 1) / 2);
        bool titleOk = vTitleNorm.Contains(tTitleNorm, StringComparison.Ordinal) ||
                       (tTitleCompact.Length >= 4 && vTitleCompact.Contains(tTitleCompact, StringComparison.Ordinal)) ||
                       titleHits >= minTitleHits;
        if (!titleOk) return false;

        bool isTopicOrOfficial = vChanNorm.Contains("topic", StringComparison.Ordinal) || vChanNorm.Contains("vevo", StringComparison.Ordinal);
        bool durationClose = targetSec > 10 && videoDurSec > 10 && Math.Abs(videoDurSec - targetSec) <= 8.0;

        return artistOk || isTopicOrOfficial || durationClose;
    }

    private async Task<string?> FindBestYouTubeVideoIdAsync(TrackItem track, CancellationToken ct)
    {
        try
        {
            var allArtists = GetAllArtists(track.Artist);
            string primaryRaw = allArtists.Count > 0 ? allArtists[0] : CleanSearchTerm(track.Artist);
            string primaryArtist = StripDecorativeSymbols(primaryRaw);
            if (string.IsNullOrWhiteSpace(primaryArtist)) primaryArtist = primaryRaw;

            string rawTitle = CleanSearchTerm(track.Title);
            string strippedNoiseTitle = StripTitleNoise(track.Title);
            string cleanTitle = StripDecorativeSymbols(strippedNoiseTitle);
            if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = strippedNoiseTitle;

            string fullArtist = StripDecorativeSymbols(CleanSearchTerm(track.Artist));
            string cleanFullTitle = StripDecorativeSymbols(rawTitle);
            if (string.IsNullOrWhiteSpace(cleanFullTitle)) cleanFullTitle = rawTitle;

            double targetSec = track.DurationMs / 1000.0;
            double minDur = (targetSec > 0 && targetSec < 40) ? Math.Max(5, targetSec - 15) : 30;

            bool wantRemix = rawTitle.Contains("remix", StringComparison.OrdinalIgnoreCase);
            bool wantLive = rawTitle.Contains("live", StringComparison.OrdinalIgnoreCase);
            bool wantSlowed = rawTitle.Contains("slowed", StringComparison.OrdinalIgnoreCase);
            bool wantSped = rawTitle.Contains("sped up", StringComparison.OrdinalIgnoreCase);
            bool wantAcoustic = rawTitle.Contains("acoustic", StringComparison.OrdinalIgnoreCase);
            bool wantCover = rawTitle.Contains("cover", StringComparison.OrdinalIgnoreCase);
            bool wantKaraoke = rawTitle.Contains("karaoke", StringComparison.OrdinalIgnoreCase);

            var queries = new List<(string Query, int Limit)>
            {
                ($"{primaryArtist} {cleanTitle}".Trim(), 6)
            };
            string q2 = $"{fullArtist} {cleanFullTitle}".Trim();
            if (!string.IsNullOrWhiteSpace(q2) && !queries.Any(x => x.Query.Equals(q2, StringComparison.OrdinalIgnoreCase)))
                queries.Add((q2, 5));
            if (allArtists.Count > 1)
            {
                string secArtist = StripDecorativeSymbols(allArtists[1]);
                if (!string.IsNullOrWhiteSpace(secArtist))
                {
                    string q3 = $"{secArtist} {cleanTitle}".Trim();
                    if (!queries.Any(x => x.Query.Equals(q3, StringComparison.OrdinalIgnoreCase)))
                        queries.Add((q3, 5));
                }
            }

            var relevant = new List<(string Id, string Title, string Channel, double DurSec)>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (query, scanLimit) in queries)
            {
                if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(query)) break;
                int scanned = 0;
                await foreach (var v in _yt.Search.GetVideosAsync(query, ct))
                {
                    scanned++;
                    double dur = v.Duration?.TotalSeconds ?? 0;
                    if (dur > 0 && (dur < minDur || dur > 900))
                    {
                        if (scanned >= scanLimit) break;
                        continue;
                    }
                    string chan = v.Author.ChannelTitle ?? "";
                    if (IsCandidateRelevant(v.Title, chan, track.Title, track.Artist, dur, targetSec) && seenIds.Add(v.Id.Value))
                    {
                        relevant.Add((v.Id.Value, v.Title, chan, dur));
                        if (relevant.Count == 1 && targetSec > 5 && Math.Abs(dur - targetSec) <= 4.0 &&
                            (wantRemix || !v.Title.Contains("remix", StringComparison.OrdinalIgnoreCase)) &&
                            (wantLive || !v.Title.Contains("live", StringComparison.OrdinalIgnoreCase)) &&
                            (wantSlowed || !v.Title.Contains("slowed", StringComparison.OrdinalIgnoreCase)) &&
                            (wantSped || !v.Title.Contains("sped up", StringComparison.OrdinalIgnoreCase)))
                        {
                            return v.Id.Value;
                        }
                    }
                    if (scanned >= scanLimit) break;
                }
                if (relevant.Count >= 3) break;
            }

            if (relevant.Count == 0 && !ct.IsCancellationRequested)
            {
                foreach (var (query, _) in queries.Take(2))
                {
                    var ytDlpHits = await FindYouTubeCandidatesViaYtDlpAsync(track, query, targetSec, ct);
                    foreach (var hit in ytDlpHits)
                    {
                        if (seenIds.Add(hit.Id))
                            relevant.Add(hit);
                    }
                    if (relevant.Count > 0) break;
                }
            }

            if (relevant.Count == 0) return null;

            string pArtistNorm = NormalizeMatchText(primaryArtist);
            string bestId = relevant[0].Id;
            double bestScore = double.MaxValue;

            foreach (var c in relevant)
            {
                double diff = targetSec > 5 && c.DurSec > 0 ? Math.Abs(c.DurSec - targetSec) : 0;
                double penalty = 0;
                if (!wantRemix && c.Title.Contains("remix", StringComparison.OrdinalIgnoreCase)) penalty += 25;
                if (!wantLive && c.Title.Contains("live", StringComparison.OrdinalIgnoreCase)) penalty += 20;
                if (!wantSlowed && c.Title.Contains("slowed", StringComparison.OrdinalIgnoreCase)) penalty += 30;
                if (!wantSped && c.Title.Contains("sped up", StringComparison.OrdinalIgnoreCase)) penalty += 30;
                if (!wantAcoustic && c.Title.Contains("acoustic", StringComparison.OrdinalIgnoreCase)) penalty += 18;
                if (!wantCover && c.Title.Contains("cover", StringComparison.OrdinalIgnoreCase)) penalty += 30;
                if (!wantKaraoke && c.Title.Contains("karaoke", StringComparison.OrdinalIgnoreCase)) penalty += 40;

                string chanNorm = NormalizeMatchText(c.Channel);
                if (chanNorm.Contains("topic", StringComparison.Ordinal) ||
                    chanNorm.Contains("vevo", StringComparison.Ordinal) ||
                    (!string.IsNullOrEmpty(pArtistNorm) && chanNorm.Contains(pArtistNorm, StringComparison.Ordinal)))
                    penalty -= 6;
                if (c.Title.Contains("official audio", StringComparison.OrdinalIgnoreCase))
                    penalty -= 3;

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

    private static async Task<List<(string Id, string Title, string Channel, double DurSec)>> FindYouTubeCandidatesViaYtDlpAsync(
        TrackItem track, string query, double targetSec, CancellationToken ct)
    {
        var hits = new List<(string Id, string Title, string Channel, double DurSec)>();
        if (string.IsNullOrWhiteSpace(query)) return hits;

        try
        {
            string output = await RunYtDlpCaptureStdoutAsync(
                new[] { "--flat-playlist", "--no-warnings", "--print", "%(id)s\t%(duration)s\t%(title)s\t%(uploader)s", $"ytsearch5:{query}" },
                TimeSpan.FromSeconds(10), ct);

            double minDur = (targetSec > 0 && targetSec < 40) ? Math.Max(5, targetSec - 15) : 30;
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 4) continue;
                string id = parts[0].Trim();
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double dur);
                string title = parts[2].Trim();
                string uploader = parts[3].Trim();
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;
                if (dur > 0 && (dur < minDur || dur > 900)) continue;

                if (IsCandidateRelevant(title, uploader, track.Title, track.Artist, dur, targetSec))
                    hits.Add((id, title, uploader, dur));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.YtDlpSearchMatch", ex);
        }
        return hits;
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

    private async Task<bool> TryDownloadViaYoutubeExplodeAsync(string videoId, string finalPath, CancellationToken ct)
    {
        string partPath = $"{finalPath}.{Guid.NewGuid():N}.part";
        try
        {
            var manifest = await _yt.Videos.Streams.GetManifestAsync(videoId, ct);
            IStreamInfo? chosen = manifest.GetAudioOnlyStreams()
                .Where(s => s.Container == Container.Mp4)
                .OrderByDescending(s => s.Bitrate)
                .FirstOrDefault();
            chosen ??= manifest.GetMuxedStreams()
                .Where(s => s.Container == Container.Mp4)
                .OrderByDescending(s => s.Bitrate)
                .FirstOrDefault();
            if (chosen == null) return false;

            await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                await _yt.Videos.Streams.CopyToAsync(chosen, fs, null, ct);
            }

            if (!IsValidMediaFoundationAudioFile(partPath))
            {
                try { File.Delete(partPath); } catch { }
                return false;
            }
            PatchDashEditListInPlace(partPath);
            File.Move(partPath, finalPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.YtExplodeDownload", ex);
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            return false;
        }
    }

    private static ProcessStartInfo ConfigureYtDlpProcessStartInfo(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FindYtDlpExecutable(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (string a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private static async Task<string> RunYtDlpCaptureStdoutAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        Process? proc = null;
        try
        {
            proc = Process.Start(ConfigureYtDlpProcessStartInfo(args));
            if (proc == null) return "";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(outTask, errTask);
            await proc.WaitForExitAsync(timeoutCts.Token);
            return outTask.Result;
        }
        catch (OperationCanceledException)
        {
            try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return "";
        }
        catch (Exception ex)
        {
            try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            AppLogger.Log("AudioResolver.YtDlpExec", ex);
            return "";
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static async Task<Uri?> TryResolveViaYtDlpAsync(string target, CancellationToken ct, bool isSoundCloud = false)
    {
        try
        {
            string formatSpec = isSoundCloud
                ? "bestaudio[ext=mp3][protocol^=http]/bestaudio[ext=m4a][protocol^=http]/bestaudio[protocol^=http][protocol!*=m3u8]"
                : "bestaudio[ext=m4a][protocol^=http][protocol!*=m3u8]/bestaudio[acodec^=mp4a][protocol^=http][protocol!*=m3u8]/18/best[ext=mp4][protocol^=http][protocol!*=m3u8]";

            string output = await RunYtDlpCaptureStdoutAsync(
                new[] { "--no-playlist", "--no-warnings", "-f", formatSpec, "-g", target },
                TimeSpan.FromSeconds(12), ct);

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

    private static async Task<bool> TryDownloadViaYtDlpToFileAsync(string webpageUrl, string finalPath, CancellationToken ct)
    {
        string partPath = $"{finalPath}.{Guid.NewGuid():N}.part";
        try
        {
            await RunYtDlpCaptureStdoutAsync(
                new[] { "--no-playlist", "--no-warnings", "-f", "bestaudio[ext=m4a]/bestaudio[ext=mp3]/bestaudio", "-o", partPath, webpageUrl },
                TimeSpan.FromSeconds(25), ct);

            if (!IsValidMediaFoundationAudioFile(partPath))
            {
                try { File.Delete(partPath); } catch { }
                return false;
            }
            PatchDashEditListInPlace(partPath);
            File.Move(partPath, finalPath, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            return false;
        }
    }

    private async Task<(Uri? StreamUri, bool DownloadedLocal)> TryResolveOrDownloadSoundCloudMatchedAsync(
        TrackItem track, string localPath, CancellationToken ct)
    {
        try
        {
            string primaryArtist = StripDecorativeSymbols(GetPrimaryArtist(track.Artist));
            if (string.IsNullOrWhiteSpace(primaryArtist)) primaryArtist = GetPrimaryArtist(track.Artist);
            string cleanTitle = StripDecorativeSymbols(StripTitleNoise(track.Title));
            if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = StripTitleNoise(track.Title);
            string query = $"scsearch3:{primaryArtist} {cleanTitle}".Trim();

            // Fast flat-playlist metadata lookup first (works even for HLS-only SoundCloud tracks)
            string metaOut = await RunYtDlpCaptureStdoutAsync(
                new[] { "--flat-playlist", "--no-warnings", "--print", "%(webpage_url)s\t%(title)s\t%(uploader)s\t%(duration)s", query },
                TimeSpan.FromSeconds(10), ct);

            double targetSec = track.DurationMs / 1000.0;
            string? matchedPageUrl = null;
            foreach (string line in metaOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 4) continue;
                string pageUrl = parts[0].Trim();
                string scTitle = parts[1].Trim();
                string scUploader = parts[2].Trim();
                double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double scDur);
                if (!pageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;

                if (IsCandidateRelevant(scTitle, scUploader, track.Title, track.Artist, scDur, targetSec))
                {
                    matchedPageUrl = pageUrl;
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(matchedPageUrl) || ct.IsCancellationRequested)
                return (null, false);

            var progUri = await TryResolveViaYtDlpAsync(matchedPageUrl, ct, isSoundCloud: true);
            if (progUri != null)
                return (progUri, false);

            // SoundCloud HLS-only fallback (e.g. modern SoundCloud Go / AAC HLS tracks)
            bool dlOk = await TryDownloadViaYtDlpToFileAsync(matchedPageUrl, localPath, ct);
            if (dlOk)
                return (new Uri(localPath), true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.SoundCloudMatch", ex);
        }
        return (null, false);
    }

    public async Task<Uri?> GetSpotifyEmbedPreviewUrlAsync(TrackItem track, CancellationToken ct = default)
    {
        try
        {
            string spId = "";
            if (!string.IsNullOrWhiteSpace(track.SpotifyUrl))
            {
                var m = Regex.Match(track.SpotifyUrl, @"open\.spotify\.com/(?:embed/|intl-[a-zA-Z0-9-]+/)?track/([A-Za-z0-9]{22})", RegexOptions.IgnoreCase);
                if (m.Success) spId = m.Groups[1].Value;
            }
            if (string.IsNullOrWhiteSpace(spId) &&
                !string.IsNullOrWhiteSpace(track.Id) &&
                track.Id.Length == 22 &&
                !track.Id.Contains(':') &&
                !track.Id.Contains('_') &&
                track.Id.All(char.IsLetterOrDigit))
            {
                spId = track.Id;
            }
            if (string.IsNullOrWhiteSpace(spId)) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            string html = await _http.GetStringAsync($"https://open.spotify.com/embed/track/{spId}", timeoutCts.Token);
            var pm = Regex.Match(html, @"""audioPreview""\s*:\s*\{\s*""url""\s*:\s*""([^""]+)""", RegexOptions.IgnoreCase);
            if (pm.Success && Uri.TryCreate(pm.Groups[1].Value.Replace("\\u0026", "&"), UriKind.Absolute, out var uri))
                return uri;
        }
        catch { }
        return null;
    }

    public async Task<TrackItem?> ResolveYouTubeUrlTrackAsync(string input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        try
        {
            var video = await _yt.Videos.GetAsync(input.Trim(), ct);
            string thumb = video.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url
                ?? $"https://i.ytimg.com/vi/{video.Id.Value}/hqdefault.jpg";
            return new TrackItem
            {
                Id = $"yt:{video.Id.Value}",
                Title = video.Title,
                Artist = video.Author.ChannelTitle,
                Album = "YouTube Audio",
                ThumbnailUrl = thumb,
                SpotifyUrl = video.Url,
                DurationMs = (int)(video.Duration?.TotalMilliseconds ?? 0),
                YouTubeVideoId = video.Id.Value
            };
        }
        catch (Exception ex)
        {
            AppLogger.Log("AudioResolver.ResolveYtUrl", ex);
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
