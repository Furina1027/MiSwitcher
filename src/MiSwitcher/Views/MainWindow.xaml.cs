using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;
using MiSwitcher.Services;
using MiSwitcher.ViewModels;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace MiSwitcher.Views;

public partial class MainWindow : FluentWindow
{
    private readonly MainWindowViewModel _vm;
    private readonly OperationGate _gate;
    private readonly AppSettings _settings;
    private readonly IDialogService _confirm;
    private bool _closeRequested;

    public MainWindow(
        MainWindowViewModel vm,
        INavigationService navigation,
        INavigationViewPageProvider pageProvider,
        IContentDialogService dialogs,
        IDialogService confirm,
        OperationGate gate,
        AppSettings settings)
    {
        _vm = vm;
        _gate = gate;
        _settings = settings;
        _confirm = confirm;
        InitializeComponent();
        DataContext = vm;

        Nav.SetPageProviderService(pageProvider);
        navigation.SetNavigationControl(Nav);
        dialogs.SetDialogHost(DialogHost);

        Nav.SelectionChanged += OnNavSelectionChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _gate.StateChanged += OnGateStateChanged;
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // SelectedItem 的 setter 是 protected，只能靠 Navigate 反向选中：
        // NavigationView 内部会把 SelectedItem 指向当前项并触发 SelectionChanged。
        if (_vm.InitialSelection is { } item) Nav.Navigate(item.Id);
        // VM 构造时的 Reapply 早于这里订阅，不会触发交叉淡入，启动时补一次
        PlayBackdropFade();
    }

    private void OnNavSelectionChanged(NavigationView sender, RoutedEventArgs args)
        => _vm.HandleNavSelection(sender.SelectedItem);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindowViewModel.SkinSource)) return;
        PlayBackdropFade();
    }

    /// <summary>新背景层从透明淡入盖住旧层，视觉上是旧图溶入新图。</summary>
    private void PlayBackdropFade()
    {
        var res = Application.Current.Resources;
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = (Duration)res["DurSlow"],
            EasingFunction = (EasingFunctionBase)res["EaseOut"],
            // FillBehavior 必须显式 Stop：默认 HoldEnd 会让动画值一直压着下层的 Opacity 绑定
            FillBehavior = FillBehavior.Stop,
        };
        // 淡入完成后旧层已完全被盖住，可以释放它持有的图片（大 GIF 解码后占内存不小）。
        // 连续快速切换时动画会被替换、被中断的 Completed 不会触发，最多残留一层，可接受。
        fade.Completed += (_, _) => _vm.ClearPreviousBackdrop();
        BackdropNew.BeginAnimation(OpacityProperty, fade);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeRequested || !_gate.IsBusy)
        {
            _settings.Flush();
            return;
        }

        // 先拦下关闭，问完再决定。ContentDialog 是异步的，而 OnClosing 必须同步返回，
        // 所以这里只负责取消，真正的确认放到 ConfirmCloseAsync 里。
        e.Cancel = true;
        _ = ConfirmCloseAsync();
    }

    private async Task ConfirmCloseAsync()
    {
        // 与其余确认框统一走 ContentDialog，不再混用系统 MessageBox（两套视觉语言并存）
        var go = await _confirm.ConfirmAsync("正在执行任务",
            "正在执行切换、采集或生成任务。\n\n" +
            "现在退出会中断操作：已完成文件保持原样，但游戏目录可能处于半完成状态，" +
            "下次需要重新切换后再启动游戏。\n\n确定要中断并退出吗？",
            DialogKind.Warning);
        if (!go) return;

        _closeRequested = true;
        IsEnabled = false;
        _gate.RequestCancel();
    }

    /// <summary>取消完成后（OperationGate 退出）再真正关窗。</summary>
    private void OnGateStateChanged()
    {
        Nav.IsEnabled = !_gate.IsBusy;
        if (!_closeRequested || _gate.IsBusy) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _settings.Flush();
            Close();
        }));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _gate.StateChanged -= OnGateStateChanged;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        Nav.SelectionChanged -= OnNavSelectionChanged;
        _settings.Flush();
    }
}
