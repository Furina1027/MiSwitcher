using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Abstractions;

namespace MiSwitcher.Services;

/// <summary>
/// 导航页面由 DI 容器解析：页面构造函数注入自己的 ViewModel，
/// 页面实例每次导航重新创建，但 ViewModel 是单例，状态（选中游戏、日志）不会丢。
/// </summary>
public sealed class PageProvider : INavigationViewPageProvider
{
    private readonly IServiceProvider _services;

    public PageProvider(IServiceProvider services) => _services = services;

    public object? GetPage(Type pageType) => _services.GetService(pageType);
}
