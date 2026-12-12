using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Absentia.Core;

namespace Absentia.App.Mvvm;

/// <summary>
/// 背景渲染用的画刷 / 图片加载（带缓存）。
/// 放在视图层而不是 ViewModel：这些都是 WPF 对象，Core 里不该出现它们。
/// </summary>
public static class BackgroundVisuals
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Brush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, ImageSource?> ImageCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>#RRGGBB / #AARRGGBB（也接受不带 # 的写法）→ 冻结的纯色画刷；不合法退回遮罩底色。</summary>
    public static Brush SolidBrush(string? hex)
    {
        var normalized = LockScreenBackground.NormalizeColor(hex);

        lock (Gate)
        {
            if (BrushCache.TryGetValue(normalized, out var cached))
                return cached;
        }

        var text = normalized.StartsWith('#') ? normalized : "#" + normalized;
        Brush brush;
        try
        {
            brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(text)!);
            brush.Freeze();
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or NullReferenceException)
        {
            brush = Brushes.Transparent;
        }

        lock (Gate)
        {
            BrushCache[normalized] = brush;
        }

        return brush;
    }

    /// <summary>
    /// 加载背景图片。同一个路径 + 同一个修改时间只解码一次（编辑器里拖滑块会反复求值，
    /// 每次都读盘解码会让属性面板卡住）；文件换了 / 改过了会自动重新加载。
    /// 失败（路径不存在、解码失败、格式不支持）返回 null，调用方退回纯色。
    /// </summary>
    public static ImageSource? LoadImage(string? path)
    {
        var resolved = LockScreenBackground.ResolveImagePath(new LockScreenComponent
        {
            Kind = ComponentKind.Background,
            BackgroundMode = BackgroundMode.Image,
            BackgroundImagePath = path,
        });
        if (resolved is null)
            return null;

        string key;
        try
        {
            key = resolved + "|" + File.GetLastWriteTimeUtc(resolved).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        lock (Gate)
        {
            if (ImageCache.TryGetValue(key, out var cached))
                return cached;
        }

        ImageSource? image = null;
        try
        {
            using var stream = File.OpenRead(resolved);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;      // 读完就断开文件，不长期占用
            // 不要设 CreateOptions.IgnoreImageCache：StreamSource 模式下 WPF 的图片缓存需要
            // UriSource 当 key，否则 EndInit() 抛 ArgumentNullException("key")（本机实测）。
            // 缓存由本类按「路径 + 修改时间」自己做。
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();                                     // Freeze 后可以跨线程 / 被多窗口共用
            image = bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or FileFormatException or ArgumentException or InvalidOperationException)
        {
            Log.Warn($"背景图片加载失败：{resolved} - {ex.Message}");
            image = null;
        }

        lock (Gate)
        {
            ImageCache[key] = image;
        }

        return image;
    }

    /// <summary>测试 / 调试用：清空缓存。</summary>
    public static void ClearCache()
    {
        lock (Gate)
        {
            BrushCache.Clear();
            ImageCache.Clear();
        }
    }
}
