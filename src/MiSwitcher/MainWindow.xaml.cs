using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using MiSwitcher.Models;
using MiSwitcher.Services;
using WpfAnimatedGif;

namespace MiSwitcher;

public sealed class GameVm : INotifyPropertyChanged
{
    public GameDefinition Def { get; init; } = null!;
    public GameSettings Settings { get; init; } = null!;
    public bool IsSelected
    {
        get => _sel;
        set
        {
            // 等值判断：SelectGame 会给全部游戏赋值，不去重就等于每次都重建渐变画刷
            if (_sel == value) return;
            _sel = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    }
    private bool _sel;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ServerCardVm : INotifyPropertyChanged
{
    public ServerInfo Info { get; init; } = null!;
    public bool IsCurrent
    {
        get => _cur;
        set { if (_cur == value) return; _cur = value; PropertyChanged?.Invoke(this, new(nameof(IsCurrent))); }
    }
    public bool IsTarget
    {
        get => _tgt;
        set { if (_tgt == value) return; _tgt = value; PropertyChanged?.Invoke(this, new(nameof(IsTarget))); }
    }
    private bool _cur, _tgt;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window
{
    /// <summary>与 XAML 中 PopupHost 的 Width 保持一致，皮肤卡片三列排布要拿它算宽度。</summary>
    private const double PopupWidth = 660;
    /// <summary>界面最多保留的日志行数，避免长任务把内存和渲染拖垮。</summary>
    private const int MaxLogLines = 1000;

    // 卡片三态配色。抽成常量是为了给 Tween 一个明确的起点（原来选中/hover 全是瞬变）
    private static readonly Color CardIdleBg = Color.FromArgb(0x8C, 0x18, 0x1B, 0x25);
    private static readonly Color CardHoverBg = Color.FromArgb(0xB8, 0x1E, 0x22, 0x30);
    private static readonly Color CardActiveBg = Color.FromArgb(0xAA, 0x1E, 0x22, 0x30);
    private static readonly Color CardIdleBorder = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
    private static readonly Color DotIdleBorder = Color.FromArgb(0x77, 0xFF, 0xFF, 0xFF);
    // 侧边栏游戏项 hover 底色（未选中时才生效）
    private static readonly Color SidebarHoverBg = Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF);

    private readonly AppSettings _settings;
    private readonly List<GameVm> _games;
    /// <summary>仅当前游戏的服务器卡片。之前按 gameId 存字典，遍历时会连旧游戏的一起算。</summary>
    private readonly List<ServerCardVm> _cards = new();
    private readonly ObservableCollection<string> _logLines = new();
    private GameVm _current = null!;
    private ServerKind _currentKind = ServerKind.Official;
    private ServerKind _target = ServerKind.Official;
    private List<SkinItem> _skins = new();
    private CancellationTokenSource? _switchCts;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(System.IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Win11: 给无边框窗口启用系统圆角（DWMWCP_ROUND）；Win10 无此接口则保持直角
        SetDwmCornerPreference(true);
    }

    /// <summary>Win11 系统圆角开关。最大化时必须关掉，否则 DWM 圆角会把内容区切掉一角。</summary>
    private void SetDwmCornerPreference(bool round)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int preference = round ? 2 /* DWMWCP_ROUND */ : 1 /* DWMWCP_DONOTROUND */;
            DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref preference, sizeof(int));
        }
        catch { /* 非 Win11 环境 */ }
    }

    /// <summary>
    /// 最大化三件事：内容退一个 resize border 的距离（WindowChrome 最大化时窗口整体外扩，
    /// 不退这 6px 四边会被屏幕边缘裁掉，也可能压到任务栏）、圆角置 0、按钮图标换还原。
    /// </summary>
    private void Window_StateChanged(object? sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        RootBorder.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(8);
        RootBorder.Margin = maximized ? new Thickness(6) : new Thickness(0);
        BtnMaxIcon.Text = maximized ? "\uE923" : "\uE922";   // E923 还原 / E922 最大化
        SetDwmCornerPreference(!maximized);
    }

    public MainWindow()
    {
        InitializeComponent();
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico"));
        LogList.ItemsSource = _logLines;
        // 版本号取自 src/Directory.Build.props，XAML 里那句是占位，避免三处各写一份
        FooterText.Text = "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");
        _settings = AppSettings.Load();
        _games = GameCatalog.Games.Select(g => new GameVm { Def = g, Settings = _settings.Game(g.Id) }).ToList();
        BuildGameButtons();
        var first = _games.FirstOrDefault(g => g.Def.Id == _settings.CurrentGameId) ?? _games[0];
        SelectGame(first, animate: false);
        ShowLog(_settings.ShowLog);
        Loaded += (_, _) => PlayWindowIntro();
    }

    /// <summary>窗口启动淡入：XAML 里 Opacity 起手为 0，Loaded 后推到 1，避免开窗时闪一下。</summary>
    private void PlayWindowIntro()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(260))) { EasingFunction = ease });
        PlayContentTransition(12);
    }

    /// <summary>主内容区淡入 + 上移。切游戏、启动时各播一次。</summary>
    private void PlayContentTransition(double fromY = 14)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(240));
        ContentRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, dur) { EasingFunction = ease });
        ContentShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
    }

    // ================= 侧边栏游戏按钮 =================

    private void BuildGameButtons()
    {
        GameList.Children.Clear();
        foreach (var vm in _games)
        {
            var accent = ParseColor(vm.Def.Accent);

            var icon = new Image
            {
                Width = 32,
                Height = 32,
                Source = new BitmapImage(new Uri("pack://application:,,,/" + vm.Def.IconPath)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 0, 0) };
            texts.Children.Add(new TextBlock
            {
                Text = vm.Def.DisplayName,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimary"),
            });
            texts.Children.Add(new TextBlock
            {
                Text = vm.Def.Subtitle.Split('·')[0].Trim(),
                FontSize = (double)FindResource("FsCaption"),
                Foreground = (Brush)FindResource("TextSecondary"),
                Margin = new Thickness(0, 2, 0, 0),
            });
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(0x30, accent.R, accent.G, accent.B)),
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = "当前",
                    FontSize = (double)FindResource("FsCaption"),
                    Foreground = new SolidColorBrush(accent),
                },
            };

            var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            panel.Children.Add(icon);
            panel.Children.Add(texts);
            panel.Children.Add(badge);
            // 左侧主题色指示条：选中时从中间向上下展开，比单纯换背景更有「当前项」的指向性
            var indicator = new Border
            {
                Width = 3,
                Height = 0,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0),
            };
            panel.Children.Insert(0, indicator);
            var bd = new Border
            {
                Child = panel,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(11, 10, 11, 10),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                RenderTransformOrigin = new Point(0, 0.5),
            };
            var btn = new Button
            {
                Content = bd,
                Margin = new Thickness(0, 0, 0, 6),
                Style = (Style)FindResource("NoChromeButton"),
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, vm.Def.DisplayName);
            btn.Click += (_, _) => SelectGame(vm);
            // 之前侧边栏项完全没有 hover 反馈，鼠标移上去毫无反应
            btn.MouseEnter += (_, _) =>
            {
                if (vm.IsSelected) return;
                Tween(bd, SidebarHoverBg, null);
                Shift(bd, 3);
            };
            btn.MouseLeave += (_, _) =>
            {
                if (vm.IsSelected) return;
                Tween(bd, Colors.Transparent, null);
                Shift(bd, 0);
            };
            GameList.Children.Add(btn);
            vm.PropertyChanged += (_, _) => StyleGameButton(bd, badge, indicator, vm, accent);
            StyleGameButton(bd, badge, indicator, vm, accent);
        }
    }

    /// <summary>元素水平微移（hover 时往右推一点），带缓动。</summary>
    private static void Shift(UIElement target, double x)
    {
        if (target.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            target.RenderTransform = tt;
        }
        tt.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(x, new Duration(TimeSpan.FromMilliseconds(160)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private static void StyleGameButton(Border bd, Border badge, Border indicator, GameVm vm, Color accent)
    {
        if (vm.IsSelected)
        {
            bd.Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0x5A, accent.R, accent.G, accent.B), 0),
                    new(Color.FromArgb(0x1E, accent.R, accent.G, accent.B), 1),
                }, 90);
            Tween(bd, null, Color.FromArgb(0x55, accent.R, accent.G, accent.B));
            // 「当前」徽标淡入：visibility 只能瞬变，配个透明度动画就不突兀了
            badge.Visibility = Visibility.Visible;
            badge.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(160))) { EasingFunction = new QuadraticEase() });
            indicator.BeginAnimation(HeightProperty,
                new DoubleAnimation(22, new Duration(TimeSpan.FromMilliseconds(220)))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        else
        {
            bd.Background = Brushes.Transparent;
            Tween(bd, null, Colors.Transparent);
            badge.Visibility = Visibility.Collapsed;
            indicator.BeginAnimation(HeightProperty,
                new DoubleAnimation(0, new Duration(TimeSpan.FromMilliseconds(180)))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    /// <summary>
    /// 把 Border 的背景/描边在 140ms 内过渡到目标色（原来选中/hover 都是瞬变，显得生硬）。
    /// 每次都换新画布再对新画布做动画：BeginAnimation 默认 HoldEnd，
    /// 动画只挂在被换掉的旧画刷上，不会影响后续直接赋值。
    /// </summary>
    private static void Tween(Border target, Color? background, Color? border,
        Border? dot = null, Color? dotBg = null, Color? dotBorder = null)
    {
        if (background.HasValue) TweenOne(target.Background, background.Value, b => target.Background = b);
        if (border.HasValue) TweenOne(target.BorderBrush, border.Value, b => target.BorderBrush = b);
        if (dot == null) return;
        if (dotBg.HasValue) TweenOne(dot.Background, dotBg.Value, b => dot.Background = b);
        if (dotBorder.HasValue) TweenOne(dot.BorderBrush, dotBorder.Value, b => dot.BorderBrush = b);
    }

    private static void TweenOne(Brush? current, Color to, Action<Brush> assign)
    {
        var from = (current as SolidColorBrush)?.Color ?? to;
        var brush = new SolidColorBrush(to);
        assign(brush);
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(from, to, new Duration(TimeSpan.FromMilliseconds(140)))
            { EasingFunction = new QuadraticEase() });
    }

    // ================= 选择游戏 / 主面板 =================

    private void SelectGame(GameVm vm, bool animate = true)
    {
        _current = vm;
        _settings.CurrentGameId = vm.Def.Id;
        _settings.Save();
        foreach (var g in _games) g.IsSelected = g == vm;

        GameTitle.Text = vm.Def.DisplayName;
        GameSubtitle.Text = vm.Def.Subtitle;
        TitleHint.Text = vm.Def.DisplayName + " · 正在检测当前服务器…";

        var accent = ParseColor(vm.Def.Accent);
        // 主题色写进全局资源：Styles.xaml 里所有 {DynamicResource Accent*} 自动跟随，
        // 不用再逐个控件设前景/背景（原来 ChipCurrent / Progress / 输入框选中色各写一份）
        ApplyAccent(accent, ParseColor(vm.Def.AccentDeep));
        BtnSwitch.Background = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(accent, 0),
                new(ParseColor(vm.Def.AccentDeep), 1),
            }, 45);

        // 无皮肤时的渐变背景是按当前游戏主题色画的，切游戏必须跟着重画，
        // 否则会一直停在启动时那个游戏的颜色上
        ApplySkinFile(_settings.SkinFile);
        BuildServerCards();
        RefreshStatus();
        // 启动那次由 PlayWindowIntro 统一播，这里只管用户主动切换
        if (animate) PlayContentTransition();
    }

    /// <summary>把当前游戏的主题色写进 Application 资源，驱动所有 DynamicResource 引用。</summary>
    private static void ApplyAccent(Color accent, Color deep)
    {
        var res = Application.Current.Resources;
        res["Accent"] = new SolidColorBrush(accent);
        res["AccentSoft"] = new SolidColorBrush(Color.FromArgb(0x33, accent.R, accent.G, accent.B));
        res["AccentDeep"] = new SolidColorBrush(deep);
        // 主题色够亮就压深色字，否则白字（绝区零的青、深紫都偏亮，这里留个开关位）
        res["OnAccent"] = new SolidColorBrush(accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114 > 140
            ? Color.FromRgb(0x16, 0x12, 0x08)
            : Colors.White);
    }

    private void BuildServerCards()
    {
        ServerCards.Children.Clear();
        var cards = new List<ServerCardVm>();
        var accent = ParseColor(_current.Def.Accent);

        foreach (var (kind, i) in new[] { ServerKind.Official, ServerKind.Bilibili, ServerKind.International }.Select((k, i) => (k, i)))
        {
            var info = _current.Def.Server(kind);
            var svm = new ServerCardVm { Info = info };
            cards.Add(svm);

            var dot = new Border
            {
                Width = 12,
                Height = 12,
                CornerRadius = new CornerRadius(6),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(DotIdleBorder),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var name = new TextBlock
            {
                Text = info.Name,
                FontSize = (double)FindResource("FsTitle"),
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("TextPrimary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var curBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x30, accent.R, accent.G, accent.B)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 2, 8, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = "当前",
                    FontSize = (double)FindResource("FsCaption"),
                    Foreground = new SolidColorBrush(accent),
                },
            };

            // 表头用列定义排布：圆点 / 名称 / 「当前」徽标各占一列，
            // 不再靠 Margin 魔法数字把文字压到圆点旁边（字号一变就错位）
            var head = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(name, 1);
            Grid.SetColumn(curBadge, 2);
            head.Children.Add(dot);
            head.Children.Add(name);
            head.Children.Add(curBadge);

            var sub = new TextBlock
            {
                Text = info.LoginDesc,
                FontSize = (double)FindResource("FsSmall"),
                Margin = new Thickness(20, 0, 0, 0),   // 与名称左对齐
                Foreground = (Brush)FindResource("TextSecondary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            // 底部状态行：明确告诉用户这张卡现在是什么状态、点它会发生什么
            var hint = new TextBlock
            {
                FontSize = (double)FindResource("FsCaption"),
                Margin = new Thickness(20, 10, 0, 0),
                Foreground = (Brush)FindResource("TextDim"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            var body = new StackPanel();
            body.Children.Add(head);
            body.Children.Add(sub);
            body.Children.Add(hint);

            var bd = new Border
            {
                Child = body,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(18, 16, 18, 16),
                Background = new SolidColorBrush(CardIdleBg),
                BorderThickness = new Thickness(1.4),
                BorderBrush = new SolidColorBrush(CardIdleBorder),
                RenderTransformOrigin = new Point(0.5, 0.5),
                // UniformGrid 已把一行三等分，第三张再留 14px 右边距就左 36 / 右 48 不对称
                Margin = new Thickness(0, 0, i == 2 ? 0 : 12, 0),
            };
            var btn = new Button { Content = bd, Tag = svm, Style = (Style)FindResource("NoChromeButton") };
            System.Windows.Automation.AutomationProperties.SetName(btn, info.Name);
            btn.Click += (_, _) =>
            {
                _target = kind;
                foreach (var c in _cards) c.IsTarget = false;
                svm.IsTarget = true;
                UpdateSwitchButton();
            };
            // hover：底色过渡 + 整体上浮 + 抬起阴影；只对未选中的卡片生效
            btn.MouseEnter += (_, _) =>
            {
                if (svm.IsTarget) return;
                Tween(bd, CardHoverBg, Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
                Lift(bd, -3);
            };
            btn.MouseLeave += (_, _) =>
            {
                if (svm.IsTarget) return;
                Tween(bd, CardIdleBg, CardIdleBorder);
                Lift(bd, 0);
            };
            ServerCards.Children.Add(btn);
            svm.PropertyChanged += (_, _) => StyleServerCard(bd, dot, curBadge, hint, svm, accent);
            StyleServerCard(bd, dot, curBadge, hint, svm, accent);
        }
        // 只保留当前游戏的卡片：旧游戏的卡片不再被引用，也就不会被误判为「当前/目标」
        _cards.Clear();
        _cards.AddRange(cards);
    }

    /// <summary>卡片上浮/回落。带阴影一起淡入，卡片「浮起来」的层次感主要靠这个。</summary>
    private static void Lift(Border target, double y)
    {
        if (target.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            target.RenderTransform = tt;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, dur) { EasingFunction = ease });

        if (y < 0)
        {
            target.Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 6,
                Opacity = 0,
                Direction = 270,
            };
            target.Effect.BeginAnimation(DropShadowEffect.OpacityProperty,
                new DoubleAnimation(0.45, dur) { EasingFunction = ease });
        }
        else if (target.Effect is DropShadowEffect fx)
        {
            fx.BeginAnimation(DropShadowEffect.OpacityProperty,
                new DoubleAnimation(0, dur) { EasingFunction = ease });
        }
    }

    private static void StyleServerCard(Border bd, Border dot, Border curBadge, TextBlock hint,
        ServerCardVm svm, Color accent)
    {
        if (svm.IsTarget)
        {
            Tween(bd, CardActiveBg, accent, dot, accent, accent);
            hint.Text = svm.IsCurrent ? "当前所在服务器" : "已选定 · 点击「切换」执行";
            hint.Foreground = new SolidColorBrush(accent);
        }
        else
        {
            // 圆点底色也要退回透明，否则取消选中后圆点还是实心的
            Tween(bd, CardIdleBg, CardIdleBorder, dot, Colors.Transparent, DotIdleBorder);
            hint.Text = svm.IsCurrent ? "当前所在服务器" : "点击选择";
            hint.Foreground = (Brush)Application.Current.FindResource("TextDim");
        }
        curBadge.Visibility = svm.IsCurrent ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSwitchButton()
    {
        var targetCard = _cards.FirstOrDefault(c => c.IsTarget);
        if (targetCard == null)
        {
            BtnSwitch.IsEnabled = false;
            BtnSwitch.Content = "一键切换";
            return;
        }
        var busy = _switchCts != null;
        if (targetCard.Info.Kind == _currentKind)
        {
            BtnSwitch.Content = "当前服务器";
            BtnSwitch.IsEnabled = false;
        }
        else
        {
            BtnSwitch.Content = "切换到 " + targetCard.Info.Name;
            BtnSwitch.IsEnabled = !busy;
        }
    }

    // ================= 状态检测 =================

    private SwitchEngine Engine()
    {
        if (string.IsNullOrWhiteSpace(_current.Settings.GamePath) || !Directory.Exists(_current.Settings.GamePath))
            throw new DirectoryNotFoundException(
                $"{_current.Def.DisplayName} 的游戏目录未设置或不存在，请先在「游戏路径设置」中配置。");
        if (string.IsNullOrWhiteSpace(_current.Settings.PackPath) || !Directory.Exists(_current.Settings.PackPath))
            throw new DirectoryNotFoundException($"{_current.Def.DisplayName} 的资源替换包目录未设置或不存在。");
        return new SwitchEngine(_current.Def, _current.Settings.GamePath, _current.Settings.PackPath);
    }

    private void RefreshStatus()
    {
        try
        {
            var eng = Engine();
            var kind = eng.Detect(out var detail);
            _currentKind = kind;
            foreach (var c in _cards)
            {
                c.IsCurrent = c.Info.Kind == kind;
                c.IsTarget = c.Info.Kind == kind;
            }
            ChipCurrentText.Text = "当前：" + _current.Def.Server(kind).Name;
            TitleHint.Text = _current.Def.DisplayName + " · 当前服务器：" + _current.Def.Server(kind).Name;
            ChipCurrent.ToolTip = detail;
            ChipGameVersion.Text = "游戏版本 " + (eng.GameVersion() ?? "未知");
            ChipPackVersion.Text = "替换包 " + (eng.PackVersion() ?? "未找到");
        }
        catch (Exception ex)
        {
            _currentKind = (ServerKind)(-1);
            foreach (var c in _cards)
            {
                c.IsCurrent = false;
                c.IsTarget = false;
            }
            ChipCurrentText.Text = "当前：未配置";
            ChipCurrent.ToolTip = ex.Message;
            ChipGameVersion.Text = "游戏版本 -";
            ChipPackVersion.Text = "替换包 -";
        }
        UpdateSwitchButton();
    }

    /// <summary>设置主状态文字。出错时用暖红色，让失败结果在一屏文字里跳出来。</summary>
    private void SetStage(string text, bool error = false)
    {
        StageText.Text = text;
        StageText.Foreground = error ? (Brush)FindResource("Danger") : (Brush)FindResource("TextPrimary");
    }

    // ================= 切换流程 =================

    private async void BtnSwitch_Click(object sender, RoutedEventArgs e)
    {
        var targetCard = _cards.FirstOrDefault(c => c.IsTarget);
        if (targetCard == null) return;
        if (targetCard.Info.Kind == _currentKind) return;

        SwitchEngine eng;
        try { eng = Engine(); }
        catch (Exception ex) { await Alert(ex.Message); return; }

        // 版本不一致时先拦一道：README 要求两者一致，直接放行很容易切出 31-4302
        var gv = eng.GameVersion();
        var pv = eng.PackVersion();
        if (gv != null && pv != null && gv != pv)
        {
            var goOn = await Confirm(
                $"⚠ 版本不一致：游戏 {gv} / 资源替换包 {pv}\n\n" +
                "继续切换可能出现「游戏数据异常 31-4302」或进不去服务器，\n" +
                "建议先用 tools\\gen_pack.py 重新生成替换包。\n\n仍要继续吗？");
            if (!goOn) return;
        }

        var running = eng.IsGameRunning();
        var ok = await Confirm(
            $"即将把【{_current.Def.DisplayName}】切换到【{targetCard.Info.Name}】。\n\n" +
            "· 将用资源替换包内文件覆盖游戏目录\n" +
            (running ? "· 检测到游戏正在运行，切换时会自动结束游戏进程\n" : "") +
            "\n确定继续吗？");
        if (!ok) return;

        BtnSwitch.IsEnabled = false;
        BtnLaunch.IsEnabled = false;
        BtnCancel.Visibility = Visibility.Visible;
        BtnCancel.IsEnabled = true;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        SetProgressShine(true);
        _logLines.Clear();
        LogEmpty.Visibility = Visibility.Visible;
        ShowLog(true, temp: true);

        _switchCts = new CancellationTokenSource();
        var cts = _switchCts;
        // 引擎里同一条日志既进 Log 又通过 Detail 回传，两边共用 seen 做去重
        var seen = new HashSet<string>();
        var progress = new Progress<SwitchProgress>(p =>
        {
            Progress.Value = p.Percent;
            if (!string.IsNullOrEmpty(p.Stage)) StageText.Text = p.Stage;
            // Detail 为百分比时是复制进度，不进日志
            if (p.Detail != "" && !p.Detail.EndsWith('%') && seen.Add(p.Detail))
                AppendLog(p.Detail);
        });

        SwitchResult result;
        try
        {
            result = await eng.SwitchAsync(targetCard.Info.Kind, progress, cts.Token);
        }
        catch (Exception ex)
        {
            result = new SwitchResult { Success = false, Message = ex.Message };
        }

        foreach (var line in result.Log)
            if (seen.Add(line)) AppendLog(line);

        // 失败时把空条收掉只留文字（停在 0% 的空条很难看），成功则停在满格。
        // 「已取消」是用户主动中断，不算错误，不着红色
        var cancelled = result.Message.StartsWith("已取消");
        Progress.Value = result.Success ? 100 : 0;
        Progress.Visibility = result.Success ? Visibility.Visible : Visibility.Collapsed;
        SetProgressShine(false);
        SetStage(result.Message, error: !result.Success && !cancelled);

        cts.Dispose();
        _switchCts = null;
        BtnCancel.Visibility = Visibility.Collapsed;
        BtnLaunch.IsEnabled = true;
        UpdateSwitchButton();

        if (result.Success)
        {
            RefreshStatus();
            await Alert(result.Message + "\n\n现在可以启动游戏了。");
        }
        else
        {
            await Alert(result.Message + "\n\n详情请查看日志。\n日志目录：" + AppLog.Dir);
            // 弹窗关掉后仍把失败状态（红色）留在主界面上，直到下一次操作
            if (!cancelled) SetStage(result.Message, error: true);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_switchCts == null) return;
        _switchCts.Cancel();
        BtnCancel.IsEnabled = false;
        SetStage("正在取消…（已复制的文件会保持原样，可重新切换）");
    }

    private void BtnLaunch_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var eng = Engine();
            var kind = eng.Detect(out _);
            eng.Launch(kind);
            SetStage("已启动游戏（" + _current.Def.Server(kind).Name + "）");
        }
        catch (Exception ex)
        {
            _ = Alert(ex.Message);
        }
    }

    private void BtnOpenDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = _current.Settings.GamePath;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            Process.Start("explorer.exe", dir);
        else
            _ = Alert("游戏目录不存在，请先在设置中配置。");
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => RefreshStatus();

    // ================= 皮肤 =================

    private void BtnSkin_Click(object sender, RoutedEventArgs e)
    {
        _skins = SkinStore.Scan();
        ShowSkinPicker();
    }

    private void ShowSkinPicker()
    {
        var root = DialogRoot("切换器皮肤", out var closeBtn);

        var list = new ScrollViewer
        {
            Margin = new Thickness(24, 4, 24, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        // 三列铺满弹窗宽度：卡片宽度 = (弹窗内容宽 - 列间距) / 3
        var cardW = Math.Floor((PopupWidth - 40) / 3.0) - 8;   // 198：三列恰好铺满 620 内容宽
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemWidth = cardW + 8, ItemHeight = 116 };
        wrap.Children.Add(SkinCard(null, cardW));
        foreach (var s in _skins) wrap.Children.Add(SkinCard(s, cardW));
        list.Content = wrap;
        Grid.SetRow(list, 2);
        root.Children.Add(list);

        var foot = new StackPanel { Margin = new Thickness(24, 8, 24, 20) };
        var opRow = new DockPanel { LastChildFill = false };
        var opLabel = new TextBlock
        {
            Text = "背景不透明度",
            FontSize = (double)FindResource("FsSmall"),
            Foreground = (Brush)FindResource("TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var slider = new Slider
        {
            Minimum = 0.3,
            Maximum = 1.0,
            Value = Math.Clamp(_settings.SkinOpacity, 0.3, 1.0),
            Width = 420,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)FindResource("FancySlider"),
        };
        var opVal = new TextBlock
        {
            Text = slider.Value.ToString("P0"),
            FontSize = (double)FindResource("FsSmall"),
            Foreground = (Brush)FindResource("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            MinWidth = 42,
        };
        var sliderReady = false;
        slider.ValueChanged += (_, _) =>
        {
            if (!sliderReady) return;   // 仅用户拖动时保存
            _settings.SkinOpacity = slider.Value;
            opVal.Text = slider.Value.ToString("P0");
            // 淡入动画是 HoldEnd，不清掉的话这里赋值会被动画结果压住
            SkinImage.BeginAnimation(OpacityProperty, null);
            SkinImage.Opacity = slider.Value;
            _settings.Save();
        };
        sliderReady = true;
        opRow.Children.Add(opLabel);
        DockPanel.SetDock(opVal, Dock.Right);
        opRow.Children.Add(opVal);
        opRow.Children.Add(slider);
        foot.Children.Add(opRow);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);

        closeBtn.Click += (_, _) => CloseOverlay();
        OpenOverlay(root);
    }

    private Border SkinCard(SkinItem? skin, double cardWidth)
    {
        var accent = ParseColor(_current.Def.Accent);
        var isSelected = skin != null &&
                         string.Equals(skin.Path, _settings.SkinFile, StringComparison.OrdinalIgnoreCase);

        var img = new Image
        {
            Height = 92,
            Stretch = Stretch.UniformToFill,
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.LowQuality);

        Grid grid;
        if (skin == null)
        {
            img.Source = null;
            img.Stretch = Stretch.None;
            grid = new Grid();
            grid.Children.Add(new Border
            {
                Height = 92,
                Background = new LinearGradientBrush(Color.FromRgb(0x2A, 0x2E, 0x3A), Color.FromRgb(0x16, 0x19, 0x22), 45),
            });
            grid.Children.Add(new TextBlock
            {
                Text = "不使用皮肤",
                Foreground = (Brush)FindResource("TextPrimary"),
                FontSize = (double)FindResource("FsSmall"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else
        {
            var thumb = SkinStore.LoadThumb(skin.Path);
            if (thumb != null) img.Source = thumb;
            grid = new Grid();
            grid.Children.Add(img);
            // 底部渐变遮罩：原来名称是半透明黑块直接压在图上，换成渐变才不生硬
            grid.Children.Add(new Border
            {
                Height = 40,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new LinearGradientBrush(
                    new GradientStopCollection
                    {
                        new(Color.FromArgb(0x00, 0x00, 0x00, 0x00), 0),
                        new(Color.FromArgb(0xCC, 0x00, 0x00, 0x00), 1),
                    }, 90),
            });
            grid.Children.Add(new TextBlock
            {
                Text = skin.Name,
                FontSize = (double)FindResource("FsCaption"),
                Foreground = Brushes.White,
                Margin = new Thickness(8, 0, 8, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                MaxWidth = cardWidth,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        if (isSelected)
        {
            // 选中角标：光靠描边不够醒目，叠一个主题色对勾
            var check = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 7, 7, 0),
                Child = new TextBlock
                {
                    Style = (Style)FindResource("GlyphText"),
                    Text = "\uE73E",
                    FontSize = 12,
                    Foreground = (Brush)FindResource("OnAccent"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            grid.Children.Add(check);
        }

        var bd = new Border
        {
            Width = cardWidth,
            Child = grid,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            BorderThickness = new Thickness(isSelected ? 2.4 : 1),
            BorderBrush = isSelected ? new SolidColorBrush(accent) : new SolidColorBrush(CardIdleBorder),
            Margin = new Thickness(0, 0, 8, 12),
            Cursor = Cursors.Hand,
            ToolTip = skin == null ? "恢复默认渐变背景" : skin.Source + " / " + skin.Name,
        };
        bd.MouseDown += (_, _) =>
        {
            if (skin == null || string.Equals(skin.Path, _settings.SkinFile, StringComparison.OrdinalIgnoreCase))
            {
                _settings.SkinFile = "";
                ApplySkinFile("");
            }
            else
            {
                _settings.SkinFile = skin.Path;
                ApplySkinFile(skin.Path);
            }
            _settings.Save();
            CloseOverlay();
        };
        // hover 提亮描边，和主界面的卡片反馈保持一致
        bd.MouseEnter += (_, _) => { if (!isSelected) Tween(bd, null, Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)); };
        bd.MouseLeave += (_, _) => { if (!isSelected) Tween(bd, null, CardIdleBorder); };
        return bd;
    }

    private void ApplySkinFile(string file)
    {
        SkinImage.Source = null;
        ImageBehavior.SetAnimatedSource(SkinImage, null);
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            SkinImage.Opacity = 1.0;
            SkinImage.BeginAnimation(OpacityProperty, null);   // 清掉淡入动画的 HoldEnd，否则赋值不生效
            // 无皮肤：使用当前游戏主题色的深色渐变
            var accent = ParseColor(_current.Def.Accent);
            var deep = ParseColor(_current.Def.AccentDeep);
            BgLayer.Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromRgb(0x14, 0x17, 0x21), 0),
                    new(Color.FromArgb(0xFF, deep.R, deep.G, deep.B), 1),
                }, 115);
            return;
        }
        BgLayer.Background = new SolidColorBrush(Color.FromRgb(0x10, 0x13, 0x1B));
        SkinImage.Opacity = Math.Clamp(_settings.SkinOpacity, 0.3, 1.0);
        try
        {
            var frame = BitmapFrame.Create(new Uri(file), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                ImageBehavior.SetAnimatedSource(SkinImage, frame);
                ImageBehavior.SetRepeatBehavior(SkinImage, System.Windows.Media.Animation.RepeatBehavior.Forever);
            }
            else
            {
                SkinImage.Source = frame;
            }
            // 换皮肤时新图淡入，避免整屏硬切
            FadeInSkin();
        }
        catch
        {
            SkinImage.Source = null;
        }
    }

    /// <summary>皮肤图淡入：只在真正换了图时播，避免每次切游戏都闪一下。</summary>
    private void FadeInSkin()
    {
        var target = Math.Clamp(_settings.SkinOpacity, 0.3, 1.0);
        SkinImage.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, target, new Duration(TimeSpan.FromMilliseconds(320)))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    /// <summary>进度条流光开关：切换进行中循环扫过，结束后停掉。</summary>
    private void SetProgressShine(bool on)
    {
        if (Progress.Template?.FindName("Shine", Progress) is not TranslateTransform shine) return;
        if (on)
        {
            shine.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-90, 520, new Duration(TimeSpan.FromMilliseconds(1100)))
                { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            shine.BeginAnimation(TranslateTransform.XProperty, null);
            shine.X = -90;
        }
    }

    // ================= 设置 =================

    private void BtnSettings_Click(object sender, RoutedEventArgs e) => ShowSettings();

    private void ShowSettings()
    {
        var root = DialogRoot("游戏路径设置", out var closeBtn);

        var rows = new StackPanel { Margin = new Thickness(24, 4, 24, 0) };
        var editors = new Dictionary<string, (TextBox Game, TextBox Pack)>();
        foreach (var vm in _games)
        {
            rows.Children.Add(new TextBlock
            {
                Text = vm.Def.DisplayName,
                FontSize = (double)FindResource("FsBody"),
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimary"),
                Margin = new Thickness(0, 14, 0, 8),
            });
            var gTb = RowEditor(rows, "游戏目录", vm.Settings.GamePath);
            var pTb = RowEditor(rows, "资源替换包", vm.Settings.PackPath);
            editors[vm.Def.Id] = (gTb, pTb);
        }
        var sv = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(sv, 1);
        root.Children.Add(sv);

        var foot = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 24, 20),
        };
        var save = new Button
        {
            Content = "保存",
            Style = (Style)FindResource("PillButton"),
            Padding = new Thickness(28, 8, 28, 8),
            Background = (Brush)FindResource("Accent"),
            Foreground = (Brush)FindResource("OnAccent"),
            FontWeight = FontWeights.SemiBold,
        };
        save.Click += (_, _) =>
        {
            foreach (var vm in _games)
            {
                var (g, p) = editors[vm.Def.Id];
                vm.Settings.GamePath = g.Text.Trim();
                vm.Settings.PackPath = p.Text.Trim();
            }
            _settings.Save();
            CloseOverlay();
            RefreshStatus();
        };
        foot.Children.Add(save);
        Grid.SetRow(foot, 2);
        root.Children.Add(foot);

        closeBtn.Click += (_, _) => CloseOverlay();
        OpenOverlay(root);
    }

    private TextBox RowEditor(StackPanel parent, string label, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = (double)FindResource("FsSmall"),
            // 原来用 #6B7284，在 #171A23 底上对比度不足 4.5:1，读起来发虚
            Foreground = (Brush)FindResource("TextDim"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var tb = new TextBox
        {
            Text = value,
            Style = (Style)FindResource("RoundedTextBox"),
        };
        Grid.SetColumn(tb, 1);
        grid.Children.Add(tb);
        var browse = new Button
        {
            Content = "浏览",
            Style = (Style)FindResource("PillButton"),
            Margin = new Thickness(8, 0, 0, 0),
        };
        browse.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                CheckFileExists = false,
                ValidateNames = false,
                FileName = "选择此文件夹",
                InitialDirectory = Directory.Exists(tb.Text) ? tb.Text : AppLayout.AppDir,
            };
            if (dlg.ShowDialog() == true)
            {
                var dir = Path.GetDirectoryName(dlg.FileName);
                if (dir != null) tb.Text = dir;
            }
        };
        Grid.SetColumn(browse, 2);
        grid.Children.Add(browse);
        parent.Children.Add(grid);
        return tb;
    }

    // ================= 确认 / 提示弹窗 =================

    private TaskCompletionSource<bool>? _dialogTcs;

    private Grid DialogRoot(string title, out Button closeBtn)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new Grid { Margin = new Thickness(24, 20, 16, 8) };
        head.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = (double)FindResource("FsTitle"),
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        closeBtn = new Button
        {
            Style = (Style)FindResource("IconButton"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        closeBtn.Content = new TextBlock
        {
            Style = (Style)FindResource("GlyphText"),
            Text = "\uE8BB",
            FontSize = 12,
        };
        head.Children.Add(closeBtn);
        root.Children.Add(head);
        return root;
    }

    // ================= 采集 Persistent =================

    /// <summary>
    /// 把当前游戏目录的 Persistent 热更内容复制进资源替换包：
    /// 官服/B服 → 官服镜像，国际服 → 国际服镜像。切换到对应服时会自动带上。
    /// </summary>
    private async void BtnPersistent_Click(object sender, RoutedEventArgs e)
    {
        var game = _current;
        try
        {
            if (string.IsNullOrWhiteSpace(game.Settings.GamePath) || !Directory.Exists(game.Settings.GamePath))
            {
                await Alert($"{game.Def.DisplayName} 的游戏目录未设置或不存在，请先在「游戏路径设置」中配置。");
                return;
            }
            if (string.IsNullOrWhiteSpace(game.Settings.PackPath) || !Directory.Exists(game.Settings.PackPath))
            {
                await Alert($"{game.Def.DisplayName} 的资源替换包目录未设置或不存在。");
                return;
            }

            var kind = Engine().Detect(out _);
            var dataFolder = game.Def.DataFolder(kind);
            var src = Path.Combine(game.Settings.GamePath, dataFolder, "Persistent");
            if (!Directory.Exists(src))
            {
                await Alert($"未找到 {dataFolder}\\Persistent。\n请先在当前服（{game.Def.Server(kind).Name}）进入游戏，等待热更下载完成后退出，再点此按钮。");
                return;
            }

            long total = 0;
            int count = 0;
            foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
            {
                total += new FileInfo(f).Length;
                count++;
            }

            var mirror = kind == ServerKind.International
                ? game.Def.PackServerFolderInternational
                : game.Def.PackServerFolderOfficial;
            var dst = Path.Combine(game.Settings.PackPath, mirror, dataFolder, "Persistent");

            var ok = await Confirm(
                $"当前服务器：{game.Def.Server(kind).Name}（Persistent 共 {count} 个文件，约 {total / 1048576:0} MB）\n\n" +
                $"将复制到替换包：\n{dst}\n\n继续吗？（已有内容会被覆盖更新）");
            if (!ok) return;

            SetStage("正在采集 Persistent…");
            var (files, bytes) = await Task.Run(() => CopyDir(src, dst));
            await Alert($"✔ 已复制 {files} 个文件（{bytes / 1048576:0} MB）。\n之后切换到该服时会自动带上这些热更内容。");
        }
        catch (Exception ex)
        {
            await Alert("采集失败：" + ex.Message);
        }
    }

    private static (int Files, long Bytes) CopyDir(string src, string dst)
    {
        int files = 0;
        long bytes = 0;
        var buffer = new byte[1024 * 1024];
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dst, Path.GetRelativePath(src, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                bytes += read;
            }
            files++;
        }
        return (files, bytes);
    }

    private Task<bool> Confirm(string message) => ShowDialog(message, showCancel: true);

    private async Task Alert(string message)
    {
        SetStage(message.Split('\n')[0]);
        await ShowDialog(message, showCancel: false);
    }

    /// <summary>提示框的语义类型：决定图标与强调色，警告和错误不再和普通提示长得一样。</summary>
    private enum DialogKind { Info, Warning, Error }

    /// <summary>按文案推断语义类型：调用方多数是直接抛异常消息进来，不逐个改签名。</summary>
    private static DialogKind InferKind(string message)
    {
        if (message.StartsWith("✔")) return DialogKind.Info;
        if (message.Contains("失败") || message.Contains("异常") || message.Contains("不存在") ||
            message.Contains("未设置") || message.Contains("未找到"))
            return DialogKind.Error;
        if (message.StartsWith("⚠") || message.Contains("即将") || message.Contains("继续吗"))
            return DialogKind.Warning;
        return DialogKind.Info;
    }

    private Task<bool> ShowDialog(string message, bool showCancel) =>
        ShowDialog(message, showCancel, InferKind(message));

    private Task<bool> ShowDialog(string message, bool showCancel, DialogKind kind)
    {
        _dialogTcs = new TaskCompletionSource<bool>();
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var (glyph, tint) = kind switch
        {
            DialogKind.Warning => ("\uE7BA", Color.FromRgb(0xE8, 0xB4, 0x5A)),
            DialogKind.Error => ("\uEA39", Color.FromRgb(0xE8, 0x73, 0x6F)),
            _ => ("\uE946", Color.FromRgb(0x6F, 0xB8, 0xE8)),
        };

        var body = new Grid { Margin = new Thickness(26, 26, 26, 12) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(Color.FromArgb(0x26, tint.R, tint.G, tint.B)),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 16, 0),
            Child = new TextBlock
            {
                Style = (Style)FindResource("GlyphText"),
                Text = glyph,
                FontSize = 19,
                Foreground = new SolidColorBrush(tint),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(icon, 0);
        body.Children.Add(icon);

        var text = new TextBlock
        {
            Text = message,
            FontSize = (double)FindResource("FsBody"),
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(text, 1);
        body.Children.Add(text);
        Grid.SetRow(body, 0);
        root.Children.Add(body);

        var btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 26, 22),
        };
        // 纯提示（Alert）不该出现「取消」按钮，只有确认框才需要
        if (showCancel)
        {
            var cancel = new Button
            {
                Content = "取消",
                Style = (Style)FindResource("PillButton"),
                Padding = new Thickness(22, 8, 22, 8),
                Margin = new Thickness(0, 0, 10, 0),
            };
            cancel.Click += (_, _) => { _dialogTcs?.TrySetResult(false); CloseOverlay(); };
            btns.Children.Add(cancel);
        }
        var ok = new Button
        {
            Content = "确定",
            Style = (Style)FindResource("PillButton"),
            Padding = new Thickness(26, 8, 26, 8),
            Background = (Brush)FindResource("Accent"),
            Foreground = (Brush)FindResource("OnAccent"),
            FontWeight = FontWeights.SemiBold,
        };
        ok.Click += (_, _) => { _dialogTcs?.TrySetResult(true); CloseOverlay(); };
        btns.Children.Add(ok);
        Grid.SetRow(btns, 1);
        root.Children.Add(btns);

        OpenOverlay(root);
        return _dialogTcs.Task;
    }

    // ================= 弹层基础 =================

    private void OpenOverlay(FrameworkElement content)
    {
        PopupHost.Child = content;
        Overlay.Visibility = Visibility.Visible;
        // 淡入 + 轻微放大：原来直接切 Visibility，弹窗是「啪」一下出现的
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Overlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(160))) { EasingFunction = ease });
        PopupScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.96, 1, new Duration(TimeSpan.FromMilliseconds(200))) { EasingFunction = ease });
        PopupScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.96, 1, new Duration(TimeSpan.FromMilliseconds(200))) { EasingFunction = ease });
    }

    private void CloseOverlay()
    {
        // 统一在这里收尾：皮肤/设置弹层没有 TCS，而确认框被「点背景」关掉时
        // 必须给结果，否则 await 会永远挂住。之前 TCS 用完不清，下一次点背景
        // 会把结果塞进早已完成的旧 TCS 里。
        var tcs = _dialogTcs;
        _dialogTcs = null;
        tcs?.TrySetResult(false);
        Overlay.BeginAnimation(OpacityProperty, null);
        Overlay.Opacity = 0;
        PopupScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PopupScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Overlay.Visibility = Visibility.Collapsed;
        PopupHost.Child = null;
    }

    private void OverlayBg_MouseDown(object sender, MouseButtonEventArgs e) => CloseOverlay();

    // ================= 日志 =================

    private void BtnLog_Click(object sender, RoutedEventArgs e) =>
        ShowLog(LogPanel.Visibility != Visibility.Visible, persist: true);

    private void ShowLog(bool show, bool temp = false, bool persist = false)
    {
        LogPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        BtnLog.Content = show ? "收起日志" : "查看日志";
        if (persist)
        {
            _settings.ShowLog = show;
            _settings.Save();
        }
    }

    /// <summary>
    /// 追加一行日志。原来是 LogText.Text += ...，每加一行就重建整串并让 TextBlock
    /// 整体重排（几百行时肉眼可见地卡）；改成 ObservableCollection 后追加是 O(1)。
    /// </summary>
    private void AppendLog(string line)
    {
        if (_logLines.Count >= MaxLogLines) _logLines.RemoveAt(0);
        _logLines.Add(line);
        LogEmpty.Visibility = Visibility.Collapsed;
        LogScroller.ScrollToEnd();
    }

    // ================= 窗口控制 =================

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMax_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
