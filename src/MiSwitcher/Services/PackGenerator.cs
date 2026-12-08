using System.Diagnostics;
using System.IO;
using System.Text;

namespace MiSwitcher.Services;

public sealed record PythonProbe(bool Available, string? Version, bool HasZstandard, string Message)
{
    /// <summary>能真正跑起来：找得到解释器，且 zstandard 可用。</summary>
    public bool Ready => Available && HasZstandard;
}

public sealed class PackGenOptions
{
    /// <summary>gen_pack.py 的游戏 ID（hk4e / hkrpg / nap / hyg）。</summary>
    public IReadOnlyList<string> Games { get; init; } = Array.Empty<string>();
    public string Side { get; init; } = "both";
    public bool DryRun { get; init; }
    public string? Proxy { get; init; }
    public bool NoProxy { get; init; }
}

public interface IPackGenerator
{
    string? ScriptPath { get; }
    Task<PythonProbe> ProbeAsync(CancellationToken ct = default);
    Task<int> RunAsync(PackGenOptions options, Action<string> onLine, CancellationToken ct);
}

/// <summary>
/// gen_pack.py 的宿主：负责探测 Python 环境、拼参数、把脚本的 stdout/stderr 逐行转回界面。
/// 脚本本身的下载与校验逻辑一行未改，GUI 只做壳 —— 替换包生成涉及 protobuf 解码、
/// chunk 偏移重组与 MD5 校验，任何一点改写错了都很难排查。
/// </summary>
public sealed class PackGenerator : IPackGenerator
{
    // py 启动器要带 -3 才不会落到已停更的 Python 2 上
    private static readonly (string Exe, string[] Prefix)[] Candidates =
    {
        ("python", Array.Empty<string>()),
        ("python3", Array.Empty<string>()),
        ("py", new[] { "-3" }),
    };

    private (string Exe, string[] Prefix)? _resolved;

    public string? ScriptPath { get; }

    public PackGenerator() => ScriptPath = LocateScript();

    /// <summary>
    /// 安装后脚本在 &lt;安装目录&gt;\tools\；从源码运行时在仓库根的 tools\，
    /// 所以沿目录树向上找，不能只看 AppDir 一层。
    /// </summary>
    private static string? LocateScript()
    {
        var dir = new DirectoryInfo(AppLayout.AppDir);
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tools", "gen_pack.py");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public async Task<PythonProbe> ProbeAsync(CancellationToken ct = default)
    {
        if (ScriptPath == null)
            return new PythonProbe(false, null, false,
                $"未找到 gen_pack.py（期望位置：{Path.Combine(AppLayout.AppDir, "tools")}）");

        var found = await ResolveAsync(ct);
        if (found == null)
            return new PythonProbe(false, null, false,
                "未检测到 Python。请安装 Python 3.10+ 并勾选「Add to PATH」，或把 python.exe 所在目录加入 PATH 后重启本程序。");

        var (exe, prefix) = found.Value;
        var version = (await CaptureAsync(exe, Concat(prefix, "--version"), ct) ?? "").Trim();
        var zstd = await CaptureAsync(exe, Concat(prefix, "-c", "import zstandard"), ct);

        return zstd != null
            ? new PythonProbe(true, version, true, $"Python 就绪（{version}），zstandard 可用")
            : new PythonProbe(true, version, false,
                $"检测到 {version}，但缺少 zstandard。请执行：pip install zstandard");
    }

    public async Task<int> RunAsync(PackGenOptions options, Action<string> onLine, CancellationToken ct)
    {
        if (ScriptPath == null) throw new InvalidOperationException("未找到 gen_pack.py");
        var found = await ResolveAsync(ct) ?? throw new InvalidOperationException("未检测到可用的 Python");

        var (exe, prefix) = found;
        var args = new List<string>(prefix) { "-u", ScriptPath, "--games", string.Join(",", options.Games), "--side", options.Side };
        if (options.DryRun) args.Add("--dry-run");
        if (!string.IsNullOrWhiteSpace(options.Proxy)) { args.Add("--proxy"); args.Add(options.Proxy); }
        if (options.NoProxy) args.Add("--no-proxy");

        var psi = CreateStartInfo(exe, args);
        psi.WorkingDirectory = Path.GetDirectoryName(ScriptPath)!;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Python 进程");
        var pumps = Task.WhenAll(
            PumpAsync(proc.StandardOutput, onLine, ct),
            PumpAsync(proc.StandardError, onLine, ct));

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // python 会派生线程池下载 chunk，只杀父进程会留下一堆孤儿线程继续写盘
            try { proc.Kill(true); } catch { /* 已退出 */ }
            // 输出管道随进程结束而关闭，读取任务会因为取消而抛 OCE；
            // 这里一并吃掉，避免留下未观察的任务异常
            try { await pumps; } catch { /* 已取消 */ }
            throw;
        }

        await pumps;
        return proc.ExitCode;
    }

    private async Task<(string Exe, string[] Prefix)?> ResolveAsync(CancellationToken ct)
    {
        if (_resolved != null) return _resolved;
        foreach (var (exe, prefix) in Candidates)
        {
            if (await CaptureAsync(exe, Concat(prefix, "--version"), ct) != null)
            {
                _resolved = (exe, prefix);
                return _resolved;
            }
        }
        return null;
    }

    private static async Task<string?> CaptureAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(CreateStartInfo(exe, args));
            if (proc == null) return null;
            // stdout/stderr 必须并发读：顺序读时若 stderr 先写满管道缓冲区，子进程会永久阻塞
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return proc.ExitCode == 0 ? stdout + stderr : null;
        }
        catch
        {
            // Win32Exception：PATH 里没有这个可执行文件，试下一个候选
            return null;
        }
    }

    private static ProcessStartInfo CreateStartInfo(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // 重定向后 Python 默认按本地代码页输出，中文日志会变成乱码
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        return psi;
    }

    private static async Task PumpAsync(StreamReader reader, Action<string> onLine, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;
            onLine(line);
        }
    }

    private static string[] Concat(string[] prefix, params string[] rest) =>
        prefix.Length == 0 ? rest : prefix.Concat(rest).ToArray();
}
