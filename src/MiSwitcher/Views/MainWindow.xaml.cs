using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;
using MiSwitcher.ViewModels;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace MiSwitcher.Views;

public partial class MainWindow : FluentWindow
{
    private readonly MainWindowViewModel _vm;

    public MainWindow(
        MainWindowViewModel vm,
        INavigationService navigation,
        INavigationViewPageProvider pageProvider,
        IContentDialogService dialogs)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;

        Nav.SetPageProviderService(pageProvider);
        navigation.SetNavigationControl(Nav);
        dialogs.SetDialogHost(DialogHost);

        Nav.SelectionChanged += OnNavSelectionChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        Loaded += OnLoaded;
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
}
