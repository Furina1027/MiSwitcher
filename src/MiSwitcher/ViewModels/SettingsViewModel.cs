using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using MiSwitcher.Services;

namespace MiSwitcher.ViewModels;

public sealed partial class PathEditorViewModel : ObservableObject
{
    public PathEditorViewModel(string gameName, GameSettings settings)
    {
        GameName = gameName;
        Settings = settings;
        _gamePath = settings.GamePath;
        _packPath = settings.PackPath;
    }

    public string GameName { get; }
    public GameSettings Settings { get; }

    [ObservableProperty]
    private string _gamePath;

    [ObservableProperty]
    private string _packPath;

    [RelayCommand]
    private void BrowseGamePath() => GamePath = Browse(Directory.Exists(GamePath) ? GamePath : AppLayout.AppDir) ?? GamePath;

    [RelayCommand]
    private void BrowsePackPath() => PackPath = Browse(Directory.Exists(PackPath) ? PackPath : AppLayout.PacksRoot) ?? PackPath;

    private static string? Browse(string initialDir)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择文件夹",
            InitialDirectory = initialDir,
        };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly DashboardViewModel _dashboard;
    private readonly IDialogService _dialogs;
    private readonly OperationGate _gate;

    public SettingsViewModel(AppSettings settings, DashboardViewModel dashboard, IDialogService dialogs,
        OperationGate gate)
    {
        _settings = settings;
        _dashboard = dashboard;
        _dialogs = dialogs;
        _gate = gate;
        Reload();
    }

    public ObservableCollection<PathEditorViewModel> Editors { get; } = new();

    [ObservableProperty]
    private bool _cleanPersistentOnRegionSwitch;

    [RelayCommand]
    public void Reload()
    {
        Editors.Clear();
        foreach (var g in _dashboard.Games)
            Editors.Add(new PathEditorViewModel(g.DisplayName, g.Settings));
        CleanPersistentOnRegionSwitch = _settings.CleanPersistentOnRegionSwitch;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_gate.IsBusy)
        {
            await _dialogs.AlertAsync("有操作正在进行", "切换、采集 Persistent 或生成替换包尚未结束，请完成后再修改路径。",
                DialogKind.Info);
            return;
        }

        foreach (var e in Editors)
        {
            e.Settings.GamePath = e.GamePath.Trim();
            e.Settings.PackPath = e.PackPath.Trim();
        }

        // 路径填错时原先要等回主界面看到「路径未配置」才知道，这里当场提示一次。
        // 空路径是允许的（该游戏暂不启用），所以只校验「填了但不存在」。
        var problems = new List<string>();
        foreach (var e in Editors)
        {
            if (e.Settings.GamePath.Length > 0 && !Directory.Exists(e.Settings.GamePath))
                problems.Add($"{e.GameName} 的游戏目录不存在：\n{e.Settings.GamePath}");
            if (e.Settings.PackPath.Length > 0 && !Directory.Exists(e.Settings.PackPath))
                problems.Add($"{e.GameName} 的资源替换包目录不存在：\n{e.Settings.PackPath}");
        }
        if (problems.Count > 0)
        {
            var go = await _dialogs.ConfirmAsync("路径可能有问题",
                string.Join("\n\n", problems) + "\n\n目录可能还没创建，也可能填错了。仍要保存吗？",
                DialogKind.Warning);
            if (!go) return;
        }

        _settings.CleanPersistentOnRegionSwitch = CleanPersistentOnRegionSwitch;
        _settings.Save();
        _settings.Flush();
        _dashboard.RefreshStatus();
        await _dialogs.AlertAsync("已保存", "游戏目录与资源替换包路径已更新。", DialogKind.Info);
    }
}
