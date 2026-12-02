using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace SpotLite.Services;

/// <summary>
/// Ultra-lightweight local SQLite store for:
/// - Cached Liked Songs &amp; Playlists (instant startup + offline-friendly)
/// - Spotify Track ID -&gt; YouTube Video ID match cache (instant replay)
/// - Local Listening Stats (top tracks, top artists, total minutes)
/// </summary>
public sealed class LibraryCacheDb
{
    private readonly string _connStr;
    private readonly object _dbLock = new();

    public LibraryCacheDb()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Solanify");
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "library.db");
        string legacyDb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spot-Lite", "library.db");
        if (!File.Exists(dbPath) && File.Exists(legacyDb))
        {
            try { File.Copy(legacyDb, dbPath, overwrite: false); } catch { }
        }
        _connStr = $"Data Source={dbPath}";
        InitSchema();
    }

    private void InitSchema()
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS liked_tracks (
    id TEXT PRIMARY KEY,
    title TEXT NOT NULL,
    artist TEXT NOT NULL,
    album TEXT NOT NULL,
    thumbnail_url TEXT NOT NULL,
    spotify_url TEXT NOT NULL,
    duration_ms INTEGER NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS playlists (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    owner TEXT NOT NULL,
    thumbnail_url TEXT NOT NULL,
    track_count INTEGER NOT NULL,
    snapshot_id TEXT NOT NULL,
    is_local INTEGER NOT NULL DEFAULT 0,
    sort_order INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS playlist_tracks (
    playlist_id TEXT NOT NULL,
    track_id TEXT NOT NULL,
    title TEXT NOT NULL,
    artist TEXT NOT NULL,
    album TEXT NOT NULL,
    thumbnail_url TEXT NOT NULL,
    spotify_url TEXT NOT NULL,
    duration_ms INTEGER NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (playlist_id, track_id, sort_order)
);
CREATE TABLE IF NOT EXISTS yt_matches (
    spotify_id TEXT PRIMARY KEY,
    yt_video_id TEXT NOT NULL,
    updated_utc INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS play_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    track_id TEXT NOT NULL,
    title TEXT NOT NULL,
    artist TEXT NOT NULL,
    seconds_played INTEGER NOT NULL,
    played_utc INTEGER NOT NULL
);";
            cmd.ExecuteNonQuery();
        }
    }

    public List<TrackItem> GetLikedTracks()
    {
        var list = new List<TrackItem>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, title, artist, album, thumbnail_url, spotify_url, duration_ms FROM liked_tracks ORDER BY sort_order ASC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new TrackItem
                {
                    Id = r.GetString(0),
                    Title = r.GetString(1),
                    Artist = r.GetString(2),
                    Album = r.GetString(3),
                    ThumbnailUrl = r.GetString(4),
                    SpotifyUrl = r.GetString(5),
                    DurationMs = r.GetInt32(6),
                    IsLiked = true
                });
            }
        }
        return list;
    }

    public void ReplaceLikedTracks(List<TrackItem> tracks)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM liked_tracks";
                del.ExecuteNonQuery();
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT OR REPLACE INTO liked_tracks
(id, title, artist, album, thumbnail_url, spotify_url, duration_ms, sort_order)
VALUES ($id, $t, $a, $al, $th, $u, $d, $o)";
            var pId = ins.Parameters.Add("$id", SqliteType.Text);
            var pT = ins.Parameters.Add("$t", SqliteType.Text);
            var pA = ins.Parameters.Add("$a", SqliteType.Text);
            var pAl = ins.Parameters.Add("$al", SqliteType.Text);
            var pTh = ins.Parameters.Add("$th", SqliteType.Text);
            var pU = ins.Parameters.Add("$u", SqliteType.Text);
            var pD = ins.Parameters.Add("$d", SqliteType.Integer);
            var pO = ins.Parameters.Add("$o", SqliteType.Integer);

            for (int i = 0; i < tracks.Count; i++)
            {
                var tr = tracks[i];
                pId.Value = tr.Id;
                pT.Value = tr.Title;
                pA.Value = tr.Artist;
                pAl.Value = tr.Album;
                pTh.Value = tr.ThumbnailUrl;
                pU.Value = tr.SpotifyUrl;
                pD.Value = tr.DurationMs;
                pO.Value = i;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void UpsertLikedTrack(TrackItem tr, bool liked)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            if (liked)
            {
                cmd.CommandText = @"INSERT OR REPLACE INTO liked_tracks
(id, title, artist, album, thumbnail_url, spotify_url, duration_ms, sort_order)
VALUES ($id, $t, $a, $al, $th, $u, $d, (SELECT COALESCE(MIN(sort_order), 0) - 1 FROM liked_tracks))";
                cmd.Parameters.AddWithValue("$id", tr.Id);
                cmd.Parameters.AddWithValue("$t", tr.Title);
                cmd.Parameters.AddWithValue("$a", tr.Artist);
                cmd.Parameters.AddWithValue("$al", tr.Album);
                cmd.Parameters.AddWithValue("$th", tr.ThumbnailUrl);
                cmd.Parameters.AddWithValue("$u", tr.SpotifyUrl);
                cmd.Parameters.AddWithValue("$d", tr.DurationMs);
            }
            else
            {
                cmd.CommandText = "DELETE FROM liked_tracks WHERE id = $id";
                cmd.Parameters.AddWithValue("$id", tr.Id);
            }
            cmd.ExecuteNonQuery();
        }
    }

    public int MergeLikedTracks(List<TrackItem> tracks)
    {
        if (tracks.Count == 0) return 0;
        var existing = GetLikedTrackIds();
        int added = 0;
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var tx = conn.BeginTransaction();
            int nextOrder = -1;
            using (var minCmd = conn.CreateCommand())
            {
                minCmd.Transaction = tx;
                minCmd.CommandText = "SELECT COALESCE(MIN(sort_order), 0) - 1 FROM liked_tracks";
                nextOrder = Convert.ToInt32(minCmd.ExecuteScalar());
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT OR IGNORE INTO liked_tracks
(id, title, artist, album, thumbnail_url, spotify_url, duration_ms, sort_order)
VALUES ($id, $t, $a, $al, $th, $u, $d, $o)";
            var pId = ins.Parameters.Add("$id", SqliteType.Text);
            var pT = ins.Parameters.Add("$t", SqliteType.Text);
            var pA = ins.Parameters.Add("$a", SqliteType.Text);
            var pAl = ins.Parameters.Add("$al", SqliteType.Text);
            var pTh = ins.Parameters.Add("$th", SqliteType.Text);
            var pU = ins.Parameters.Add("$u", SqliteType.Text);
            var pD = ins.Parameters.Add("$d", SqliteType.Integer);
            var pO = ins.Parameters.Add("$o", SqliteType.Integer);

            foreach (var tr in tracks)
            {
                if (string.IsNullOrWhiteSpace(tr.Id) || existing.Contains(tr.Id)) continue;
                existing.Add(tr.Id);
                pId.Value = tr.Id;
                pT.Value = tr.Title;
                pA.Value = tr.Artist;
                pAl.Value = tr.Album;
                pTh.Value = tr.ThumbnailUrl;
                pU.Value = tr.SpotifyUrl;
                pD.Value = tr.DurationMs;
                pO.Value = nextOrder--;
                ins.ExecuteNonQuery();
                added++;
            }
            tx.Commit();
        }
        return added;
    }

    public HashSet<string> GetLikedTrackIds()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id FROM liked_tracks";
            using var r = cmd.ExecuteReader();
            while (r.Read()) set.Add(r.GetString(0));
        }
        return set;
    }

    public List<PlaylistItem> GetPlaylists()
    {
        var list = new List<PlaylistItem>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, owner, thumbnail_url, track_count, snapshot_id, is_local FROM playlists ORDER BY sort_order ASC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new PlaylistItem
                {
                    Id = r.GetString(0),
                    Name = r.GetString(1),
                    Owner = r.GetString(2),
                    ThumbnailUrl = r.GetString(3),
                    TrackCount = r.GetInt32(4),
                    SnapshotId = r.GetString(5),
                    IsLocalOnly = r.GetInt32(6) == 1
                });
            }
        }
        return list;
    }

    public void ReplaceRemotePlaylists(List<PlaylistItem> playlists)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM playlists WHERE is_local = 0";
                del.ExecuteNonQuery();
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT OR REPLACE INTO playlists
(id, name, owner, thumbnail_url, track_count, snapshot_id, is_local, sort_order)
VALUES ($id, $n, $ow, $th, $tc, $sn, 0, $o)";
            var pId = ins.Parameters.Add("$id", SqliteType.Text);
            var pN = ins.Parameters.Add("$n", SqliteType.Text);
            var pOw = ins.Parameters.Add("$ow", SqliteType.Text);
            var pTh = ins.Parameters.Add("$th", SqliteType.Text);
            var pTc = ins.Parameters.Add("$tc", SqliteType.Integer);
            var pSn = ins.Parameters.Add("$sn", SqliteType.Text);
            var pO = ins.Parameters.Add("$o", SqliteType.Integer);

            for (int i = 0; i < playlists.Count; i++)
            {
                var p = playlists[i];
                pId.Value = p.Id;
                pN.Value = p.Name;
                pOw.Value = p.Owner;
                pTh.Value = p.ThumbnailUrl;
                pTc.Value = p.TrackCount;
                pSn.Value = p.SnapshotId;
                pO.Value = i;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void UpsertLocalPlaylist(PlaylistItem pl)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT OR REPLACE INTO playlists
(id, name, owner, thumbnail_url, track_count, snapshot_id, is_local, sort_order)
VALUES ($id, $n, $ow, $th, $tc, $sn, 1, -1)";
            cmd.Parameters.AddWithValue("$id", pl.Id);
            cmd.Parameters.AddWithValue("$n", pl.Name);
            cmd.Parameters.AddWithValue("$ow", pl.Owner);
            cmd.Parameters.AddWithValue("$th", pl.ThumbnailUrl);
            cmd.Parameters.AddWithValue("$tc", pl.TrackCount);
            cmd.Parameters.AddWithValue("$sn", pl.SnapshotId);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteLocalPlaylist(string playlistId)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var tx = conn.BeginTransaction();
            using (var c1 = conn.CreateCommand())
            {
                c1.Transaction = tx;
                c1.CommandText = "DELETE FROM playlists WHERE id = $id AND is_local = 1";
                c1.Parameters.AddWithValue("$id", playlistId);
                c1.ExecuteNonQuery();
            }
            using (var c2 = conn.CreateCommand())
            {
                c2.Transaction = tx;
                c2.CommandText = "DELETE FROM playlist_tracks WHERE playlist_id = $id";
                c2.Parameters.AddWithValue("$id", playlistId);
                c2.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<TrackItem> GetPlaylistTracks(string playlistId)
    {
        var list = new List<TrackItem>();
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT track_id, title, artist, album, thumbnail_url, spotify_url, duration_ms FROM playlist_tracks WHERE playlist_id = $pid ORDER BY sort_order ASC";
            cmd.Parameters.AddWithValue("$pid", playlistId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new TrackItem
                {
                    Id = r.GetString(0),
                    Title = r.GetString(1),
                    Artist = r.GetString(2),
                    Album = r.GetString(3),
                    ThumbnailUrl = r.GetString(4),
                    SpotifyUrl = r.GetString(5),
                    DurationMs = r.GetInt32(6)
                });
            }
        }
        return list;
    }

    public void SavePlaylistTracks(string playlistId, List<TrackItem> tracks)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM playlist_tracks WHERE playlist_id = $pid";
                del.Parameters.AddWithValue("$pid", playlistId);
                del.ExecuteNonQuery();
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT OR REPLACE INTO playlist_tracks
(playlist_id, track_id, title, artist, album, thumbnail_url, spotify_url, duration_ms, sort_order)
VALUES ($pid, $tid, $t, $a, $al, $th, $u, $d, $o)";
            var pPid = ins.Parameters.Add("$pid", SqliteType.Text);
            var pTid = ins.Parameters.Add("$tid", SqliteType.Text);
            var pT = ins.Parameters.Add("$t", SqliteType.Text);
            var pA = ins.Parameters.Add("$a", SqliteType.Text);
            var pAl = ins.Parameters.Add("$al", SqliteType.Text);
            var pTh = ins.Parameters.Add("$th", SqliteType.Text);
            var pU = ins.Parameters.Add("$u", SqliteType.Text);
            var pD = ins.Parameters.Add("$d", SqliteType.Integer);
            var pO = ins.Parameters.Add("$o", SqliteType.Integer);

            for (int i = 0; i < tracks.Count; i++)
            {
                var tr = tracks[i];
                pPid.Value = playlistId;
                pTid.Value = tr.Id;
                pT.Value = tr.Title;
                pA.Value = tr.Artist;
                pAl.Value = tr.Album;
                pTh.Value = tr.ThumbnailUrl;
                pU.Value = tr.SpotifyUrl;
                pD.Value = tr.DurationMs;
                pO.Value = i;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public string? GetCachedYouTubeId(string spotifyTrackId)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT yt_video_id FROM yt_matches WHERE spotify_id = $id";
            cmd.Parameters.AddWithValue("$id", spotifyTrackId);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SaveYouTubeMatch(string spotifyTrackId, string ytVideoId)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO yt_matches (spotify_id, yt_video_id, updated_utc) VALUES ($sid, $vid, $ts)";
            cmd.Parameters.AddWithValue("$sid", spotifyTrackId);
            cmd.Parameters.AddWithValue("$vid", ytVideoId);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteYouTubeMatch(string spotifyTrackId)
    {
        if (string.IsNullOrWhiteSpace(spotifyTrackId)) return;
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM yt_matches WHERE spotify_id = $sid";
            cmd.Parameters.AddWithValue("$sid", spotifyTrackId);
            cmd.ExecuteNonQuery();
        }
    }

    public void RecordPlay(TrackItem track, int secondsPlayed)
    {
        if (secondsPlayed < 10) return;
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO play_history (track_id, title, artist, seconds_played, played_utc) VALUES ($id, $t, $a, $s, $ts)";
            cmd.Parameters.AddWithValue("$id", track.Id);
            cmd.Parameters.AddWithValue("$t", track.Title);
            cmd.Parameters.AddWithValue("$a", track.Artist);
            cmd.Parameters.AddWithValue("$s", secondsPlayed);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public (int TotalPlays, int TotalMinutes, List<TopStatItem> TopTracks, List<TopStatItem> TopArtists) GetStatsSummary()
    {
        int totalPlays = 0, totalSecs = 0;
        var topTracks = new List<TopStatItem>();
        var topArtists = new List<TopStatItem>();

        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();

            using (var c1 = conn.CreateCommand())
            {
                c1.CommandText = "SELECT COUNT(*), COALESCE(SUM(seconds_played), 0) FROM play_history";
                using var r = c1.ExecuteReader();
                if (r.Read())
                {
                    totalPlays = r.GetInt32(0);
                    totalSecs = r.GetInt32(1);
                }
            }

            using (var c2 = conn.CreateCommand())
            {
                c2.CommandText = @"SELECT title, artist, COUNT(*) as cnt, SUM(seconds_played) as secs
FROM play_history GROUP BY track_id ORDER BY cnt DESC, secs DESC LIMIT 10";
                using var r = c2.ExecuteReader();
                while (r.Read())
                {
                    topTracks.Add(new TopStatItem
                    {
                        Title = r.GetString(0),
                        Subtitle = r.GetString(1),
                        PlayCount = r.GetInt32(2),
                        MinutesText = $"{Math.Max(1, r.GetInt32(3) / 60)} min"
                    });
                }
            }

            using (var c3 = conn.CreateCommand())
            {
                c3.CommandText = @"SELECT artist, COUNT(*) as cnt, SUM(seconds_played) as secs
FROM play_history GROUP BY artist ORDER BY secs DESC LIMIT 10";
                using var r = c3.ExecuteReader();
                while (r.Read())
                {
                    topArtists.Add(new TopStatItem
                    {
                        Title = r.GetString(0),
                        Subtitle = $"{r.GetInt32(1)} plays",
                        PlayCount = r.GetInt32(1),
                        MinutesText = $"{Math.Max(1, r.GetInt32(2) / 60)} min"
                    });
                }
            }
        }
        return (totalPlays, totalSecs / 60, topTracks, topArtists);
    }

    public List<(string Title, string Artist)> GetPersonalizedSeeds(int limit = 20)
    {
        var liked = new List<(string Title, string Artist)>();
        var played = new List<(string Title, string Artist)>();
        var playlist = new List<(string Title, string Artist)>();

        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();

            using (var c1 = conn.CreateCommand())
            {
                c1.CommandText = "SELECT title, artist FROM liked_tracks ORDER BY RANDOM() LIMIT $lim";
                c1.Parameters.AddWithValue("$lim", limit * 2);
                using var r = c1.ExecuteReader();
                while (r.Read()) liked.Add((r.GetString(0), r.GetString(1)));
            }

            using (var c2 = conn.CreateCommand())
            {
                c2.CommandText = @"SELECT title, artist FROM play_history
GROUP BY track_id ORDER BY COUNT(*) DESC, SUM(seconds_played) DESC, MAX(played_utc) DESC LIMIT $lim";
                c2.Parameters.AddWithValue("$lim", limit);
                using var r = c2.ExecuteReader();
                while (r.Read()) played.Add((r.GetString(0), r.GetString(1)));
            }

            using (var c3 = conn.CreateCommand())
            {
                c3.CommandText = "SELECT title, artist FROM playlist_tracks ORDER BY RANDOM() LIMIT $lim";
                c3.Parameters.AddWithValue("$lim", Math.Max(4, limit / 2));
                using var r = c3.ExecuteReader();
                while (r.Read()) playlist.Add((r.GetString(0), r.GetString(1)));
            }
        }

        var seeds = new List<(string Title, string Artist)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TakeFrom(List<(string Title, string Artist)> src, int maxTake)
        {
            int taken = 0;
            foreach (var item in src)
            {
                if (taken >= maxTake || seeds.Count >= limit) break;
                if (string.IsNullOrWhiteSpace(item.Artist) || string.IsNullOrWhiteSpace(item.Title)) continue;
                if (seen.Add($"{item.Artist.ToLowerInvariant()}|{item.Title.ToLowerInvariant()}"))
                {
                    seeds.Add(item);
                    taken++;
                }
            }
        }

        // Weighted blend: 60% Liked Songs, 30% Play History favorites, 10% Saved Playlists
        TakeFrom(liked, Math.Max(1, (int)Math.Ceiling(limit * 0.6)));
        TakeFrom(played, Math.Max(1, (int)Math.Ceiling(limit * 0.3)));
        TakeFrom(playlist, limit - seeds.Count);
        TakeFrom(liked, limit - seeds.Count);
        TakeFrom(played, limit - seeds.Count);

        return seeds;
    }

    public List<(string Title, string Artist)> GetRecentSeedTracks(int limit = 15)
    {
        var seeds = new List<(string Title, string Artist)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using (var c1 = conn.CreateCommand())
            {
                c1.CommandText = "SELECT title, artist FROM play_history ORDER BY played_utc DESC LIMIT $lim";
                c1.Parameters.AddWithValue("$lim", limit * 2);
                using var r = c1.ExecuteReader();
                while (r.Read() && seeds.Count < limit)
                {
                    string t = r.GetString(0), a = r.GetString(1);
                    if (seen.Add($"{a}|{t}")) seeds.Add((t, a));
                }
            }
            if (seeds.Count < limit)
            {
                using var c2 = conn.CreateCommand();
                c2.CommandText = "SELECT title, artist FROM liked_tracks ORDER BY sort_order ASC LIMIT $lim";
                c2.Parameters.AddWithValue("$lim", limit);
                using var r = c2.ExecuteReader();
                while (r.Read() && seeds.Count < limit)
                {
                    string t = r.GetString(0), a = r.GetString(1);
                    if (seen.Add($"{a}|{t}")) seeds.Add((t, a));
                }
            }
        }
        return seeds;
    }
}
