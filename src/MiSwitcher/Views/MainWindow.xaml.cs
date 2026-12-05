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
    private bool _closeRequested;

    public MainWindow(
        MainWindowViewModel vm,
        INavigationService navigation,
        INavigationViewPageProvider pageProvider,
        IContentDialogService dialogs,
        OperationGate gate,
        AppSettings settings)
    {
        _vm = vm;
        _gate = gate;
        _settings = settings;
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
    }

    private void OnNavSelectionChanged(NavigationView sender, RoutedEventArgs args)
        => _vm.HandleNavSelection(sender.SelectedItem);

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindowViewModel.SkinSource)) return;
        // FillBehavior 必须显式 Stop：默认 HoldEnd 会让动画值一直压着
        // Opacity="{Binding SkinOpacity}" 这条绑定，换过一次皮肤后拖不透明度滑杆就不动了
        SkinImage.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            From = 0,
            To = _vm.SkinOpacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(360)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        });
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeRequested || !_gate.IsBusy)
        {
            _settings.Flush();
            return;
        }

        e.Cancel = true;
        var answer = System.Windows.MessageBox.Show(
            "正在执行切换、采集或生成任务。\n\n" +
            "现在退出会中断操作：已完成文件保持原样，但游戏目录可能处于半完成状态，" +
            "下次需要重新切换后再启动游戏。\n\n确定要中断并退出吗？",
            "米家三合一切换器", System.Windows.MessageBoxButton.YesNo, MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);
        if (answer != System.Windows.MessageBoxResult.Yes) return;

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
