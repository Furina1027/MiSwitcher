using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiSwitcher.Services;

namespace MiSwitcher.ViewModels;

public sealed partial class SkinItemViewModel : ObservableObject
{
    /// <summary>null 表示「不使用皮肤」那一格。</summary>
    public SkinItemViewModel(SkinItem? item, ImageSource? thumbnail)
    {
        Item = item;
        Thumbnail = thumbnail;
    }

    public SkinItem? Item { get; }
    public ImageSource? Thumbnail { get; }
    public string Name => Item?.Name ?? "不使用皮肤";
    public string Tooltip => Item == null ? "恢复默认渐变背景" : Item.Source + " / " + Item.Name;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class SkinsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly ISkinApplier _skin;

    public SkinsViewModel(AppSettings settings, ISkinApplier skin)
    {
        _settings = settings;
        _skin = skin;
        _opacity = Math.Clamp(settings.SkinOpacity, 0.3, 1.0);
        Reload();
    }

    public ObservableCollection<SkinItemViewModel> Skins { get; } = new();

    [ObservableProperty]
    private double _opacity;

    partial void OnOpacityChanged(double value) => _skin.SetOpacity(value);

    [RelayCommand]
    public void Reload()
    {
        Skins.Clear();
        Skins.Add(new SkinItemViewModel(null, null));
        foreach (var s in SkinStore.Scan())
            Skins.Add(new SkinItemViewModel(s, SkinStore.LoadThumb(s.Path)));
        MarkSelection();
    }

    [RelayCommand]
    private void Pick(SkinItemViewModel vm)
    {
        _skin.Apply(SkinStore.ToStoredPath(vm.Item?.Path), Opacity);
        MarkSelection();
    }

    private void MarkSelection()
    {
        // 两边都归一化成「存进配置时的形态」再比：「不使用皮肤」那格的 Item 为 null（空串），
        // 而「背景图」目录下的皮肤存的是文件名 —— 直接拿绝对路径比会永远匹配不上
        foreach (var vm in Skins)
            vm.IsSelected = string.Equals(SkinStore.ToStoredPath(vm.Item?.Path), _settings.SkinFile,
                StringComparison.OrdinalIgnoreCase);
    }
}
