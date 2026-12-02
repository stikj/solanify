using System;
using System.IO;
using System.Text.Json;

namespace SpotLite.Services;

public sealed class PlayerSettings
{
    public const string DefaultDiscordClientId = "1577587293751869531";
    private const string LegacyDiscordClientId = "1458014647193047042";

    public string SpotifyClientId { get; set; } = "";
    public string DiscordClientId { get; set; } = DefaultDiscordClientId;
    public string DownloadDirectory { get; set; } = AudioResolverService.DefaultDownloadDirectory;
    public bool DiscordRpcEnabled { get; set; } = true;
    public bool MinimizeToTray { get; set; } = false;
    public bool ShuffleEnabled { get; set; } = false;
    public int RepeatMode { get; set; } = 0; // 0 = Off, 1 = All, 2 = One
    public double Volume { get; set; } = 0.80;
    public double PlaybackSpeed { get; set; } = 1.0;
    public float[] EqBands { get; set; } = { 0f, 0f, 0f, 0f, 0f };
    public string EqPreset { get; set; } = "Flat";
    public int SyncIntervalSeconds { get; set; } = 60;

    // Solanify Theme, Single Mode, Gradient & Radio
    public string ViewMode { get; set; } = "Studio"; // "Studio", "Single"
    public bool AlwaysOnTop { get; set; } = false;
    public bool StudioBlurredCoverBg { get; set; } = true;
    public string SingleCoverStyle { get; set; } = "Vinyl"; // "Cover", "Vinyl"
    public string SingleVideoMode { get; set; } = "AutoFrame"; // "Off", "AutoFrame", "AutoBackdrop"
    public string SingleBgMode { get; set; } = "BlurredArt"; // "BlurredArt", "MusicColor", "PinkWhite", "Custom"
    public string ThemeMode { get; set; } = "Dynamic"; // "Dynamic", "Pink", "Custom"
    public bool PinkWhiteGradient { get; set; } = false;
    public string CustomAccentHex { get; set; } = "#FF5FA2";
    public string CustomIconPath { get; set; } = "";
    public string GradientDirection { get; set; } = "Diagonal"; // "Diagonal", "Spotlight", "Vertical", "Solid"
    public double GradientIntensity { get; set; } = 0.72;
    public double BlurBgBrightness { get; set; } = 0.68;
    public double WindowOpacity { get; set; } = 1.0;
    public bool AutoRadioEnabled { get; set; } = true;
    public bool GaplessEnabled { get; set; } = true;
    public double CrossfadeSeconds { get; set; } = 3.0;

    private static string SettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Solanify");

    private static string SettingsPath => Path.Combine(SettingsDir, "settings.json");

    private static string LegacySettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spot-Lite", "settings.json");

    public static PlayerSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath) && File.Exists(LegacySettingsPath))
            {
                Directory.CreateDirectory(SettingsDir);
                File.Copy(LegacySettingsPath, SettingsPath, overwrite: false);
            }

            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var s = JsonSerializer.Deserialize<PlayerSettings>(json);
                if (s != null)
                {
                    if (s.EqBands == null || s.EqBands.Length != 5)
                        s.EqBands = new float[5];
                    if (string.IsNullOrWhiteSpace(s.DiscordClientId) || s.DiscordClientId == LegacyDiscordClientId)
                        s.DiscordClientId = DefaultDiscordClientId;
                    if (string.IsNullOrWhiteSpace(s.DownloadDirectory))
                        s.DownloadDirectory = AudioResolverService.DefaultDownloadDirectory;
                    if (s.ViewMode is not ("Studio" or "Single"))
                        s.ViewMode = "Studio";
                    if (s.SingleCoverStyle is not ("Cover" or "Vinyl"))
                        s.SingleCoverStyle = "Vinyl";
                    if (s.SingleVideoMode is not ("Off" or "AutoFrame" or "AutoBackdrop"))
                        s.SingleVideoMode = "AutoFrame";
                    if (s.SingleBgMode is not ("BlurredArt" or "MusicColor" or "PinkWhite" or "Custom"))
                        s.SingleBgMode = "BlurredArt";
                    if (s.ThemeMode is not ("Dynamic" or "Pink" or "Custom"))
                        s.ThemeMode = "Dynamic";
                    if (string.IsNullOrWhiteSpace(s.CustomAccentHex))
                        s.CustomAccentHex = "#FF5FA2";
                    if (s.GradientDirection is not ("Diagonal" or "Spotlight" or "Vertical" or "Solid"))
                        s.GradientDirection = "Diagonal";
                    s.GradientIntensity = Math.Clamp(s.GradientIntensity, 0.0, 1.0);
                    s.BlurBgBrightness = Math.Clamp(s.BlurBgBrightness, 0.25, 0.95);
                    s.WindowOpacity = Math.Clamp(s.WindowOpacity, 0.78, 1.0);
                    s.CrossfadeSeconds = Math.Clamp(s.CrossfadeSeconds, 0.0, 6.0);
                    return s;
                }
            }
        }
        catch (Exception ex) { AppLogger.Log("Settings.Load", ex); }
        return new PlayerSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex) { AppLogger.Log("Settings.Save", ex); }
    }
}
