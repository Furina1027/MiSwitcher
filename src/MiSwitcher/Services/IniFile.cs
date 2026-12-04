using System.IO;
using System.Text;

namespace MiSwitcher.Services;

/// <summary>极简 INI 读取/改写，兼容 GBK 与 UTF-8（旧切换器配置为 GBK）。</summary>
public static class IniFile
{
    static IniFile()
    {
        // .NET Core 起默认不带代码页编码，Encoding.GetEncoding("GBK") 会直接抛
        // ArgumentException。旧切换器配置与替换包 版本号.ini 都是 GBK，这里自给自足
        // 注册一次，避免任何调用入口（App.OnStartup 之外的任务/测试）忘注册就崩。
        // App.OnStartup 也注册过一次，重复注册无害。
        try { System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance); }
        catch { /* 平台不支持时忽略，GBK 文件会走解码失败路径返回 null */ }
    }

    /// <summary>
    /// 读取指定节中的键值。三级回退，保证历史 ini 仍可读：
    ///   1. 目标节内最后一次出现（节名大小写不敏感——Windows INI 语义下
    ///      [general] 与 [General] 是同一节；同键多次出现取最后，即"后写覆盖"）
    ///   2. 不在任何节内的裸键
    ///   3. 文件中任意位置的第一个匹配（旧行为，兜底节名拼写不一致的老配置）
    /// </summary>
    /// <remarks>
    /// 为什么必须区分节：米哈游启动器升级游戏时是在 config.ini 末尾追加
    /// [General] 段写新 game_version，旧值原样留在 [general] 段。旧实现跳过节行
    /// 后全文取第一个匹配，读到的是升级前的旧版本号，导致界面显示游戏 4.5.0 /
    /// 替换包 4.6.0，切换时误报「版本不一致」。
    /// </remarks>
    public static string? ReadValue(string file, string section, string key)
    {
        if (!File.Exists(file)) return null;
        string? inSection = null;   // 目标节内的值（多次出现取最后一次）
        string? loose = null;       // 节外的裸键
        string? anywhere = null;    // 其他节中的第一个匹配
        var current = "";
        foreach (var raw in ReadAllLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            if (line.StartsWith('['))
            {
                current = line.Trim('[', ']').Trim();
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var k = line[..eq].Trim();
            if (!string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) continue;
            var v = line[(eq + 1)..].Trim().Trim('"');
            if (current.Equals(section, StringComparison.OrdinalIgnoreCase))
                inSection = v;
            else if (current.Length == 0)
                loose ??= v;
            else
                anywhere ??= v;
        }
        return inSection ?? loose ?? anywhere;
    }

    /// <summary>改写 [general] 节中的指定键（不存在则追加），保留其余内容。</summary>
    public static void WriteValues(string file, string section, IEnumerable<KeyValuePair<string, string>> updates)
    {
        var lines = File.Exists(file)
            ? ReadAllLines(file).ToList()
            : new List<string>();

        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in updates) wanted[kv.Key] = kv.Value;

        var currentSection = "";
        var sectionFound = false;
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var t = line.Trim();
            if (t.StartsWith('['))
            {
                if (currentSection.Equals(section, StringComparison.OrdinalIgnoreCase) && wanted.Count > handled.Count)
                {
                    // 该节结束仍未覆盖全部键 → 在节尾补齐
                    foreach (var kv in wanted)
                        if (handled.Add(kv.Key))
                            lines.Insert(i++, $"{kv.Key}={kv.Value}");
                }
                currentSection = t.Trim('[', ']').Trim();
                if (currentSection.Equals(section, StringComparison.OrdinalIgnoreCase)) sectionFound = true;
                continue;
            }
            var eq = t.IndexOf('=');
            if (eq <= 0) continue;
            var key = t[..eq].Trim();
            if (currentSection.Equals(section, StringComparison.OrdinalIgnoreCase) && wanted.TryGetValue(key, out var val))
            {
                lines[i] = $"{key}={val}";
                handled.Add(key);
            }
        }
        if (!sectionFound) lines.Add($"[{section}]");
        foreach (var kv in wanted)
            if (handled.Add(kv.Key))
                lines.Add($"{kv.Key}={kv.Value}");

        File.WriteAllText(file, string.Join(Environment.NewLine, lines) + Environment.NewLine, Encoding.UTF8);
    }

    private static string[] ReadAllLines(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var text = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : TryDecode(bytes, Encoding.UTF8) ?? TryDecode(bytes, Encoding.GetEncoding("GBK")) ?? Encoding.Default.GetString(bytes);
        return text.Replace("\r\n", "\n").Split('\n');
    }

    private static string? TryDecode(byte[] bytes, Encoding enc)
    {
        try
        {
            var s = enc.GetString(bytes);
            // 回读校验，避免把 GBK 当 UTF-8 解出乱码
            var round = enc.GetBytes(s);
            return round.AsSpan().SequenceEqual(bytes) ? s : null;
        }
        catch
        {
            return null;
        }
    }
}
