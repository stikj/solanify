using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SpotLite.Services;

public static class IconHelper
{
    public static string CustomIconDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Solanify");

    public static string CustomPngPath => Path.Combine(CustomIconDir, "custom-icon.png");
    public static string CustomIcoPath => Path.Combine(CustomIconDir, "custom-icon.ico");

    public static (string PngPath, string IcoPath) SaveCustomIcon(string sourceImagePath)
    {
        Directory.CreateDirectory(CustomIconDir);

        using var raw = Image.FromFile(sourceImagePath);
        int cropSide = Math.Min(raw.Width, raw.Height);
        int cx = (raw.Width - cropSide) / 2;
        int cy = (raw.Height - cropSide) / 2;

        using var square = new Bitmap(256, 256, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(square))
        {
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(raw, new Rectangle(0, 0, 256, 256), new Rectangle(cx, cy, cropSide, cropSide), GraphicsUnit.Pixel);
        }

        square.Save(CustomPngPath, ImageFormat.Png);
        WritePngWrappedIco(square, CustomIcoPath);
        return (CustomPngPath, CustomIcoPath);
    }

    public static void ClearCustomIcon()
    {
        try { if (File.Exists(CustomPngPath)) File.Delete(CustomPngPath); } catch { }
        try { if (File.Exists(CustomIcoPath)) File.Delete(CustomIcoPath); } catch { }
    }

    public static (BitmapImage? WpfImage, Icon? TrayIcon) LoadAppIcons(string? customPngPath)
    {
        if (!string.IsNullOrWhiteSpace(customPngPath) && File.Exists(customPngPath))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(customPngPath);
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                }

                Icon? ico = null;
                if (File.Exists(CustomIcoPath))
                {
                    byte[] icoBytes = File.ReadAllBytes(CustomIcoPath);
                    using var ims = new MemoryStream(icoBytes);
                    ico = new Icon(ims);
                }
                else
                {
                    using var bms = new MemoryStream(bytes);
                    using var dBmp = new Bitmap(bms);
                    using var small = new Bitmap(dBmp, new System.Drawing.Size(32, 32));
                    IntPtr hIcon = small.GetHicon();
                    ico = (Icon)Icon.FromHandle(hIcon).Clone();
                }

                return (bmp, ico);
            }
            catch (Exception ex)
            {
                AppLogger.Log("IconHelper.LoadCustom", ex);
            }
        }

        BitmapImage? defBmp = null;
        Icon? defIco = null;
        try
        {
            defBmp = new BitmapImage(new Uri("pack://application:,,,/Assets/solanify-icon.png", UriKind.Absolute));
            defBmp.Freeze();
        }
        catch { }
        try
        {
            var sri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/solanify.ico", UriKind.Absolute));
            if (sri != null)
            {
                using (sri.Stream) defIco = new Icon(sri.Stream);
            }
        }
        catch { }

        return (defBmp, defIco ?? SystemIcons.Application);
    }

    private static void WritePngWrappedIco(Bitmap bmp256, string icoPath)
    {
        using var pngMs = new MemoryStream();
        bmp256.Save(pngMs, ImageFormat.Png);
        byte[] pngData = pngMs.ToArray();

        using var fs = new FileStream(icoPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        // ICONDIR header (6 bytes)
        bw.Write((short)0);
        bw.Write((short)1); // type = ICO
        bw.Write((short)1); // 1 image
        // ICONDIRENTRY (16 bytes)
        bw.Write((byte)0); // 256px
        bw.Write((byte)0); // 256px
        bw.Write((byte)0);
        bw.Write((byte)0);
        bw.Write((short)1);
        bw.Write((short)32);
        bw.Write(pngData.Length);
        bw.Write(22); // offset right after 6 + 16 header
        bw.Write(pngData);
    }
}
