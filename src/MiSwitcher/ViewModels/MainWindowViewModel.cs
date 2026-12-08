using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MiSwitcher.Services;
using MiSwitcher.Views.Pages;
using Wpf.Ui.Controls;

namespace MiSwitcher.ViewModels;

/// <summary>
/// 壳：导航项、标题栏、皮肤背景层。业务全在 DashboardViewModel 里，这里不碰切换逻辑。
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, ISkinApplier
{
    private readonly AppSettings _settings;
    private readonly DashboardViewModel _dashboard;
    private readonly OperationGate _gate;
    private int _skinLoadVersion;

    public MainWindowViewModel(AppSettings settings, DashboardViewModel dashboard, OperationGate gate)
    {
        _settings = settings;
        _dashboard = dashboard;
        _gate = gate;

        var navContent = (DataTemplate)Application.Current.FindResource("GameNavContentTemplate");

        GameNavItems = dashboard.Games
            .Select(g =>
            {
                var item = new NavigationViewItem
                {
                    Content = g,
                    ContentTemplate = navContent,
                    TargetPageType = typeof(DashboardPage),
                    Tag = g.Id,
                    Margin = new Thickness(0, 0, 0, 8),
                };
                if (g.Icon != null)
                {
                    // 源图是 256×256，按 56 显示并指定缩放模式：默认 Unspecified 在高 DPI 下会发糊
                    var icon = new ImageIcon { Source = g.Icon, Width = 56, Height = 56 };
                    RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
                    item.Icon = icon;
                }
                return item;
            })
            .ToList();

        ToolNavItems = new List<NavigationViewItem>
        {
            new("生成替换包", SymbolRegular.ArrowDownload24, typeof(PackGenPage)),
            new("切换器皮肤", SymbolRegular.Color24, typeof(SkinsPage)),
            new("游戏路径设置", SymbolRegular.Settings24, typeof(SettingsPage)),
        };

        Version = "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");

        // 无皮肤时的渐变背景按当前游戏主题色画，切游戏必须跟着重画
        dashboard.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DashboardViewModel.Current)) Reapply();
        };

        Reapply();
    }

    public IReadOnlyList<NavigationViewItem> GameNavItems { get; }
    public IReadOnlyList<NavigationViewItem> ToolNavItems { get; }

    public string AppTitle { get; } = "米家三合一切换器";
    public string Version { get; }

    /// <summary>启动时要选中的导航项：上次停留的游戏。</summary>
    public NavigationViewItem? InitialSelection =>
        GameNavItems.FirstOrDefault(i => (string?)i.Tag == _settings.CurrentGameId) ?? GameNavItems.FirstOrDefault();

    /// <summary>
    /// 导航栏选中项变化时由壳转发过来。工具页（生成替换包 / 皮肤 / 路径）只做页面跳转，
    /// 游戏项才需要切换仪表盘数据。
    /// </summary>
    public void HandleNavSelection(object? selected)
    {
        // 切换/采集/生成进行中不允许跳页，避免用户在文件操作未结束时切游戏或改设置
        if (_gate.IsBusy) return;
        if (selected is not NavigationViewItem { Tag: string gameId }) return;
        var game = _dashboard.Games.FirstOrDefault(g => g.Id == gameId);
        if (game != null && !ReferenceEquals(game, _dashboard.Current)) _dashboard.SelectGame(game);
    }

    // ================= 皮肤背景层 =================

    [ObservableProperty]
    private Brush _backgroundBrush = new SolidColorBrush(Color.FromRgb(0x10, 0x13, 0x1B));

    [ObservableProperty]
    private ImageSource? _skinSource;

    [ObservableProperty]
    private double _skinOpacity = 1.0;

    // 交叉淡入用的旧背景层：换皮肤或切游戏时把当前层挪到这里，新层在它上面淡入，
    // 视觉上是旧图溶入新图而不是硬切。淡入结束后由壳调用 ClearPreviousBackdrop 释放。
    [ObservableProperty]
    private Brush? _previousBackgroundBrush;

    [ObservableProperty]
    private ImageSource? _previousSkinSource;

    [ObservableProperty]
    private double _previousSkinOpacity = 1.0;

    public void Apply(string? file, double opacity)
    {
        _settings.SkinFile = file ?? "";
        _settings.SkinOpacity = opacity;
        _settings.Save();
        Reapply();
    }

    public void SetOpacity(double opacity)
    {
        _settings.SkinOpacity = opacity;
        _settings.Save();
        // 没有皮肤图时整层就是纯渐变，调不透明度没有意义
        if (SkinSource != null) SkinOpacity = Math.Clamp(opacity, 0.3, 1.0);
    }

    public void Reapply()
    {
        // 先把当前层挪到旧层，再算新层 —— 两层都绑定，壳据此播交叉淡入
        PreviousBackgroundBrush = BackgroundBrush;
        PreviousSkinSource = SkinSource;
        PreviousSkinOpacity = SkinOpacity;

        var file = _settings.SkinFile;
        if (!string.IsNullOrWhiteSpace(file) && !Path.IsPathRooted(file))
        {
            var resolved = Path.Combine(AppLayout.SkinDir, file);
            file = File.Exists(resolved) ? resolved : "";
        }

        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            SkinSource = null;
            SkinOpacity = 1.0;
            BackgroundBrush = BuildThemeGradient();
            return;
        }

        // 解码放后台：几十 MB 的 GIF 或 4K 壁纸在 UI 线程同步解码会明显卡顿。
        // 期间 SkinSource 保持旧值不动，等新图就绪后一次性替换，避免「旧图 → 纯色 → 新图」闪两次。
        LoadSkinAsync(file, new SolidColorBrush(Color.FromRgb(0x10, 0x13, 0x1B)),
            Math.Clamp(_settings.SkinOpacity, 0.3, 1.0));
    }

    /// <summary>
    /// 后台解码皮肤图并一次性替换三个属性。解码期间又换了皮肤时丢弃本次结果（靠代次号判定）。
    /// </summary>
    private async void LoadSkinAsync(string file, Brush solid, double opacity)
    {
        var version = ++_skinLoadVersion;
        try
        {
            var frame = await Task.Run(() =>
            {
                var f = BitmapFrame.Create(new Uri(file), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                f.Freeze();   // 冻结后才能跨线程交给 UI
                return f;
            });
            if (version != _skinLoadVersion) return;

            // SkinSource 放最后：它是壳播放交叉淡入的触发条件
            SkinOpacity = opacity;
            BackgroundBrush = solid;
            SkinSource = frame;
        }
        catch
        {
            if (version != _skinLoadVersion) return;
            SkinSource = null;
            BackgroundBrush = BuildThemeGradient();
        }
    }

    /// <summary>交叉淡入结束后释放旧背景层持有的图片（大 GIF 解码后占内存不小）。</summary>
    public void ClearPreviousBackdrop()
    {
        PreviousSkinSource = null;
        PreviousBackgroundBrush = null;
    }

    private Brush BuildThemeGradient()
    {
        var deep = (Color)ColorConverter.ConvertFromString(_dashboard.Current.Def.AccentDeep);
        return new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromRgb(0x14, 0x17, 0x21), 0),
                new(Color.FromArgb(0xFF, deep.R, deep.G, deep.B), 1),
            }, 115);
    }
}
