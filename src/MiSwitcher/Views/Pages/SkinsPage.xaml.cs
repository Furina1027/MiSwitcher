using System.Windows.Controls;
using MiSwitcher.ViewModels;

namespace MiSwitcher.Views.Pages;

public partial class SkinsPage : UserControl
{
    public SkinsPage(SkinsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        // 单例 VM：每次进来重新扫描，新放进「背景图」的图不用再手点「重新扫描」
        Loaded += (_, _) => vm.Reload();
    }
}
