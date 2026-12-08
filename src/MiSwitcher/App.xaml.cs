using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private const string SingleInstanceName = @"Local\MiSwitcher.SingleInstance";
    private ServiceProvider? _services;
    private Mutex? _singleInstance;
    private bool _ownsSingleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, SingleInstanceName, out _ownsSingleInstance);
        if (!_ownsSingleInstance)
        {
            // 能把已有窗口提到前台就直接提，不打扰用户；提不到（那边窗口还没创建完）才提示
            if (!TryActivateExistingWindow())
                MessageBox.Show("米家三合一切换器已经在运行。\n同一个游戏目录同时只允许一个实例操作，请切到已打开的窗口。",
                    "米家三合一切换器", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // 旧切换器配置文件为 GBK 编码，.NET Core 需注册代码页提供程序
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Write("界面异常：" + Dump(args.Exception));
            MessageBox.Show(Dump(args.Exception), "米家三合一切换器",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Write("后台任务异常：" + args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Write("未处理异常：" + args.ExceptionObject + "\n" + (args.ExceptionObject as Exception)?.StackTrace);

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
        services.AddSingleton<OperationGate>();

        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<ISkinApplier>(sp => sp.GetRequiredService<MainWindowViewModel>());
        services.AddSingleton<SkinsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<PackGenViewModel>();

        // 页面用单例：导航来回去重建整棵 UI 树会丢滚动位置，也白白重解码缩略图。
        // ViewModel 本来就是单例，页面复用不会丢状态。
        services.AddSingleton<DashboardPage>();
        services.AddSingleton<SkinsPage>();
        services.AddSingleton<SettingsPage>();
        services.AddSingleton<PackGenPage>();
        services.AddTransient<MainWindow>();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _services?.GetService<AppSettings>()?.Flush(); }
        catch { /* 退出路径不抛异常 */ }
        _services?.Dispose();

        if (_ownsSingleInstance)
        {
            try { _singleInstance?.ReleaseMutex(); } catch { /* 已释放 */ }
        }
        _singleInstance?.Dispose();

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

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SwRestore = 9;

    /// <summary>
    /// 把已运行实例的主窗口提到前台，返回是否成功。
    /// 单文件发布下两个进程的 ProcessName 相同，靠 MainWindowHandle 找；窗口还没创建完时返回 false，
    /// 由调用方退回文字提示。
    /// </summary>
    private static bool TryActivateExistingWindow()
    {
        try
        {
            var me = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(me.ProcessName))
            {
                using (p)
                {
                    if (p.Id == me.Id || p.MainWindowHandle == IntPtr.Zero) continue;
                    // 先 Restore 再设前台：窗口最小化时直接 SetForegroundWindow 不会把它还原
                    ShowWindow(p.MainWindowHandle, SwRestore);
                    return SetForegroundWindow(p.MainWindowHandle);
                }
            }
        }
        catch
        {
            // 枚举进程或读窗口句柄失败（权限不足/进程刚退出）时退回文字提示
        }
        return false;
    }
}
