using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace SpotLite.Services;

/// <summary>
/// Ultra-lightweight thumbnail converter: decodes images strictly at 44px width (~8 KB each)
/// with a 64-entry cache cap (~500 KB max) and supports embedded M4A artwork (localart:).
/// </summary>
public sealed class ThumbConverter : IValueConverter
{
    private static readonly object _lock = new();
    private static readonly Dictionary<string, BitmapImage> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> Order = new();
    private const int MaxEntries = 64;

    public static bool Enabled { get; set; } = true;

    public static void ClearCache()
    {
        lock (_lock)
        {
            Cache.Clear();
            Order.Clear();
        }
    }

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (!Enabled) return null;
        if (value is not string url || string.IsNullOrWhiteSpace(url))
            return null;

        bool isHttp = url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        bool isLocalArt = url.StartsWith("localart:", StringComparison.OrdinalIgnoreCase);
        if (!isHttp && !isLocalArt) return null;

        lock (_lock)
        {
            if (Cache.TryGetValue(url, out var cached))
                return cached;
        }

        try
        {
            BitmapImage? bmp = null;
            if (isLocalArt)
            {
                string path = url[9..];
                if (!File.Exists(path)) return null;
                using var tf = TagLib.File.Create(path);
                var pic = tf.Tag.Pictures != null && tf.Tag.Pictures.Length > 0 ? tf.Tag.Pictures[0] : null;
                if (pic == null || pic.Data.Count < 100) return null;
                using var ms = new MemoryStream(pic.Data.Data);
                bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 44;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
            }
            else
            {
                bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(url, UriKind.Absolute);
                bmp.DecodePixelWidth = 44;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                if (bmp.CanFreeze) bmp.Freeze();
            }

            lock (_lock)
            {
                if (!Cache.ContainsKey(url))
                {
                    if (Cache.Count >= MaxEntries && Order.Count > 0)
                    {
                        string oldest = Order.Dequeue();
                        Cache.Remove(oldest);
                    }
                    Cache[url] = bmp;
                    Order.Enqueue(url);
                }
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
