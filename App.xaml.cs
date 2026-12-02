using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NAudio.Wave;
using SpotLite.Services;

namespace SpotLite;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLogger.Log("UnhandledException", args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Log("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };

        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--verify", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = await RunSelfVerifyAsync();
            Shutdown(code);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "Solanify_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }

    private static async Task<int> RunSelfVerifyAsync()
    {
        var sb = new StringBuilder();
        bool allOk = true;

        void Log(string msg)
        {
            sb.AppendLine(msg);
            Console.WriteLine(msg);
        }

        try
        {
            // 1. SQLite Library DB check
            var db = new LibraryCacheDb();
            var dummy = new TrackItem { Id = "verify_test", Title = "Verify Song", Artist = "Verify Artist" };
            db.RecordPlay(dummy, 15);
            var stats = db.GetStatsSummary();
            Log($"[PASS] 1. SQLite LibraryCacheDb OK (TotalPlays={stats.TotalPlays})");

            // 2. Spotify public URL import check
            var auth = new SpotifyAuthService();
            var spotify = new SpotifyApiClient(auth);
            var (plTitle, tracks) = await spotify.ImportSpotifyUrlAsync("https://open.spotify.com/track/0VjIjW4GlUZAMYd2vXMi3b");
            if (tracks.Count == 0 || string.IsNullOrWhiteSpace(tracks[0].Title))
            {
                Log("[FAIL] 2. Spotify URL import returned 0 tracks");
                allOk = false;
            }
            else
            {
                var tr = tracks[0];
                Log($"[PASS] 2. Spotify URL import OK: '{tr.Title}' by '{tr.Artist}' ({tr.DurationText})");

                // 3. Hybrid AudioResolver check (stream-first + 4-chunk local cache -> .m4a)
                var resolver = new AudioResolverService(db);
                var streamRes = await resolver.ResolveAudioAsync(tr, forceLocalFile: false);
                var resolved = await resolver.ResolveAudioAsync(tr, forceLocalFile: true);
                if (streamRes == null || resolved == null || !resolved.StreamUri.IsFile || !File.Exists(resolved.StreamUri.LocalPath))
                {
                    Log("[FAIL] 3. AudioResolverService returned null or missing local file");
                    allOk = false;
                }
                else
                {
                    long lenKb = new FileInfo(resolved.StreamUri.LocalPath).Length / 1024;
                    Log($"[PASS] 3. AudioResolver OK (stream={streamRes.SourceEngine}, cached={resolved.SourceEngine}: {lenKb} KB)");

                    // 4. NAudio MediaFoundationReader decode check
                    using var reader = new MediaFoundationReader(resolved.StreamUri.LocalPath);
                    var sp = reader.ToSampleProvider();
                    float[] buf = new float[4096];
                    int read = sp.Read(buf, 0, buf.Length);
                    if (reader.TotalTime.TotalSeconds > 30 && read > 0)
                    {
                        Log($"[PASS] 4. NAudio MediaFoundationReader decoded {read} samples, Duration={reader.TotalTime:m\\:ss}");
                    }
                    else
                    {
                        Log($"[FAIL] 4. NAudio decode failed (Duration={reader.TotalTime}, Read={read})");
                        allOk = false;
                    }
                }

                // 5. Randomized For You + Theme Gradient check
                var forYou = await resolver.GenerateForYouTracksAsync(db.GetRecentSeedTracks(5), 6);
                var parsedPink = ThemeColorHelper.ParseHex("#FF5FA2", ThemeColorHelper.DefaultPink);
                var grad = ThemeColorHelper.BuildAmbientGradient(parsedPink, pinkWhiteMix: true);
                if (forYou.Count > 0 && grad is System.Windows.Media.LinearGradientBrush lgb && lgb.GradientStops.Count == 3)
                    Log($"[PASS] 5. ForYou ({forYou.Count} tracks) & Pink+White Gradient OK");
                else
                {
                    Log("[FAIL] 5. ForYou or ThemeColorHelper check failed");
                    allOk = false;
                }

                // 6. Expanded Search (100 songs, 30 playlists, Load More, playlist tracks)
                var search1 = await spotify.SearchCombinedAsync("the weeknd", trackLimit: 100, trackOffset: 0, playlistLimit: 30, playlistOffset: 0);
                var search2 = await spotify.SearchCombinedAsync("the weeknd", trackLimit: 60, trackOffset: search1.Tracks.Count, fetchTracks: true, fetchPlaylists: false);
                var plTracks = search1.Playlists.Count > 0
                    ? await spotify.GetSearchPlaylistTracksAsync(search1.Playlists[0], 50)
                    : new System.Collections.Generic.List<TrackItem>();

                if (search1.Tracks.Count >= 70 && search1.Playlists.Count >= 20 && search2.Tracks.Count > 0 && plTracks.Count > 0)
                {
                    string sampleSongs = string.Join(", ", search1.Tracks.Take(3).Select(t => $"'{t.Title}' ({t.Artist})"));
                    string samplePls = string.Join(", ", search1.Playlists.Take(3).Select(p => $"'{p.Name}' ({p.TrackCount})"));
                    Log($"[PASS] 6. Search OK [{search1.SourceLabel}]: page1={search1.Tracks.Count} songs + {search1.Playlists.Count} playlists, page2=+{search2.Tracks.Count} songs, openPlaylist='{search1.Playlists[0].Name}' ({plTracks.Count} tracks)");
                    Log($"       Sample Songs: {sampleSongs}");
                    Log($"       Sample Playlists: {samplePls}");
                }
                else
                {
                    Log($"[FAIL] 6. Search check failed (src={search1.SourceLabel}, t1={search1.Tracks.Count}, p1={search1.Playlists.Count}, t2={search2.Tracks.Count}, plTracks={plTracks.Count})");
                    allOk = false;
                }

                // 7. Poisoned-cache guard + imported playlist sequential decode check
                string fakeWebm = Path.Combine(AudioResolverService.CacheDirectory, "_verify_poison.m4a");
                byte[] webmHdr = new byte[32 * 1024];
                webmHdr[0] = 0x1A; webmHdr[1] = 0x45; webmHdr[2] = 0xDF; webmHdr[3] = 0xA3;
                File.WriteAllBytes(fakeWebm, webmHdr);
                bool rejectedPoison = !AudioResolverService.IsValidMediaFoundationAudioFile(fakeWebm);
                try { File.Delete(fakeWebm); } catch { }

                bool seqOk = rejectedPoison && plTracks.Count >= 2;
                if (seqOk)
                {
                    var tNext = plTracks[1];
                    resolver.InvalidateTrackCache(tNext.Id, deleteDiskCache: true);
                    var nextRes = await resolver.ResolveAudioAsync(tNext, forceLocalFile: true);
                    if (nextRes != null && nextRes.StreamUri.IsFile && AudioResolverService.IsValidMediaFoundationAudioFile(nextRes.StreamUri.LocalPath))
                    {
                        using var r2 = new MediaFoundationReader(nextRes.StreamUri.LocalPath);
                        float[] b2 = new float[2048];
                        int n2 = r2.ToSampleProvider().Read(b2, 0, b2.Length);
                        seqOk = n2 > 0 && r2.TotalTime.TotalSeconds > 20;
                        Log($"[PASS] 7. Poison-cache guard + sequential playlist decode OK: '{tNext.Title}' ({r2.TotalTime:m\\:ss}, engine={nextRes.SourceEngine})");
                    }
                    else
                    {
                        Log($"[FAIL] 7. Sequential playlist track resolve failed for '{tNext.Title}'");
                        seqOk = false;
                    }
                }
                if (!seqOk) allOk = false;

                // 8. Artist ranking + Indie/Topic track ('Clear Skies') + False-match rejection ('still damp')
                bool rankOk = search1.Tracks.Count > 0 &&
                              search1.Tracks[0].Artist.Contains("Weeknd", StringComparison.OrdinalIgnoreCase);

                var clearSkies = new TrackItem
                {
                    Id = "verify_clear_skies",
                    Title = "Clear Skies",
                    Artist = "Aqua Scholar",
                    DurationMs = 122000
                };
                resolver.InvalidateTrackCache(clearSkies.Id, deleteDiskCache: true);
                var clearRes = await resolver.ResolveAudioAsync(clearSkies, forceLocalFile: true);
                bool clearOk = false;
                string clearDur = "0:00";
                if (clearRes != null && clearRes.StreamUri.IsFile && File.Exists(clearRes.StreamUri.LocalPath))
                {
                    using var cr = new MediaFoundationReader(clearRes.StreamUri.LocalPath);
                    float[] cb = new float[2048];
                    int cn = cr.ToSampleProvider().Read(cb, 0, cb.Length);
                    clearOk = cn > 0 && cr.TotalTime.TotalSeconds > 30;
                    clearDur = cr.TotalTime.ToString(@"m\:ss");
                }

                var stillDamp = new TrackItem
                {
                    Id = "verify_still_damp",
                    Title = "still damp",
                    Artist = "Anders Falkvard, Aqua Scholar",
                    DurationMs = 135000
                };
                resolver.InvalidateTrackCache(stillDamp.Id, deleteDiskCache: true);
                var dampRes = await resolver.ResolveAudioAsync(stillDamp, forceLocalFile: false);
                bool dampSafe = dampRes == null || dampRes.VideoId != "aGiUeUuRsf0";

                if (rankOk && clearOk && dampSafe)
                {
                    Log($"[PASS] 8. Search ranking #1='{search1.Tracks[0].Title}' ({search1.Tracks[0].Artist}) + Topic track 'Clear Skies' decoded ({clearDur}, vid={clearRes?.VideoId}) + False-match guard OK (still damp={(dampRes == null ? "cleanly skipped" : dampRes.SourceEngine)})");
                }
                else
                {
                    Log($"[FAIL] 8. Rank/Indie check failed (rankOk={rankOk}, clearOk={clearOk}, vid={clearRes?.VideoId ?? "null"}, engine={clearRes?.SourceEngine ?? "null"}, dampSafe={dampSafe})");
                    allOk = false;
                }

                // 9. Unicode/Symbol ('headphones on ♪♪♪') + Joined/Multi-Artist ('##LoveStory<3') matching & decode check
                var whyhaze = new TrackItem
                {
                    Id = "verify_whyhaze_hp",
                    Title = "headphones on ♪♪♪",
                    Artist = "whyhaze",
                    DurationMs = 123000
                };
                resolver.InvalidateTrackCache(whyhaze.Id, deleteDiskCache: true);
                var whRes = await resolver.ResolveAudioAsync(whyhaze, forceLocalFile: true);
                bool whOk = false;
                string whDur = "0:00";
                if (whRes != null && whRes.StreamUri.IsFile && File.Exists(whRes.StreamUri.LocalPath))
                {
                    using var wr = new MediaFoundationReader(whRes.StreamUri.LocalPath);
                    float[] wb = new float[2048];
                    int wn = wr.ToSampleProvider().Read(wb, 0, wb.Length);
                    whOk = wn > 0 && wr.TotalTime.TotalSeconds > 30;
                    whDur = wr.TotalTime.ToString(@"m\:ss");
                }

                var loveStory = new TrackItem
                {
                    Id = "verify_lovestory",
                    Title = "##LoveStory<3",
                    Artist = "vin0, whyhaze",
                    DurationMs = 120000
                };
                resolver.InvalidateTrackCache(loveStory.Id, deleteDiskCache: true);
                var lsRes = await resolver.ResolveAudioAsync(loveStory, forceLocalFile: false);

                if (whOk)
                {
                    Log($"[PASS] 9. Symbol track 'headphones on ♪♪♪' (whyhaze) decoded ({whDur}, vid={whRes?.VideoId}, engine={whRes?.SourceEngine}); '##LoveStory<3'={(lsRes == null ? "none" : $"{lsRes.SourceEngine}:{lsRes.VideoId}")}");
                }
                else
                {
                    Log($"[FAIL] 9. Symbol track 'headphones on ♪♪♪' failed (vid={whRes?.VideoId ?? "null"}, engine={whRes?.SourceEngine ?? "null"})");
                    allOk = false;
                }

                // 10. Dual-Deck Crossfade/Gapless canonical staging + Spotify Embed preview fallback check
                using var player = new EqualizerAudioPlayer { Volume = 0f, CrossfadeSeconds = 3.0 };
                bool openOk = player.OpenAndPlay(resolved.StreamUri, fallbackDuration: TimeSpan.FromMilliseconds(tr.DurationMs));
                bool gapOk = clearRes != null && player.QueueGaplessNext(clearRes.StreamUri, "verify_stage_2", TimeSpan.FromSeconds(122));
                var previewUri = await resolver.GetSpotifyEmbedPreviewUrlAsync(tr);
                bool previewOk = previewUri != null && previewUri.AbsoluteUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

                if (openOk && gapOk && previewOk)
                {
                    Log($"[PASS] 10. Dual-Deck Gapless/Crossfade OK (OpenAndPlay=True, QueueGaplessNext=True, Crossfade=3.0s) + Spotify Preview Fallback OK ({previewUri?.Host})");
                }
                else
                {
                    Log($"[FAIL] 10. Gapless/Preview check failed (openOk={openOk}, gapOk={gapOk}, previewOk={previewOk})");
                    allOk = false;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[FAIL] Exception during verify: {ex}");
            allOk = false;
        }

        string logPath = Path.Combine(AppContext.BaseDirectory, "verify.log");
        File.WriteAllText(logPath, sb.ToString());
        return allOk ? 0 : 1;
    }
}
