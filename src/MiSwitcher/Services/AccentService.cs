using System.Windows;
using System.Windows.Media;
using MiSwitcher.Models;
using Wpf.Ui.Appearance;

namespace MiSwitcher.Services;

public interface IAccentService
{
    void Apply(GameDefinition game);
}

/// <summary>
/// 把当前游戏的主题色同时写进两套资源：
/// · 本项目自己的 Accent / AccentSoft / AccentLine / AccentWash / AccentGlow / AccentDeep / OnAccent
/// · WPF-UI 的 ApplicationAccentColorManager（Fluent 控件、对话框按钮、导航选中指示用）
/// 两套保持同色，混用自绘样式与 WPF-UI 控件时不会各说各话。
/// 主题色由实色 + 四个固定透明度的变体组成，卡片底色、描边、光晕都从变体取，
/// 换游戏时不需要逐个控件改颜色。
/// </summary>
public sealed class AccentService : IAccentService
{
    public void Apply(GameDefinition game)
    {
        var accent = Parse(game.Accent);
        var deep = Parse(game.AccentDeep);

        var res = Application.Current.Resources;
        // Color 版本：DropShadowEffect.Color / GradientStop.Color 只吃 Color，不能用画刷资源
        res["AccentColor"] = accent;
        res["AccentDeepColor"] = deep;
        res["Accent"] = new SolidColorBrush(accent);
        res["AccentSoft"] = Alpha(accent, 0x33);   // 20%  chip / 徽标底色
        res["AccentLine"] = Alpha(accent, 0x73);   // 45%  描边
        res["AccentWash"] = Alpha(accent, 0x1A);   // 10%  卡片选中态底色
        res["AccentGlow"] = Alpha(accent, 0x4D);   // 30%  光晕
        res["AccentDeep"] = new SolidColorBrush(deep);
        // 主题色够亮就压深色字，否则白字（绝区零的青、深紫都偏亮）
        res["OnAccent"] = new SolidColorBrush(
            accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114 > 140
                ? Color.FromRgb(0x16, 0x12, 0x08)
                : Colors.White);

        ApplicationAccentColorManager.Apply(accent, ApplicationTheme.Dark);
    }

    private static SolidColorBrush Alpha(Color c, byte a) =>
        new(Color.FromArgb(a, c.R, c.G, c.B));

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
