using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiSwitcher.Models;
using MiSwitcher.Services;

namespace MiSwitcher.ViewModels;

/// <summary>
/// 主界面：当前游戏的服务器检测、三服切换、启动、目录、Persistent 采集与运行日志。
/// 业务编排从旧的 MainWindow.xaml.cs 迁来，界面状态全部暴露为可绑定属性。
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    /// <summary>界面最多保留的日志行数，避免长任务把内存和渲染拖垮。</summary>
    private const int MaxLogLines = 1000;

    private readonly AppSettings _settings;
    private readonly IAccentService _accent;
    private readonly IDialogService _dialogs;
    private readonly OperationGate _gate;
    private readonly List<GameItemViewModel> _games;
    private CancellationTokenSource? _operationCts;
    private int _progressGeneration;
    private ServerKind? _currentKind;

    public DashboardViewModel(AppSettings settings, IAccentService accent, IDialogService dialogs,
        OperationGate gate)
    {
        _settings = settings;
        _accent = accent;
        _dialogs = dialogs;
        _gate = gate;
        _gate.StateChanged += OnGateStateChanged;
        _gate.CancelRequested += CancelCurrentOperation;

        _games = GameCatalog.Games
            .Select(g => new GameItemViewModel(g, settings.Game(g.Id)))
            .ToList();

        LogLines.CollectionChanged += OnLogChanged;
        ShowLog = settings.ShowLog;

        var first = _games.FirstOrDefault(g => g.Id == settings.CurrentGameId) ?? _games[0];
        SelectGame(first, persist: false);
    }

    public IReadOnlyList<GameItemViewModel> Games => _games;

    // ================= 当前游戏 =================

    [ObservableProperty]
    private GameItemViewModel _current = null!;

    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private string _subtitle = "";

    [ObservableProperty]
    private string _titleHint = "";

    /// <summary>「一键切换」按钮的渐变底色，随当前游戏主题色变化。</summary>
    [ObservableProperty]
    private Brush _switchBackground = Brushes.Transparent;

    public void SelectGame(GameItemViewModel vm, bool persist = true)
    {
        Current = vm;
        if (persist)
        {
            _settings.CurrentGameId = vm.Id;
            _settings.Save();
        }

        Title = vm.DisplayName;
        Subtitle = vm.Subtitle;
        TitleHint = vm.DisplayName + " · 正在检测当前服务器…";

        var accent = (Color)ColorConverter.ConvertFromString(vm.Def.Accent);
        var deep = (Color)ColorConverter.ConvertFromString(vm.Def.AccentDeep);
        _accent.Apply(vm.Def);
        SwitchBackground = new LinearGradientBrush(
            new GradientStopCollection { new(accent, 0), new(deep, 1) }, 45);

        BuildServerCards();
        RefreshStatus();
    }

    private void BuildServerCards()
    {
        ServerCards.Clear();
        foreach (var kind in new[] { ServerKind.Official, ServerKind.Bilibili, ServerKind.International })
            ServerCards.Add(new ServerCardViewModel(Current.Def.Server(kind)));
        TargetCard = null;
    }

    // ================= 状态检测 =================

    [ObservableProperty]
    private string _currentServerText = "当前：检测中";

    [ObservableProperty]
    private string _currentServerDetail = "";

    [ObservableProperty]
    private string _gameVersionText = "游戏版本 -";

    [ObservableProperty]
    private string _packVersionText = "替换包 -";

    [ObservableProperty]
    private bool _isConfigured;

    /// <summary>游戏版本与替换包版本不一致：chip 染警告色，切到 31-4302 之前先提醒。</summary>
    [ObservableProperty]
    private bool _isVersionMismatch;

    /// <summary>版本 chip 的悬停说明：不一致时告诉用户差在哪、该怎么办。</summary>
    [ObservableProperty]
    private string _versionHint = "";

    public ObservableCollection<ServerCardViewModel> ServerCards { get; } = new();

    [ObservableProperty]
    private ServerCardViewModel? _targetCard;

    partial void OnTargetCardChanged(ServerCardViewModel? value)
    {
        foreach (var c in ServerCards) c.IsTarget = c == value;
        UpdateSwitchButton();
    }

    [ObservableProperty]
    private string _switchButtonText = "一键切换";

    [ObservableProperty]
    private bool _canSwitch;

    private void UpdateSwitchButton()
    {
        if (TargetCard == null || _currentKind == null)
        {
            SwitchButtonText = "一键切换";
            CanSwitch = false;
        }
        else if (TargetCard.Kind == _currentKind)
        {
            SwitchButtonText = "当前服务器";
            CanSwitch = false;
        }
        else
        {
            SwitchButtonText = "切换到 " + TargetCard.Name;
            CanSwitch = !IsBusy && !_gate.IsBusy;
        }
    }

    /// <summary>全局有任务在跑（切换/采集/生成替换包）时，这些入口统一禁用。</summary>
    public bool CanLaunch => IsConfigured && !IsBusy && !_gate.IsBusy;
    public bool CanCollectPersistent => IsConfigured && !IsBusy && !_gate.IsBusy;
    public bool CanRefresh => !IsBusy && !_gate.IsBusy;

    private void OnGateStateChanged()
    {
        UpdateSwitchButton();
        RaiseAvailability();
    }

    private void RaiseAvailability()
    {
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(CanCollectPersistent));
        OnPropertyChanged(nameof(CanRefresh));
    }

    private SwitchEngine Engine()
    {
        var s = Current.Settings;
        if (string.IsNullOrWhiteSpace(s.GamePath) || !Directory.Exists(s.GamePath))
            throw new DirectoryNotFoundException(
                $"{Current.DisplayName} 的游戏目录未设置或不存在，请先在「游戏路径设置」中配置。");
        if (string.IsNullOrWhiteSpace(s.PackPath) || !Directory.Exists(s.PackPath))
            throw new DirectoryNotFoundException($"{Current.DisplayName} 的资源替换包目录未设置或不存在。");
        return new SwitchEngine(Current.Def, s.GamePath, s.PackPath, _settings.CleanPersistentOnRegionSwitch);
    }

    [RelayCommand]
    public void RefreshStatus()
    {
        // 用户已经选好的目标服不该被「重新检测」冲掉；没选过才落到当前服
        var previousTarget = TargetCard?.Kind;
        try
        {
            var eng = Engine();
            var kind = eng.Detect(out var detail);
            _currentKind = kind;
            IsConfigured = true;

            foreach (var c in ServerCards)
            {
                c.IsCurrent = c.Kind == kind;
                c.IsTarget = c.Kind == kind;
            }
            TargetCard = ServerCards.FirstOrDefault(c => c.Kind == (previousTarget ?? kind));

            CurrentServerText = "当前：" + Current.Def.Server(kind).Name;
            CurrentServerDetail = detail;
            TitleHint = Current.DisplayName + " · 当前服务器：" + Current.Def.Server(kind).Name;

            var gv = eng.GameVersion();
            var pv = eng.PackVersion(kind);
            GameVersionText = "游戏版本 " + (gv ?? "未知");
            PackVersionText = "替换包 " + (pv ?? "未找到");
            IsVersionMismatch = gv != null && pv != null && gv != pv;
            VersionHint = IsVersionMismatch
                ? $"游戏 {gv} / 替换包 {pv} 不一致。\n继续切换可能出现「游戏数据异常 31-4302」，建议先到「生成替换包」重新生成。"
                : "替换包版本必须与游戏版本一致，否则切换后可能进不去服务器。";
        }
        catch (Exception ex)
        {
            _currentKind = null;
            IsConfigured = false;
            IsVersionMismatch = false;
            VersionHint = "";
            foreach (var c in ServerCards) { c.IsCurrent = false; c.IsTarget = false; }
            TargetCard = null;
            CurrentServerText = "当前：未配置";
            CurrentServerDetail = ex.Message;
            GameVersionText = "游戏版本 -";
            PackVersionText = "替换包 -";
        }
        UpdateSwitchButton();
    }

    // ================= 切换流程 =================

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isProgressVisible;

    [ObservableProperty]
    private string _stageText = "";

    [ObservableProperty]
    private bool _isStageError;

    partial void OnIsBusyChanged(bool value)
    {
        UpdateSwitchButton();
        RaiseAvailability();
    }

    partial void OnIsConfiguredChanged(bool value) => RaiseAvailability();

    [RelayCommand]
    private void SelectCard(ServerCardViewModel card)
    {
        if (IsBusy) return;
        TargetCard = card;
    }

    [RelayCommand]
    private async Task SwitchAsync()
    {
        var target = TargetCard;
        if (target == null || _currentKind == null || target.Kind == _currentKind) return;

        SwitchEngine eng;
        try { eng = Engine(); }
        catch (Exception ex) { await AlertAsync("无法切换", ex.Message, DialogKind.Error); return; }

        // 版本不一致时先拦一道：README 要求两者一致，直接放行很容易切出 31-4302。
        // 重新 Detect 一次而不是用界面上的 _currentKind —— 用户可能刚在启动器里换过渠道。
        var currentKind = eng.Detect(out _);
        var gv = eng.GameVersion();
        var pv = eng.PackVersion(currentKind);
        if (gv != null && pv != null && gv != pv)
        {
            var goOn = await _dialogs.ConfirmAsync("版本不一致",
                $"游戏 {gv} / 资源替换包 {pv}\n\n" +
                "继续切换可能出现「游戏数据异常 31-4302」或进不去服务器，\n" +
                "建议先到「生成替换包」重新生成。\n\n仍要继续吗？");
            if (!goOn) return;
        }

        var running = eng.IsGameRunning();
        var ok = await _dialogs.ConfirmAsync("确认切换",
            $"即将把【{Current.DisplayName}】切换到【{target.Name}】。\n\n" +
            "· 将用资源替换包内文件覆盖游戏目录\n" +
            (running ? "· 检测到游戏正在运行，切换时会自动结束游戏进程\n" : "") +
            "\n确定继续吗？");
        if (!ok) return;

        if (!_gate.TryEnter())
        {
            await AlertAsync("有操作正在进行", "切换、采集 Persistent 或生成替换包尚未结束，请等当前任务完成后再试。", DialogKind.Info);
            return;
        }

        IsBusy = true;
        IsProgressVisible = true;
        Progress = 0;
        IsStageError = false;
        LogLines.Clear();
        ShowLog = true;

        _operationCts = new CancellationTokenSource();
        var cts = _operationCts;
        // 引擎里同一条日志既进 Log 又通过 Detail 回传，两边共用 seen 做去重
        var seen = new HashSet<string>();
        // Progress<T> 是异步 Post，任务结束后仍可能有晚到回调；代次号让它们直接丢弃
        var generation = ++_progressGeneration;
        var progress = new Progress<SwitchProgress>(p =>
        {
            if (generation != _progressGeneration) return;
            Progress = p.Percent;
            if (!string.IsNullOrEmpty(p.Stage)) StageText = p.Stage;
            // 复制进度只喂进度条，不进日志（由引擎显式标记，不靠文案猜）
            if (!p.IsCopyProgress && p.Detail != "" && seen.Add(p.Detail))
                AppendLog(p.Detail);
        });

        try
        {
            SwitchResult result;
            try
            {
                result = await eng.SwitchAsync(target.Kind, progress, cts.Token);
            }
            catch (Exception ex)
            {
                result = new SwitchResult { Success = false, Message = ex.Message };
            }

            // 复制结束后立刻让晚到的进度回调失效，避免它们覆盖最终状态文字
            _progressGeneration++;

            foreach (var line in result.Log)
                if (seen.Add(line)) AppendLog(line);

            // 失败时把进度条收掉只留文字，成功则停在满格。
            // 「已取消」是用户主动中断，不算错误，不着红色
            var cancelled = result.Message.StartsWith("已取消");
            Progress = result.Success ? 100 : 0;
            IsProgressVisible = result.Success;
            IsBusy = false;
            StageText = result.Message;
            IsStageError = !result.Success && !cancelled;

            if (result.Success)
            {
                RefreshStatus();
                await _dialogs.AlertAsync("切换完成", result.Message + "\n\n现在可以启动游戏了。", DialogKind.Info);
            }
            else if (!cancelled)
            {
                await _dialogs.AlertAsync("切换未完成",
                    result.Message + "\n\n详情请查看日志。\n日志目录：" + AppLog.Dir, DialogKind.Error);
                // 弹窗关掉后仍把失败状态（红色）留在主界面上，直到下一次操作
                StageText = result.Message;
                IsStageError = true;
            }
        }
        finally
        {
            _progressGeneration++;
            cts.Dispose();
            _operationCts = null;
            IsBusy = false;
            _gate.Exit();
        }
    }

    /// <summary>取消当前切换或采集（取消按钮与关窗请求共用）。</summary>
    private void CancelCurrentOperation()
    {
        try { _operationCts?.Cancel(); } catch (ObjectDisposedException) { /* 刚好结束 */ }
    }

    [RelayCommand]
    private void CancelSwitch()
    {
        if (_operationCts == null) return;
        CancelCurrentOperation();
        StageText = "正在取消…（已完成的文件会保留，可重新执行）";
    }

    [RelayCommand]
    private void Launch()
    {
        if (_gate.IsBusy)
        {
            StageText = "有操作正在进行，请完成后再启动游戏。";
            return;
        }

        try
        {
            var eng = Engine();
            var kind = eng.Detect(out _);
            eng.Launch(kind);
            StageText = "已启动游戏（" + Current.Def.Server(kind).Name + "）";
            IsStageError = false;
        }
        catch (Exception ex)
        {
            _ = AlertAsync("无法启动", ex.Message, DialogKind.Error);
        }
    }

    [RelayCommand]
    private void OpenGameDir()
    {
        var dir = Current.Settings.GamePath;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            // 走 ArgumentList 而不是直接传字符串：路径带空格时不会被拆成多个参数
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { dir } });
        else
            _ = AlertAsync("无法打开", "游戏目录不存在，请先在设置中配置。", DialogKind.Error);
    }

    /// <summary>把日志整段复制到剪贴板 —— 反馈问题时直接贴出来，不用截图。</summary>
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

    /// <summary>打开日志目录。历史日志（保留最近 20 份）都在这里，界面里没有别的入口。</summary>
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

    // ================= 采集 Persistent =================

    /// <summary>
    /// 把当前游戏目录的 Persistent 热更内容复制进资源替换包：
    /// 官服/B服 → 官服镜像，国际服 → 国际服镜像。切换到对应服时会自动带上。
    /// </summary>
    [RelayCommand]
    private async Task CollectPersistentAsync()
    {
        var game = Current;
        try
        {
            if (string.IsNullOrWhiteSpace(game.Settings.GamePath) || !Directory.Exists(game.Settings.GamePath))
            {
                await AlertAsync("无法采集",
                    $"{game.DisplayName} 的游戏目录未设置或不存在，请先在「游戏路径设置」中配置。", DialogKind.Error);
                return;
            }
            if (string.IsNullOrWhiteSpace(game.Settings.PackPath) || !Directory.Exists(game.Settings.PackPath))
            {
                await AlertAsync("无法采集", $"{game.DisplayName} 的资源替换包目录未设置或不存在。", DialogKind.Error);
                return;
            }

            var eng = Engine();
            var kind = eng.Detect(out _);
            var dataFolder = game.Def.DataFolder(kind);
            var src = Path.Combine(game.Settings.GamePath, dataFolder, "Persistent");
            if (!Directory.Exists(src))
            {
                await AlertAsync("无法采集",
                    $"未找到 {dataFolder}\\Persistent。\n" +
                    $"请先在当前服（{game.Def.Server(kind).Name}）进入游戏，等待热更下载完成后退出，再点此按钮。",
                    DialogKind.Warning);
                return;
            }

            if (eng.IsGameRunning())
            {
                var kill = await _dialogs.ConfirmAsync("采集前需要退出游戏",
                    "检测到游戏正在运行。采集需要读取全部热更文件，游戏占用文件时会复制失败。\n\n" +
                    "是否结束游戏进程并继续？");
                if (!kill) return;
                eng.KillGame();
                await Task.Delay(800);
            }

            var mirror = kind == ServerKind.International
                ? game.Def.PackServerFolderInternational
                : game.Def.PackServerFolderOfficial;
            var dst = Path.Combine(game.Settings.PackPath, mirror, dataFolder, "Persistent");

            // 枚举 + stat 放后台：星铁 Persistent 有 400+ 文件、12GB，UI 线程做会明显卡顿
            var (items, total) = await Task.Run(() =>
            {
                var list = new List<CopyItem>();
                long sum = 0;
                foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(f);
                    var rel = Path.GetRelativePath(src, f);
                    list.Add(new CopyItem(f, Path.Combine(dst, rel), fi.Length, rel));
                    sum += fi.Length;
                }
                return (list, sum);
            });
            if (items.Count == 0)
            {
                await AlertAsync("无法采集", "Persistent 目录为空，没有可采集的内容。", DialogKind.Warning);
                return;
            }
            await Task.Run(() => FileCopier.EnsureFreeSpace(items, dst));

            var ok = await _dialogs.ConfirmAsync("采集 Persistent",
                $"当前服务器：{game.Def.Server(kind).Name}（Persistent 共 {items.Count} 个文件，约 {total / 1048576:0} MB）\n\n" +
                $"将复制到替换包：\n{dst}\n\n继续吗？（已有内容会被覆盖更新，替换包中失效的旧热更会被清理）");
            if (!ok) return;

            if (!_gate.TryEnter())
            {
                await AlertAsync("有操作正在进行", "切换、采集 Persistent 或生成替换包尚未结束，请稍后再试。", DialogKind.Info);
                return;
            }

            IsBusy = true;
            IsProgressVisible = true;
            Progress = 0;
            IsStageError = false;
            StageText = "正在采集 Persistent…";
            ShowLog = true;
            _operationCts = new CancellationTokenSource();
            var cts = _operationCts;

            // 复制在后台线程回调，用 Progress 切回 UI 线程
            var generation = ++_progressGeneration;
            var copyProgress = (IProgress<double>)new Progress<double>(p =>
            {
                if (generation != _progressGeneration) return;
                Progress = 5 + p * 0.9;
                StageText = $"正在采集 Persistent… {p:0}%";
            });
            var copyLog = (IProgress<string>)new Progress<string>(line =>
            {
                if (generation == _progressGeneration) AppendLog(line);
            });

            try
            {
                await FileCopier.CopyAsync(items, copyProgress.Report, copyLog.Report, cts.Token);
                _progressGeneration++;

                StageText = "正在清理替换包中已失效的热更文件…";
                var removed = await Task.Run(() => RemoveStaleFiles(src, dst, cts.Token), cts.Token);
                if (removed > 0) AppendLog($"清理替换包中已失效的热更文件 {removed} 个");

                Progress = 100;
                IsProgressVisible = true;
                StageText = $"已采集 Persistent（{items.Count} 个文件，{total / 1048576:0} MB）";
                await _dialogs.AlertAsync("采集完成",
                    $"已复制 {items.Count} 个文件（{total / 1048576:0} MB）。\n" +
                    "之后切换到该服时会自动带上这些热更内容。",
                    DialogKind.Info);
            }
            catch (OperationCanceledException)
            {
                Progress = 0;
                IsProgressVisible = false;
                StageText = "已取消采集。已完成的文件保持原样，可重新采集。";
                IsStageError = false;
            }
            catch (Exception ex)
            {
                Progress = 0;
                IsProgressVisible = false;
                StageText = "采集失败：" + ex.Message;
                IsStageError = true;
                await AlertAsync("采集失败", ex.Message, DialogKind.Error);
            }
            finally
            {
                _progressGeneration++;
                cts.Dispose();
                _operationCts = null;
                IsBusy = false;
                _gate.Exit();
            }
        }
        catch (Exception ex)
        {
            await AlertAsync("采集失败", ex.Message, DialogKind.Error);
        }
    }

    /// <summary>目标镜像里源目录已经不存在的热更文件会被删掉，避免替换包越滚越大。</summary>
    private static int RemoveStaleFiles(string src, string dst, CancellationToken ct)
    {
        // 先把源清单完整建好再动目标；枚举中途失败会直接抛出，不会误删
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
            keep.Add(Path.GetRelativePath(src, f));

        var removed = 0;
        foreach (var f in Directory.EnumerateFiles(dst, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (keep.Contains(Path.GetRelativePath(dst, f))) continue;
            FileCopier.EnsureWritable(f);
            File.Delete(f);
            removed++;
        }

        foreach (var d in Directory.EnumerateDirectories(dst, "*", SearchOption.AllDirectories)
                     .OrderByDescending(x => x.Length))
        {
            ct.ThrowIfCancellationRequested();
            try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); }
            catch { /* 非空或占用时保留 */ }
        }
        return removed;
    }

    // ================= 日志 =================

    public ObservableCollection<LogLine> LogLines { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogToggleText))]
    private bool _showLog;

    public string LogToggleText => ShowLog ? "收起日志" : "查看日志";

    public bool HasLog => LogLines.Count > 0;

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e) => OnPropertyChanged(nameof(HasLog));

    [RelayCommand]
    private void ToggleLog()
    {
        ShowLog = !ShowLog;
        _settings.ShowLog = ShowLog;
        _settings.Save();
    }

    public void AppendLog(string line)
    {
        if (LogLines.Count >= MaxLogLines) LogLines.RemoveAt(0);
        LogLines.Add(LogLine.Create(line));
    }

    // ================= 辅助 =================

    private async Task AlertAsync(string title, string message, DialogKind kind)
    {
        StageText = message.Split('\n')[0];
        IsStageError = kind == DialogKind.Error;
        await _dialogs.AlertAsync(title, message, kind);
    }
}
