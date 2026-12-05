using System.Windows.Controls;
using MiSwitcher.ViewModels;

namespace MiSwitcher.Views.Pages;

public partial class PackGenPage : UserControl
{
    public PackGenPage(PackGenViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
