namespace MiSwitcher.Models;

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>
/// 一行运行日志。级别由文案前缀推断（SwitchEngine 与 gen_pack.py 都用符号打头），
/// 界面按级别着色，省得用户在几百行里逐字找失败原因。
/// </summary>
public sealed class LogLine
{
    public string Time { get; init; } = "";
    public string Text { get; init; } = "";
    public LogLevel Level { get; init; }

    public static LogLine Create(string text) => new()
    {
        Time = DateTime.Now.ToString("HH:mm:ss"),
        Text = text,
        Level = Classify(text),
    };

    private static LogLevel Classify(string text)
    {
        var t = text.TrimStart();
        if (t.StartsWith('✔') || t.StartsWith('✓')) return LogLevel.Success;
        if (t.StartsWith('✗')) return LogLevel.Error;
        if (t.StartsWith('⚠')) return LogLevel.Warning;
        if (t.Contains("失败") || t.Contains("错误")) return LogLevel.Error;
        if (t.Contains("警告") || t.Contains("跳过")) return LogLevel.Warning;
        return LogLevel.Info;
    }
}
