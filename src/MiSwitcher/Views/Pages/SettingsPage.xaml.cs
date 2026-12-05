using System.Windows.Controls;
using MiSwitcher.ViewModels;

namespace MiSwitcher.Views.Pages;

public partial class SettingsPage : UserControl
{
    public SettingsPage(SettingsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        // VM 是单例，只在构造时 Reload 过一次；从别处改过路径后再进来必须重读配置，
        // 否则界面上还是旧值，点保存会把旧值写回去
        Loaded += (_, _) => vm.Reload();
    }
}
