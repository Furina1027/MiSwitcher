using System.Text;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using MiSwitcher.Services;
using MiSwitcher.ViewModels;
using MiSwitcher.Views;
using MiSwitcher.Views.Pages;
using Wpf.Ui;
using Wpf.Ui.Abstractions;

namespace MiSwitcher;

public partial class App : Application
{
    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 旧切换器配置文件为 GBK 编码，.NET Core 需注册代码页提供程序
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(Dump(args.Exception), "米家三合一切换器",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var services = new ServiceCollection();
        ConfigureServices(services);
        _services = services.BuildServiceProvider();

        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(AppSettings.Load());

        services.AddSingleton<IAccentService, AccentService>();
        services.AddSingleton<IContentDialogService, ContentDialogService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<IPackGenerator, PackGenerator>();
        services.AddSingleton<INavigationViewPageProvider, PageProvider>();
        services.AddSingleton<INavigationService, NavigationService>();

        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<ISkinApplier>(sp => sp.GetRequiredService<MainWindowViewModel>());
        services.AddSingleton<SkinsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<PackGenViewModel>();

        services.AddTransient<DashboardPage>();
        services.AddTransient<SkinsPage>();
        services.AddTransient<SettingsPage>();
        services.AddTransient<PackGenPage>();
        services.AddTransient<MainWindow>();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    private static string Dump(Exception ex)
    {
        var sb = new StringBuilder();
        for (var e = (Exception?)ex; e != null; e = e.InnerException)
        {
            sb.AppendLine(e.GetType().Name + ": " + e.Message);
            sb.AppendLine(e.StackTrace);
            sb.AppendLine("——");
        }
        return sb.ToString();
    }
}
