using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using MiSwitcher.Models;

namespace MiSwitcher.Services;

public sealed class GameSettings
{
    public string GamePath { get; set; } = "";
    public string PackPath { get; set; } = "";
    public string SkinFile { get; set; } = "";
    public double SkinOpacity { get; set; } = 0.78;
}

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _saveGate = new();
    private readonly object _writeGate = new();
    private Timer? _saveTimer;
    private string? _pendingJson;

    public string CurrentGameId { get; set; } = "genshin";
    // 默认皮肤为安装包内置的芙芙背景（相对文件名，FillDefaults 时解析为绝对路径）
    public string SkinFile { get; set; } = "芙芙·当前背景.png";
    public double SkinOpacity { get; set; } = 0.72;
    public Dictionary<string, GameSettings> Games { get; set; } = new();
    public bool ShowLog { get; set; } = true;

    /// <summary>
    /// 跨区（国服 ↔ 国际服）切换时清掉目标镜像未提供的 Persistent。默认关闭：
    /// 保留残留能省掉重新下载热更，只有遇到 4214 之类的身份残留问题时才需要打开。
    /// </summary>
    public bool CleanPersistentOnRegionSwitch { get; set; }

    [JsonIgnore]
    public static string FilePath { get; } = Path.Combine(AppContext.BaseDirectory, "config.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions);
                if (s != null)
                {
                    s.Games ??= new();
                    s.FillDefaults();
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            // 配置损坏时先备份，避免用户路径被下一次保存覆盖后无法找回
            AppLog.Write("读取配置失败，已备份并回退默认值：" + ex.Message);
            TryBackupCorrupt();
        }
        var fresh = new AppSettings();
        fresh.FillDefaults();
        return fresh;
    }

    /// <summary>
    /// 安排一次延迟保存。滑杆拖动、切游戏等高频调用只序列化一次，
    /// 500ms 内合并为一次磁盘写入；退出或点「保存」时用 Flush 立即落盘。
    /// </summary>
    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, JsonOptions);
            lock (_saveGate)
            {
                _pendingJson = json;
                _saveTimer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
                _saveTimer.Change(500, Timeout.Infinite);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("保存配置失败：" + ex.Message);
        }
    }

    /// <summary>立即把挂起的配置写入磁盘（退出程序、设置页保存时调用）。</summary>
    public void Flush()
    {
        string? json;
        lock (_saveGate)
        {
            _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            json = _pendingJson;
            _pendingJson = null;
        }
        if (json == null) return;

        lock (_writeGate)
        {
            try
            {
                WriteAtomic(json);
            }
            catch (Exception ex)
            {
                // 写不进去不该让程序崩（安装目录只读 / 杀软拦截 / 权限不足）。
                AppLog.Write("保存配置失败：" + ex.Message);
            }
        }
    }

    private static void WriteAtomic(string json)
    {
        var tmp = FilePath + ".tmp";
        try
        {
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 忽略清理失败 */ }
            throw;
        }
    }

    private static void TryBackupCorrupt()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var bak = FilePath + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Move(FilePath, bak, overwrite: true);
        }
        catch
        {
            // 备份失败不阻断启动
        }
    }

    public GameSettings Game(string id)
    {
        Games ??= new();
        if (!Games.TryGetValue(id, out var gs))
        {
            gs = new GameSettings();
            Games[id] = gs;
        }
        return gs;
    }

    /// <summary>用旧切换器的 konfig.ini / xonfig.ini 与目录约定补默认值。</summary>
    private void FillDefaults()
    {
        var root = AppLayout.AppDir;
        var parent = AppLayout.GamesRoot;

        // 相对文件名（默认皮肤）按程序目录下的「背景图」文件夹解析；文件不存在则回退渐变背景
        if (!string.IsNullOrWhiteSpace(SkinFile) && !Path.IsPathRooted(SkinFile))
        {
            var resolved = Path.Combine(AppLayout.SkinDir, SkinFile);
            SkinFile = File.Exists(resolved) ? resolved : "";
        }

        foreach (var g in GameCatalog.Games)
        {
            var gs = Game(g.Id);
            var oldDir = Path.Combine(parent, g.DefaultPackDir);

            if (string.IsNullOrWhiteSpace(gs.GamePath))
            {
                // 1) 旧切换器配置文件 2) 旧切换器所在目录同名约定
                var legacy = Path.Combine(oldDir, g.LegacyConfigFile);
                var p = IniFile.ReadValue(legacy, "游戏配置", g.LegacyConfigPathKey);
                gs.GamePath = (string.IsNullOrWhiteSpace(p) || !Directory.Exists(p)) ? "" : p;
            }

            if (string.IsNullOrWhiteSpace(gs.PackPath))
                // 默认使用程序目录下的「资源替换包\<游戏>」文件夹（安装程序会创建），内容可自行更换
                gs.PackPath = Path.Combine(AppLayout.PacksRoot, g.PackFolderName);
        }
    }
}
