using System.Globalization;
using System.Windows.Data;

namespace MiSwitcher.Converters;

/// <summary>
/// 把「当前选中下标」与 ConverterParameter 里的下标比较，供分段单选绑定 IsChecked。
/// 选中时回写该下标，未选中时返回 DoNothing，避免把当前选中项取消掉。
/// </summary>
public sealed class IndexEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int index && TryParse(parameter, out var target) && index == target;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true && TryParse(parameter, out var target) ? target : Binding.DoNothing;

    private static bool TryParse(object? parameter, out int target)
        => int.TryParse(parameter as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out target);
}
