using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SpotLite.Services;

public sealed record UpdateInfo(Version NewVersion, string TagName, string DownloadUrl, string ReleaseNotes);

/// <summary>
/// Lightweight GitHub Releases auto-updater for Solanify (stikj/solanify).
/// Checks the latest public GitHub Release, downloads Solanify.zip with progress,
/// extracts to %TEMP%\SolanifyUpdate, swaps files after exit, and relaunches Solanify.
/// User data (%APPDATA%\Solanify) is untouched.
/// </summary>
public sealed class AutoUpdaterService
{
    public const string RepoOwner = "stikj";
    public const string RepoName = "solanify";
    private const string AssetFileName = "Solanify.zip";

    private readonly HttpClient _http;
    private string? _lastEtag;

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return new Version(1, 0, 0);
            return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
        }
    }

    public AutoUpdaterService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Solanify/{CurrentVersion}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateInfo?> CheckForUpdateAsync(bool useEtag = true, CancellationToken ct = default)
    {
        try
        {
            string apiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            if (useEtag && !string.IsNullOrWhiteSpace(_lastEtag))
                req.Headers.TryAddWithoutValidation("If-None-Match", _lastEtag);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotModified) return null;
            if (!resp.IsSuccessStatusCode) return null;

            if (resp.Headers.ETag != null)
                _lastEtag = resp.Headers.ETag.Tag;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagP) ? (tagP.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(tag)) return null;

            Version? remoteVer = ParseVersionTag(tag);
            if (remoteVer == null || remoteVer <= CurrentVersion) return null;

            string? downloadUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nP) ? (nP.GetString() ?? "") : "";
                    string url = asset.TryGetProperty("browser_download_url", out var uP) ? (uP.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(url)) continue;

                    if (string.Equals(name, AssetFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = url;
                        break;
                    }
                    if (downloadUrl == null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        downloadUrl = url;
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl)) return null;

            string notes = root.TryGetProperty("body", out var bodyP) ? (bodyP.GetString() ?? "") : "";
            return new UpdateInfo(remoteVer, tag, downloadUrl, notes.Trim());
        }
        catch (Exception ex)
        {
            AppLogger.Log("AutoUpdater.Check", ex);
            return null;
        }
    }

    public async Task<bool> DownloadAndApplyUpdateAsync(UpdateInfo info, IProgress<int>? percentProgress = null, CancellationToken ct = default)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "SolanifyUpdate");
        string zipPath = Path.Combine(tempRoot, "Solanify.zip");
        string extractDir = Path.Combine(tempRoot, "extracted");
        string scriptPath = Path.Combine(tempRoot, "apply-update.cmd");

        try
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
            Directory.CreateDirectory(tempRoot);

            using (var resp = await _http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long totalBytes = resp.Content.Headers.ContentLength ?? -1;

                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPct = -1;

                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    if (totalBytes > 0)
                    {
                        int pct = (int)Math.Clamp((downloaded * 100L) / totalBytes, 0, 100);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            percentProgress?.Report(pct);
                        }
                    }
                }
            }

            percentProgress?.Report(100);
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            // Handle zips that have a single nested folder inside
            string sourceDir = extractDir;
            if (!File.Exists(Path.Combine(sourceDir, "Solanify.exe")))
            {
                var subDirs = Directory.GetDirectories(extractDir);
                if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "Solanify.exe")))
                    sourceDir = subDirs[0];
            }

            if (!File.Exists(Path.Combine(sourceDir, "Solanify.exe")))
                return false;

            string appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            int pid = Environment.ProcessId;

            string cmd = $@"@echo off
setlocal
:waitloop
tasklist /FI ""PID eq {pid}"" 2>nul | find ""{pid}"" >nul
if not errorlevel 1 (
    timeout /t 1 /nobreak >nul
    goto waitloop
)
robocopy ""{sourceDir}"" ""{appDir}"" /E /IS /IT /R:5 /W:1 >nul
start """" ""{appDir}\Solanify.exe""
rmdir /s /q ""{tempRoot}"" >nul 2>&1
";
            File.WriteAllText(scriptPath, cmd);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{scriptPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("AutoUpdater.Apply", ex);
            return false;
        }
    }

    private static Version? ParseVersionTag(string tag)
    {
        string clean = tag.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash > 0) clean = clean[..dash];
        if (!Version.TryParse(clean, out var v)) return null;
        return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
    }
}
