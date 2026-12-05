using CommunityToolkit.Mvvm.ComponentModel;
using MiSwitcher.Models;

namespace MiSwitcher.ViewModels;

/// <summary>
/// 服务器卡片的界面状态。三态（默认 / hover / 选中）全部由 XAML 触发器根据
/// IsTarget 与 IsMouseOver 决定，这里只管这两个布尔量与一行提示文案。
/// </summary>
public sealed partial class ServerCardViewModel : ObservableObject
{
    public ServerCardViewModel(ServerInfo info) => Info = info;

    public ServerInfo Info { get; }

    public ServerKind Kind => Info.Kind;
    public string Name => Info.Name;
    public string LoginDesc => Info.LoginDesc;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    private bool _isCurrent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    private bool _isTarget;

    /// <summary>卡片底部那行：明确告诉用户这张卡现在是什么状态、点它会发生什么。</summary>
    public string Hint => IsTarget
        ? (IsCurrent ? "当前所在服务器" : "已选定 · 点击「切换」执行")
        : (IsCurrent ? "当前所在服务器" : "点击选择");
}
