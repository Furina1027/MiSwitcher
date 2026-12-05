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
/// · 本项目自己的 Accent / AccentSoft / AccentDeep / OnAccent（自绘控件用）
/// · WPF-UI 的 ApplicationAccentColorManager（Fluent 控件、对话框按钮、导航选中指示用）
/// 两套保持同色，混用自绘样式与 WPF-UI 控件时不会各说各话。
/// </summary>
public sealed class AccentService : IAccentService
{
    public void Apply(GameDefinition game)
    {
        var accent = Parse(game.Accent);
        var deep = Parse(game.AccentDeep);

        var res = Application.Current.Resources;
        res["Accent"] = new SolidColorBrush(accent);
        res["AccentSoft"] = new SolidColorBrush(Color.FromArgb(0x33, accent.R, accent.G, accent.B));
        res["AccentDeep"] = new SolidColorBrush(deep);
        // 主题色够亮就压深色字，否则白字（绝区零的青、深紫都偏亮）
        res["OnAccent"] = new SolidColorBrush(
            accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114 > 140
                ? Color.FromRgb(0x16, 0x12, 0x08)
                : Colors.White);

        ApplicationAccentColorManager.Apply(accent, ApplicationTheme.Dark);
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
