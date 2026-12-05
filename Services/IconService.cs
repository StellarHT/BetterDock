using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Dock2.Interop;

namespace Dock2.Services;

/// <summary>从可执行文件提取 48x48 图标，失败时生成字母占位图标。</summary>
public sealed class IconService
{
    private readonly Dictionary<string, ImageSource> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ImageSource GetIcon(string? pathOrTarget, string fallbackName)
    {
        if (string.IsNullOrWhiteSpace(pathOrTarget))
        {
            return GetFallback(fallbackName);
        }

        string key = pathOrTarget;
        if (_cache.TryGetValue(key, out ImageSource? cached))
        {
            return cached;
        }

        ImageSource result = TryExtract(pathOrTarget) ?? GetFallback(fallbackName);
        _cache[key] = result;
        return result;
    }

    private static ImageSource? TryExtract(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;

            // UWP（设置、计算器等）：优先使用包清单里的 Logo。exe 内嵌图标往往是旧版（Win10）样式。
            ImageSource? packageLogo = TryPackageLogo(path);
            if (packageLogo is not null) return packageLogo;

            var phicon = new IntPtr[1];
            var piconid = new uint[1];
            uint count = NativeMethods.PrivateExtractIcons(path, 0, 48, 48, phicon, piconid, 1, 0);
            if (count > 0 && phicon[0] != IntPtr.Zero)
            {
                ImageSource source = ToImageSource(phicon[0]);
                NativeMethods.DestroyIcon(phicon[0]);
                return source;
            }

            var info = new NativeMethods.SHFILEINFO();
            IntPtr r = NativeMethods.SHGetFileInfo(path, 0, ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.SHFILEINFO>(),
                NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON);
            if (r != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                ImageSource source = ToImageSource(info.hIcon);
                NativeMethods.DestroyIcon(info.hIcon);
                return source;
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    /// <summary>读取打包应用 AppxManifest.xml 中声明的 Logo，并优先选择高分辨率变体。</summary>
    private static ImageSource? TryPackageLogo(string exePath)
    {
        try
        {
            string? root = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(root)) return null;

            string manifestPath = Path.Combine(root, "AppxManifest.xml");
            if (!File.Exists(manifestPath)) return null;

            XDocument document = XDocument.Load(manifestPath);
            string? logo = document.Descendants()
                .Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "Square44x44Logo", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            logo ??= document.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Logo", StringComparison.OrdinalIgnoreCase))
                ?.Value;

            if (string.IsNullOrWhiteSpace(logo)) return null;

            string fullPath = Path.Combine(root, logo.Replace('/', '\\'));
            string? best = FindBestLogoVariant(fullPath);
            if (best is null) return null;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(best, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindBestLogoVariant(string logoPath)
    {
        string? folder = Path.GetDirectoryName(logoPath);
        if (string.IsNullOrEmpty(folder)) return null;

        string baseName = Path.GetFileNameWithoutExtension(logoPath);
        string extension = Path.GetExtension(logoPath);

        foreach (int size in new[] { 256, 200, 150, 144, 128, 96, 80, 64, 48, 44, 40, 32, 24, 20, 16 })
        {
            string candidate = Path.Combine(folder, $"{baseName}.targetsize-{size}{extension}");
            if (File.Exists(candidate)) return candidate;
        }

        return File.Exists(logoPath) ? logoPath : null;
    }

    private static ImageSource ToImageSource(IntPtr hIcon)
    {
        BitmapSource bitmap = Imaging.CreateBitmapSourceFromHIcon(
            hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        bitmap.Freeze();
        return bitmap;
    }

    private ImageSource GetFallback(string name)
    {
        string key = "fallback:" + name;
        if (_cache.TryGetValue(key, out ImageSource? cached))
        {
            return cached;
        }

        string initial = string.IsNullOrWhiteSpace(name) ? "?" : name[..1].ToUpper(CultureInfo.CurrentCulture);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x4B)), null, new Rect(0, 0, 64, 64), 14, 14);
            var text = new FormattedText(initial, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI Semibold"), 30, Brushes.White, 1.0);
            dc.DrawText(text, new Point((64 - text.Width) / 2, (64 - text.Height) / 2));
        }

        var bitmap = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        _cache[key] = bitmap;
        return bitmap;
    }
}
