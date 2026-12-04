using System.IO;
using System.Linq;

namespace MiSwitcher.Services;

/// <summary>
/// 切换日志落盘。切换失败时用户可直接在日志目录取到完整过程，
/// 不必再从界面 TextBlock 里手抄。
/// </summary>
public static class AppLog
{
    private const int KeepFiles = 20;
    private static readonly object Gate = new();
    private static string? _file;

    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MiSwitcher", "logs");

    public static string? CurrentFile => _file;

    private static string EnsureFile()
    {
        if (_file != null) return _file;
        lock (Gate)
        {
            if (_file != null) return _file;
            Directory.CreateDirectory(Dir);
            _file = Path.Combine(Dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
            Prune();
            return _file;
        }
    }

    public static void Write(string line)
    {
        try
        {
            File.AppendAllText(EnsureFile(),
                DateTime.Now.ToString("HH:mm:ss ") + line + Environment.NewLine);
        }
        catch
        {
            // 日志写不进去不能影响主流程
        }
    }

    public static void WriteLines(IEnumerable<string> lines)
    {
        try
        {
            File.AppendAllLines(EnsureFile(),
                lines.Select(l => DateTime.Now.ToString("HH:mm:ss ") + l));
        }
        catch
        {
            // 同上
        }
    }

    /// <summary>只保留最近若干份日志，避免长期堆积。</summary>
    private static void Prune()
    {
        try
        {
            var files = new DirectoryInfo(Dir).EnumerateFiles("*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(KeepFiles);
            foreach (var f in files)
            {
                try { f.Delete(); } catch { /* 单份删不掉不影响 */ }
            }
        }
        catch
        {
            // 目录枚举失败时跳过清理
        }
    }
}
