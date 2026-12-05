using System.Windows.Media;
using System.Windows.Media.Imaging;
using MiSwitcher.Models;
using MiSwitcher.Services;

namespace MiSwitcher.ViewModels;

/// <summary>侧边栏里的一个游戏项。选中态由 NavigationView 的 IsActive 表达，这里只提供数据。</summary>
public sealed class GameItemViewModel
{
    public GameItemViewModel(GameDefinition def, GameSettings settings)
    {
        Def = def;
        Settings = settings;
        Icon = LoadIcon(def.IconPath);
    }

    public GameDefinition Def { get; }
    public GameSettings Settings { get; }

    public string Id => Def.Id;
    public string DisplayName => Def.DisplayName;
    public string Subtitle => Def.Subtitle;

    /// <summary>侧边栏只有 236px，副标题取「·」前那段（"Genshin Impact"）才排得下。</summary>
    public string ShortSubtitle => Def.Subtitle.Split('·')[0].Trim();

    public ImageSource? Icon { get; }

    private static ImageSource? LoadIcon(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri("pack://application:,,,/" + path);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
