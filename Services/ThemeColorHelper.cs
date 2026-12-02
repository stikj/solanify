using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SpotLite.Services;

public static class ThemeColorHelper
{
    public static readonly Color DefaultPink = Color.FromRgb(0xFF, 0x5F, 0xA2);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };

    public static Color ParseHex(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        try
        {
            var obj = ColorConverter.ConvertFromString(s);
            if (obj is Color c) return c;
        }
        catch { }
        return fallback;
    }

    public static async Task<(BitmapSource? Cover, BitmapSource? BlurredBg, Color Accent)> LoadArtworkBundleAsync(string? imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl))
            return (null, null, DefaultPink);

        try
        {
            byte[]? bytes = null;
            if (imageUrl.StartsWith("localart:", StringComparison.OrdinalIgnoreCase))
            {
                string path = imageUrl[9..];
                if (File.Exists(path))
                {
                    using var tf = TagLib.File.Create(path);
                    if (tf.Tag.Pictures != null && tf.Tag.Pictures.Length > 0 && tf.Tag.Pictures[0].Data.Count > 100)
                        bytes = tf.Tag.Pictures[0].Data.Data;
                }
            }
            else if (imageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                bytes = await Http.GetByteArrayAsync(imageUrl);
            }

            if (bytes == null || bytes.Length < 100)
                return (null, null, DefaultPink);

            // 1. Crisp Cover (268px - exact Single Mode size for lower RAM)
            BitmapImage cover;
            using (var ms = new MemoryStream(bytes))
            {
                cover = new BitmapImage();
                cover.BeginInit();
                cover.CacheOption = BitmapCacheOption.OnLoad;
                cover.DecodePixelWidth = 268;
                cover.StreamSource = ms;
                cover.EndInit();
                cover.Freeze();
            }

            // 2. Lightweight pre-blurred backdrop (64x64 3-pass separable blur + saturation lift)
            BitmapSource blurredBg = BuildSoftBlurBackdrop(bytes);

            // 3. Dominant vibrant accent color
            Color accent = ExtractDominantColorFromBitmap(cover);
            return (cover, blurredBg, accent);
        }
        catch
        {
            return (null, null, DefaultPink);
        }
    }

    public static async Task<Color> ExtractDominantColorAsync(string? imageUrl)
    {
        var (_, _, accent) = await LoadArtworkBundleAsync(imageUrl);
        return accent;
    }

    private static BitmapSource BuildSoftBlurBackdrop(byte[] bytes)
    {
        const int sz = 64;
        using var ms = new MemoryStream(bytes);
        var small = new BitmapImage();
        small.BeginInit();
        small.CacheOption = BitmapCacheOption.OnLoad;
        small.DecodePixelWidth = sz;
        small.DecodePixelHeight = sz;
        small.StreamSource = ms;
        small.EndInit();
        small.Freeze();

        var formatted = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
        int w = formatted.PixelWidth;
        int h = formatted.PixelHeight;
        int stride = w * 4;
        byte[] src = new byte[stride * h];
        byte[] tmp = new byte[stride * h];
        byte[] dst = new byte[stride * h];
        formatted.CopyPixels(src, stride, 0);

        for (int pass = 0; pass < 3; pass++)
        {
            // Horizontal pass (radius 3)
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int sumB = 0, sumG = 0, sumR = 0, cnt = 0;
                    for (int dx = -3; dx <= 3; dx++)
                    {
                        int nx = Math.Clamp(x + dx, 0, w - 1);
                        int idx = row + nx * 4;
                        sumB += src[idx];
                        sumG += src[idx + 1];
                        sumR += src[idx + 2];
                        cnt++;
                    }
                    int o = row + x * 4;
                    tmp[o] = (byte)(sumB / cnt);
                    tmp[o + 1] = (byte)(sumG / cnt);
                    tmp[o + 2] = (byte)(sumR / cnt);
                    tmp[o + 3] = 255;
                }
            }

            // Vertical pass (radius 3)
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int sumB = 0, sumG = 0, sumR = 0, cnt = 0;
                    for (int dy = -3; dy <= 3; dy++)
                    {
                        int ny = Math.Clamp(y + dy, 0, h - 1);
                        int idx = ny * stride + x * 4;
                        sumB += tmp[idx];
                        sumG += tmp[idx + 1];
                        sumR += tmp[idx + 2];
                        cnt++;
                    }
                    int o = y * stride + x * 4;
                    dst[o] = (byte)(sumB / cnt);
                    dst[o + 1] = (byte)(sumG / cnt);
                    dst[o + 2] = (byte)(sumR / cnt);
                    dst[o + 3] = 255;
                }
            }
            Buffer.BlockCopy(dst, 0, src, 0, src.Length);
        }

        // Gentle 1.22x saturation lift so cover colors stay rich and vibrant
        for (int i = 0; i < src.Length; i += 4)
        {
            double b = src[i];
            double g = src[i + 1];
            double r = src[i + 2];
            double luma = 0.299 * r + 0.587 * g + 0.114 * b;
            src[i] = (byte)Math.Clamp(luma + (b - luma) * 1.22, 0, 255);
            src[i + 1] = (byte)Math.Clamp(luma + (g - luma) * 1.22, 0, 255);
            src[i + 2] = (byte)Math.Clamp(luma + (r - luma) * 1.22, 0, 255);
            src[i + 3] = 255;
        }

        var wb = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, src, stride);
        wb.Freeze();
        return wb;
    }

    public static Brush BuildCoverMatchedScrim(Color accent, double blurBrightness)
    {
        double b = Math.Clamp(blurBrightness, 0.25, 0.95);
        double scrimScale = 1.15 - b * 0.65; // brighter art -> lighter scrim
        byte tr = (byte)Math.Clamp(accent.R * 0.16, 4, 48);
        byte tg = (byte)Math.Clamp(accent.G * 0.16, 4, 48);
        byte tb = (byte)Math.Clamp(accent.B * 0.18, 6, 54);

        byte a0 = (byte)Math.Clamp(40 * scrimScale, 16, 90);
        byte a1 = (byte)Math.Clamp(108 * scrimScale, 55, 160);
        byte a2 = (byte)Math.Clamp(212 * Math.Max(0.75, scrimScale), 150, 232);

        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(a0, tr, tg, tb), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(a1, tr, tg, tb), 0.52));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(a2, (byte)(tr / 2), (byte)(tg / 2), (byte)(tb / 2)), 1.0));
        return brush;
    }

    private static Color ExtractDominantColorFromBitmap(BitmapSource bmp)
    {
        var formatted = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        int w = formatted.PixelWidth;
        int h = formatted.PixelHeight;
        int stride = w * 4;
        byte[] pixels = new byte[stride * h];
        formatted.CopyPixels(pixels, stride, 0);

        // Sample every 4th pixel for speed
        long sumR = 0, sumG = 0, sumB = 0, count = 0;
        for (int i = 0; i < pixels.Length; i += 16)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            byte a = pixels[i + 3];
            if (a < 180) continue;

            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            if (max < 42 || min > 225) continue;
            int sat = max - min;
            int weight = 1 + (sat / 24);
            sumR += r * weight;
            sumG += g * weight;
            sumB += b * weight;
            count += weight;
        }

        if (count == 0) return DefaultPink;
        byte ar = (byte)Math.Clamp(sumR / count, 0, 255);
        byte ag = (byte)Math.Clamp(sumG / count, 0, 255);
        byte ab = (byte)Math.Clamp(sumB / count, 0, 255);

        double luma = 0.299 * ar + 0.587 * ag + 0.114 * ab;
        if (luma < 118)
        {
            double boost = 118.0 / Math.Max(30.0, luma);
            ar = (byte)Math.Clamp(ar * boost, 0, 255);
            ag = (byte)Math.Clamp(ag * boost, 0, 255);
            ab = (byte)Math.Clamp(ab * boost, 0, 255);
        }
        return Color.FromRgb(ar, ag, ab);
    }

    public static Brush BuildAmbientGradient(Color accent, bool pinkWhiteMix, string direction = "Diagonal", double intensity = 0.72)
    {
        intensity = Math.Clamp(intensity, 0.0, 1.0);

        if (direction == "Solid")
        {
            Color baseSolid = pinkWhiteMix ? Color.FromRgb(26, 17, 29) : Color.FromRgb(11, 13, 17);
            byte alpha = (byte)(65 * intensity);
            return new SolidColorBrush(BlendOver(baseSolid, Color.FromArgb(alpha, accent.R, accent.G, accent.B)));
        }

        var (start, end) = direction switch
        {
            "Spotlight" => (new Point(0.5, 0.0), new Point(0.5, 1.0)),
            "Vertical" => (new Point(0.0, 0.0), new Point(0.0, 1.0)),
            _ => (new Point(0.0, 0.0), new Point(1.0, 1.0))
        };

        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };

        if (pinkWhiteMix)
        {
            Color deepBase = Color.FromRgb(22, 16, 26);
            byte a1 = (byte)(155 * Math.Max(0.35, intensity));
            byte a2 = (byte)(100 * Math.Max(0.35, intensity));
            byte a3 = (byte)(72 * Math.Max(0.35, intensity));
            brush.GradientStops.Add(new GradientStop(BlendOver(deepBase, Color.FromArgb(a1, accent.R, accent.G, accent.B)), 0.0));
            brush.GradientStops.Add(new GradientStop(BlendOver(deepBase, Color.FromArgb(a2, 255, 194, 224)), 0.52));
            brush.GradientStops.Add(new GradientStop(BlendOver(deepBase, Color.FromArgb(a3, 255, 245, 250)), 1.0));
            return brush;
        }

        Color baseBg = Color.FromRgb(11, 13, 17);
        byte g1Alpha = (byte)(110 * intensity);
        byte g2Alpha = (byte)(40 * intensity);
        brush.GradientStops.Add(new GradientStop(BlendOver(baseBg, Color.FromArgb(g1Alpha, accent.R, accent.G, accent.B)), 0.0));
        brush.GradientStops.Add(new GradientStop(BlendOver(baseBg, Color.FromArgb(g2Alpha, accent.R, accent.G, accent.B)), 0.45));
        brush.GradientStops.Add(new GradientStop(baseBg, 1.0));
        return brush;
    }

    private static Color BlendOver(Color bg, Color fg)
    {
        double a = fg.A / 255.0;
        byte r = (byte)Math.Clamp(fg.R * a + bg.R * (1 - a), 0, 255);
        byte g = (byte)Math.Clamp(fg.G * a + bg.G * (1 - a), 0, 255);
        byte b = (byte)Math.Clamp(fg.B * a + bg.B * (1 - a), 0, 255);
        return Color.FromRgb(r, g, b);
    }
}
