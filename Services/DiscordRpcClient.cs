using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SpotLite.Services;

/// <summary>
/// Zero-dependency native Windows Discord IPC client (\\.\pipe\discord-ipc-0..9).
/// Supports Listening status (type=2), album art URL, live timestamps, and Listen on Spotify button.
/// </summary>
public sealed class DiscordRpcClient : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private string _connectedClientId = "";

    public bool IsConnected => _pipe != null && _pipe.IsConnected;

    public async Task<bool> ConnectAsync(string clientId)
    {
        clientId = clientId.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            Disconnect();
            return false;
        }

        await _lock.WaitAsync();
        try
        {
            if (IsConnected && _connectedClientId == clientId)
                return true;

            DisconnectInternal();

            for (int i = 0; i < 10; i++)
            {
                try
                {
                    var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                    using var cts = new CancellationTokenSource(350);
                    await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);

                    string handshake = JsonSerializer.Serialize(new { v = 1, client_id = clientId });
                    await WriteFrameAsync(pipe, 0, handshake).ConfigureAwait(false);
                    await ReadFrameAsync(pipe, 1000).ConfigureAwait(false);

                    _pipe = pipe;
                    _connectedClientId = clientId;
                    return true;
                }
                catch { }
            }
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdatePresenceAsync(
        string clientId,
        TrackItem? track,
        bool isPlaying,
        TimeSpan elapsed,
        TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return;

        if (!IsConnected || _connectedClientId != clientId.Trim())
        {
            bool ok = await ConnectAsync(clientId).ConfigureAwait(false);
            if (!ok) return;
        }

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pipe == null || !_pipe.IsConnected) return;

            object? activity = null;
            if (track != null)
            {
                string title = Truncate(track.Title, 120);
                string artist = Truncate($"by {track.Artist}", 120);
                var actDict = new Dictionary<string, object>
                {
                    ["name"] = "Solanify",
                    ["type"] = 2, // Listening
                    ["status_display_type"] = 2, // Show track title in member list
                    ["details"] = title,
                    ["state"] = isPlaying ? artist : $"{artist} (Paused)"
                };

                if (isPlaying && duration.TotalSeconds > 1)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    long start = now - (long)elapsed.TotalSeconds;
                    long end = start + (long)duration.TotalSeconds;
                    actDict["timestamps"] = new { start, end };
                }

                if (!string.IsNullOrWhiteSpace(track.ThumbnailUrl) &&
                    track.ThumbnailUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    actDict["assets"] = new
                    {
                        large_image = track.ThumbnailUrl
                    };
                }

                if (!string.IsNullOrWhiteSpace(track.SpotifyUrl) &&
                    track.SpotifyUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    actDict["buttons"] = new[]
                    {
                        new { label = "Listen on Spotify", url = track.SpotifyUrl }
                    };
                }

                activity = actDict;
            }

            var payload = new
            {
                cmd = "SET_ACTIVITY",
                args = new { pid = Environment.ProcessId, activity },
                nonce = Guid.NewGuid().ToString("N")
            };

            await WriteFrameAsync(_pipe, 1, JsonSerializer.Serialize(payload)).ConfigureAwait(false);
            await ReadFrameAsync(_pipe, 800).ConfigureAwait(false);
        }
        catch
        {
            DisconnectInternal();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ClearPresenceAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pipe == null || !_pipe.IsConnected) return;
            var payload = new
            {
                cmd = "SET_ACTIVITY",
                args = new { pid = Environment.ProcessId, activity = (object?)null },
                nonce = Guid.NewGuid().ToString("N")
            };
            await WriteFrameAsync(_pipe, 1, JsonSerializer.Serialize(payload)).ConfigureAwait(false);
            await ReadFrameAsync(_pipe, 500).ConfigureAwait(false);
        }
        catch { DisconnectInternal(); }
        finally { _lock.Release(); }
    }

    public void Disconnect()
    {
        bool acquired = false;
        try
        {
            acquired = _lock.Wait(150);
            DisconnectInternal();
        }
        catch { DisconnectInternal(); }
        finally
        {
            if (acquired)
            {
                try { _lock.Release(); } catch { }
            }
        }
    }

    private void DisconnectInternal()
    {
        var p = _pipe;
        _pipe = null;
        _connectedClientId = "";
        try { p?.Dispose(); } catch { }
    }

    private static async Task WriteFrameAsync(Stream stream, int op, string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        byte[] header = new byte[8];
        BitConverter.GetBytes(op).CopyTo(header, 0);
        BitConverter.GetBytes(body.Length).CopyTo(header, 4);
        await stream.WriteAsync(header, 0, 8).ConfigureAwait(false);
        await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static async Task ReadFrameAsync(Stream stream, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        byte[] header = new byte[8];
        int read = await stream.ReadAsync(header, 0, 8, cts.Token).ConfigureAwait(false);
        if (read < 8) return;
        int len = BitConverter.ToInt32(header, 4);
        if (len <= 0 || len > 1024 * 1024) return;
        byte[] buf = new byte[len];
        int total = 0;
        while (total < len)
        {
            int n = await stream.ReadAsync(buf, total, len - total, cts.Token).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "Solanify" : (s.Length <= max ? s : s[..(max - 1)] + "…");

    public void Dispose()
    {
        Disconnect();
        try { _lock.Dispose(); } catch { }
    }
}
