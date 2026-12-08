using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiSwitcher.Models;
using MiSwitcher.Services;

namespace MiSwitcher.ViewModels;

public sealed partial class PackGenGameViewModel : ObservableObject
{
    public PackGenGameViewModel(string id, string name)
    {
        Id = id;
        Name = name;
    }

    /// <summary>gen_pack.py 的游戏 ID（hk4e / hkrpg / nap / hyg）。</summary>
    public string Id { get; }
    public string Name { get; }

    [ObservableProperty]
    private bool _isChecked = true;
}

/// <summary>
/// 「生成替换包」页：把 tools\gen_pack.py 包装成可视化操作。
/// 脚本负责全部下载与校验逻辑，这里只做参数拼装、进程管理与日志回显。
/// </summary>
public sealed partial class PackGenViewModel : ObservableObject
{
    private const int MaxLogLines = 2000;

    // 脚本进度行形如 "  [12/340] 5120/20480 MB ✓ xxx"，取其中的字节进度算百分比
    private static readonly Regex ProgressLine =
        new(@"\[(\d+)/(\d+)\]\s+(\d+)/(\d+)\s+MB", RegexOptions.Compiled);

    private readonly IPackGenerator _generator;
    private readonly IDialogService _dialogs;
    private readonly DashboardViewModel _dashboard;
    private readonly OperationGate _gate;
    private CancellationTokenSource? _cts;

    public PackGenViewModel(IPackGenerator generator, IDialogService dialogs, DashboardViewModel dashboard,
        OperationGate gate)
    {
        _generator = generator;
        _dialogs = dialogs;
        _dashboard = dashboard;
        _gate = gate;
        _gate.StateChanged += () => OnPropertyChanged(nameof(CanRun));
        _gate.CancelRequested += () =>
        {
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { /* 刚好结束 */ }
        };

        Games.Add(new PackGenGameViewModel("hk4e", "原神"));
        Games.Add(new PackGenGameViewModel("hkrpg", "星穹铁道"));
        Games.Add(new PackGenGameViewModel("nap", "绝区零"));
        Games.Add(new PackGenGameViewModel("hyg", "星布谷地"));

        LogLines.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLog));
        _ = ProbeAsync();
    }

    public ObservableCollection<PackGenGameViewModel> Games { get; } = new();
    public ObservableCollection<LogLine> LogLines { get; } = new();

    [ObservableProperty]
    private int _selectedSideIndex;

    [ObservableProperty]
    private bool _dryRun;

    [ObservableProperty]
    private string _proxy = "";

    [ObservableProperty]
    private bool _noProxy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    private string _environmentText = "正在检测 Python 环境…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    private bool _isEnvironmentReady;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    private bool _isBusy;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isProgressVisible;

    [ObservableProperty]
    private string _stageText = "";

    [ObservableProperty]
    private bool _isStageError;

    public bool HasLog => LogLines.Count > 0;

    /// <summary>环境就绪且没有任务在跑时才允许点「开始生成」。</summary>
    public bool CanRun => IsEnvironmentReady && !IsBusy && !_gate.IsBusy;

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanRun));

    partial void OnIsEnvironmentReadyChanged(bool value) => OnPropertyChanged(nameof(CanRun));

    private string SideValue => SelectedSideIndex switch
    {
        1 => "cn",
        2 => "intl",
        _ => "both",
    };

    [RelayCommand]
    private async Task ProbeAsync()
    {
        try
        {
            var probe = await _generator.ProbeAsync();
            EnvironmentText = probe.Message;
            IsEnvironmentReady = probe.Ready;
        }
        catch (Exception ex)
        {
            EnvironmentText = "检测 Python 环境失败：" + ex.Message;
            IsEnvironmentReady = false;
        }
    }

    [RelayCommand]
    private async Task RunAsync()
    {
        var selected = Games.Where(g => g.IsChecked).Select(g => g.Id).ToList();
        if (selected.Count == 0)
        {
            await _dialogs.AlertAsync("无法生成", "请至少勾选一个游戏。", DialogKind.Warning);
            return;
        }

        var probe = await _generator.ProbeAsync();
        if (!probe.Ready)
        {
            EnvironmentText = probe.Message;
            IsEnvironmentReady = false;
            await _dialogs.AlertAsync("环境未就绪", probe.Message, DialogKind.Error);
            return;
        }

        if (!_gate.TryEnter())
        {
            await _dialogs.AlertAsync("有操作正在进行", "切换、采集 Persistent 或生成替换包尚未结束，请稍后再试。",
                DialogKind.Info);
            return;
        }

        IsBusy = true;
        IsProgressVisible = true;
        IsStageError = false;
        Progress = 0;
        StageText = DryRun ? "正在列出差异清单…" : "正在生成替换包…";
        LogLines.Clear();

        _cts = new CancellationTokenSource();
        var cts = _cts;
        var output = new Progress<string>(line =>
        {
            AppendLog(line);
            var m = ProgressLine.Match(line);
            if (m.Success && long.TryParse(m.Groups[4].Value, out var total) && total > 0 &&
                long.TryParse(m.Groups[3].Value, out var done))
                Progress = Math.Clamp(done * 100.0 / total, 0, 100);
        });
        var sink = (IProgress<string>)output;

        int exitCode;
        try
        {
            exitCode = await _generator.RunAsync(
                new PackGenOptions
                {
                    Games = selected,
                    Side = SideValue,
                    DryRun = DryRun,
                    Proxy = string.IsNullOrWhiteSpace(Proxy) ? null : Proxy.Trim(),
                    NoProxy = NoProxy,
                },
                line => sink.Report(line),
                cts.Token);
        }
        catch (OperationCanceledException)
        {
            exitCode = -1;
            StageText = "已取消。已下载的文件保留，重跑会自动续传。";
        }
        catch (Exception ex)
        {
            exitCode = -1;
            StageText = "生成失败：" + ex.Message;
            IsStageError = true;
        }
        finally
        {
            cts.Dispose();
            _cts = null;
            IsBusy = false;
            _gate.Exit();
        }

        if (exitCode == 0)
        {
            // 成功后停在满格（与主界面切换完成一致），失败或取消才收掉进度条
            Progress = 100;
            IsProgressVisible = true;
            StageText = DryRun ? "差异清单已列出。" : "替换包生成完成。";
            // 替换包版本可能变了，让主界面的版本 chip 跟上
            _dashboard.RefreshStatus();
        }
        else
        {
            IsProgressVisible = false;
            if (!IsStageError && exitCode != -1)
            {
                StageText = "存在失败项，请查看日志后重跑（会自动续传）。";
                IsStageError = true;
            }
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_cts == null) return;
        _cts.Cancel();
        StageText = "正在取消…";
    }

    /// <summary>把生成日志整段复制到剪贴板，报错时直接贴给别人看。</summary>
    [RelayCommand]
    private void CopyLog()
    {
        if (LogLines.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine,
                LogLines.Select(l => $"{l.Time} {l.Text}")));
            StageText = $"已复制 {LogLines.Count} 行日志到剪贴板";
            IsStageError = false;
        }
        catch (Exception ex)
        {
            StageText = "复制日志失败：" + ex.Message;
            IsStageError = true;
        }
    }

    [RelayCommand]
    private void OpenLogDir()
    {
        try
        {
            Directory.CreateDirectory(AppLog.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { AppLog.Dir } });
        }
        catch (Exception ex)
        {
            StageText = "无法打开日志目录：" + ex.Message;
            IsStageError = true;
        }
    }

    private void AppendLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (LogLines.Count >= MaxLogLines) LogLines.RemoveAt(0);
        LogLines.Add(LogLine.Create(line));
    }
}
