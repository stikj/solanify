using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SpotLite.Services;

public sealed class TrackItem : INotifyPropertyChanged
{
    private bool _isLiked;
    private bool _isPlaying;
    private bool _isDownloaded;

    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string ThumbnailUrl { get; set; } = "";
    public string SpotifyUrl { get; set; } = "";
    public int DurationMs { get; set; }
    public string? YouTubeVideoId { get; set; }

    public bool IsLiked
    {
        get => _isLiked;
        set { if (_isLiked != value) { _isLiked = value; OnPropertyChanged(); OnPropertyChanged(nameof(HeartGlyph)); } }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (_isPlaying != value) { _isPlaying = value; OnPropertyChanged(); } }
    }

    public bool IsDownloaded
    {
        get => _isDownloaded;
        set { if (_isDownloaded != value) { _isDownloaded = value; OnPropertyChanged(); OnPropertyChanged(nameof(DownloadGlyph)); } }
    }

    public string HeartGlyph => IsLiked ? "♥" : "♡";
    public string DownloadGlyph => IsDownloaded ? "✓" : "↓";

    public string DurationText
    {
        get
        {
            if (DurationMs <= 0) return "--:--";
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class PlaylistItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Owner { get; set; } = "";
    public string ThumbnailUrl { get; set; } = "";
    public int TrackCount { get; set; }
    public string SnapshotId { get; set; } = "";
    public bool IsLocalOnly { get; set; }
    public string Source { get; set; } = "spotify";
    public string ExternalUrl { get; set; } = "";

    public string SubText => TrackCount > 0 ? $"{TrackCount} songs" : (string.IsNullOrWhiteSpace(Owner) ? "Playlist" : Owner);
    public string MetaText => !string.IsNullOrWhiteSpace(Owner) && TrackCount > 0
        ? $"{Owner} • {TrackCount} songs"
        : SubText;
    public string SourceBadge => Source switch
    {
        "spotify" => "SPOTIFY",
        "deezer" => "CATALOG",
        "youtube" => "YOUTUBE",
        _ => "PLAYLIST"
    };
}

public sealed class SearchPageResult
{
    public List<TrackItem> Tracks { get; init; } = new();
    public List<PlaylistItem> Playlists { get; init; } = new();
    public bool HasMoreTracks { get; init; }
    public bool HasMorePlaylists { get; init; }
    public string SourceLabel { get; init; } = "";
}

public sealed class UserProfile
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string AvatarUrl { get; set; } = "";
    public string Product { get; set; } = "free";
}

public sealed class TopStatItem
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public int PlayCount { get; set; }
    public string MinutesText { get; set; } = "";
}
