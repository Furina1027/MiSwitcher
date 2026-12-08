using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Abstractions;

namespace MiSwitcher.Services;

/// <summary>
/// 导航页面由 DI 容器解析：页面构造函数注入自己的 ViewModel。
/// 页面与 ViewModel 都是单例，来回导航不会重建 UI 树，日志滚动位置与皮肤缩略图都得以保留。
/// </summary>
public sealed class PageProvider : INavigationViewPageProvider
{
    private readonly IServiceProvider _services;

    public PageProvider(IServiceProvider services) => _services = services;

    public object? GetPage(Type pageType) => _services.GetService(pageType);
}
