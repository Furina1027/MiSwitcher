using System.IO;
using System.Windows.Media.Imaging;

namespace MiSwitcher.Services;

public sealed class SkinItem
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public string Source { get; init; } = "";   // 来源分组
    public bool IsVideo { get; init; }          // GIF 动图

    public override string ToString() => Name;
}

/// <summary>皮肤库：.ts1/.ts2/.ts8 实质为 GIF 动图（本机逆向确认），扫描后可直接当动态壁纸用。</summary>
public static class SkinStore
{
    private static readonly (string Dir, string Label)[] LegacySkins =
    {
        ("原神三服切换器", "原神皮肤"),
        ("星铁三服切换器", "星铁皮肤"),
        ("绝区零三服切换器", "绝区零皮肤"),
    };

    public static List<SkinItem> Scan()
    {
        var list = new List<SkinItem>();
        // 自带皮肤目录
        var own = AppLayout.SkinDir;
        if (Directory.Exists(own))
            foreach (var f in Directory.EnumerateFiles(own))
                if (IsImage(f))
                    list.Add(new SkinItem
                    {
                        Name = Path.GetFileNameWithoutExtension(f),
                        Path = f,
                        Source = "我的皮肤",
                        IsVideo = IsGif(f),
                    });

        foreach (var (dirName, label) in LegacySkins)
        {
            var dir = Path.Combine(AppLayout.GamesRoot, dirName, "切换器皮肤");
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!IsGif(f)) continue;   // .ts1/.ts2/.ts8 仅接受真实 GIF
                list.Add(new SkinItem
                {
                    Name = Path.GetFileNameWithoutExtension(f),
                    Path = f,
                    Source = label,
                    IsVideo = true,
                });
            }
        }

        return list
            .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(s => s.Source).ThenBy(s => s.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    // 缩略图缓存：每次打开皮肤弹窗都重新解码全部图片（含 GIF）会明显卡顿。
    // 320px 宽约 230KB/张，不设上限的话放上百张皮肤会常驻几十 MB，所以按 FIFO 淘汰。
    private const int ThumbCacheLimit = 64;

    private static readonly Dictionary<string, (DateTime MTime, BitmapSource? Thumb)> ThumbCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> ThumbOrder = new();

    public static BitmapSource? LoadThumb(string file)
    {
        try
        {
            var mtime = File.GetLastWriteTimeUtc(file);
            lock (ThumbCache)
                if (ThumbCache.TryGetValue(file, out var hit) && hit.MTime == mtime)
                    return hit.Thumb;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.DecodePixelWidth = 320;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(file);
            bmp.EndInit();
            bmp.Freeze();

            lock (ThumbCache)
            {
                if (!ThumbCache.ContainsKey(file)) ThumbOrder.Enqueue(file);
                ThumbCache[file] = (mtime, bmp);
                while (ThumbOrder.Count > ThumbCacheLimit)
                    ThumbCache.Remove(ThumbOrder.Dequeue());
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsImage(string f) =>
        f.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
        f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
        f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
        f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);

    private static bool IsGif(string f) => f.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 写进配置时用的形态：位于「背景图」目录下的皮肤只存文件名。
    /// 存绝对路径的话，安装目录换盘或改名之后皮肤会静默失效、直接退回渐变背景。
    /// 旧切换器目录里的皮肤无法相对化，保持绝对路径。
    /// </summary>
    public static string ToStoredPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.TrimEndingDirectorySeparator(AppLayout.SkinDir);
            return full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(full)
                : path;
        }
        catch
        {
            return path;
        }
    }
}
