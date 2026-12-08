using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace MiSwitcher.Services;

public enum DialogKind
{
    Info,
    Warning,
    Error,
}

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message, DialogKind kind = DialogKind.Warning);
    Task AlertAsync(string title, string message, DialogKind kind = DialogKind.Info);
}

/// <summary>
/// 确认框 / 提示框统一走 WPF-UI 的 ContentDialog。
/// 旧实现是自己拼 Grid 塞进 Overlay，再用 TaskCompletionSource 把按钮点击转成 await，
/// 点背景关闭时还得手动补结果，否则 await 永远挂住 —— 这里交给对话框自己收口。
/// </summary>
public sealed class DialogService : IDialogService
{
    private readonly IContentDialogService _dialogs;

    public DialogService(IContentDialogService dialogs) => _dialogs = dialogs;

    public async Task<bool> ConfirmAsync(string title, string message, DialogKind kind = DialogKind.Warning)
    {
        var result = await _dialogs.ShowAsync(Build(title, message, kind, confirm: true), CancellationToken.None);
        return result == ContentDialogResult.Primary;
    }

    public Task AlertAsync(string title, string message, DialogKind kind = DialogKind.Info) =>
        _dialogs.ShowAsync(Build(title, message, kind, confirm: false), CancellationToken.None);

    private static ContentDialog Build(string title, string message, DialogKind kind, bool confirm)
    {
        var (symbol, appearance, tintKey) = kind switch
        {
            DialogKind.Warning => (SymbolRegular.Warning24, ControlAppearance.Caution, "Warning"),
            DialogKind.Error => (SymbolRegular.ErrorCircle24, ControlAppearance.Danger, "Danger"),
            _ => (SymbolRegular.Info24, ControlAppearance.Info, "Info"),
        };

        var tint = (SolidColorBrush)Application.Current.FindResource(tintKey);
        var c = tint.Color;

        var icon = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B)),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 16, 0),
            Child = new SymbolIcon(symbol, 20, false) { Foreground = tint },
        };
        Grid.SetColumn(icon, 0);

        var text = new System.Windows.Controls.TextBlock
        {
            Text = message,
            FontSize = (double)Application.Current.FindResource("FsBody"),
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.FindResource("TextPrimary"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(text, 1);

        var body = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(icon);
        body.Children.Add(text);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = body,
            DialogMaxWidth = 560,
            PrimaryButtonText = confirm ? "确定" : "知道了",
            PrimaryButtonAppearance = appearance,
            DefaultButton = ContentDialogButton.Primary,
            CloseButtonText = "",
        };
        if (confirm) dialog.SecondaryButtonText = "取消";
        // Wpf.Ui 的模板始终渲染 CloseButton（没有可见性绑定），文字为空时只留下一个空框；
        // 这里在模板加载后把它和它占的列一起收掉，避免对话框右下角出现无名按钮。
        dialog.Loaded += (_, _) => HideTemplateCloseButton(dialog);
        return dialog;
    }

    private static bool _warnedMissingCloseButton;

    private static void HideTemplateCloseButton(ContentDialog dialog)
    {
        var template = dialog.Template;
        if (template == null) return;

        if (template.FindName("CloseButton", dialog) is not UIElement closeButton)
        {
            // WPF-UI 升级后模板里的部件名可能变，FindName 静默返回 null，对话框右下角会重新
            // 出现一个没有文字的空按钮。至少留一条日志，别让它悄悄回归。
            if (!_warnedMissingCloseButton)
            {
                _warnedMissingCloseButton = true;
                AppLog.Write("ContentDialog 模板里找不到 CloseButton（WPF-UI 版本可能已变），" +
                             "对话框右下角会出现空按钮。");
            }
            return;
        }

        closeButton.Visibility = Visibility.Collapsed;
        if (template.FindName("CloseColumn", dialog) is ColumnDefinition closeColumn)
            closeColumn.Width = new GridLength(0);
        if (template.FindName("SecondSpacer", dialog) is ColumnDefinition secondSpacer)
            secondSpacer.Width = new GridLength(0);
    }
}
