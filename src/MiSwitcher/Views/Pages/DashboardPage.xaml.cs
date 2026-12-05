using System.Windows.Controls;
using MiSwitcher.ViewModels;

namespace MiSwitcher.Views.Pages;

public partial class DashboardPage : UserControl
{
    public DashboardPage(DashboardViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
