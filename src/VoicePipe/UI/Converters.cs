using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace VoicePipe.UI;

/// <summary>bool → 主题语义色（完全从当前主题资源解析，禁止硬编码偏色）。</summary>
public class BoolToColorConverter : IValueConverter
{
    public static readonly BoolToColorConverter Instance = new();

    private static readonly Color FallbackOn  = Color.FromRgb(0x34, 0xB3, 0x7E);
    private static readonly Color FallbackOff = Color.FromRgb(0x66, 0x6E, 0x7B);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool active = value is true;
        string key = active ? "AccentColor" : "TextMutedColor";
        if (Application.Current?.TryFindResource(key) is Color c)
            return c;
        return active ? FallbackOn : FallbackOff;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>bool → 取反（用于按钮 IsEnabled 绑定）</summary>
public class BoolNegateConverter : IValueConverter
{
    public static readonly BoolNegateConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

/// <summary>bool True → Visible, False → Collapsed</summary>
public class BoolToVisibilityConverter : IValueConverter
{
    public static readonly BoolToVisibilityConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>bool True → Collapsed, False → Visible（取反版）</summary>
public class BoolToInvVisibilityConverter : IValueConverter
{
    public static readonly BoolToInvVisibilityConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>float (0~1) → Width（峰值条宽度）</summary>
public class PeakToWidthConverter : IValueConverter
{
    public static readonly PeakToWidthConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double maxWidth = parameter is string s && double.TryParse(s, out var d) ? d : 52;
        return value is float f ? Math.Clamp((double)f, 0, 1) * maxWidth : 0.0;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>
/// float 峰值 → 笔刷：达到/超过 0.99（接近满刻度）时返回主题 ClipBrush（低饱和削波红），
/// 否则返回主题 AccentBrush（唯一强调色）。
/// </summary>
public class PeakToClipBrushConverter : IValueConverter
{
    public static readonly PeakToClipBrushConverter Instance = new();

    private static readonly Brush FallbackClip   = new SolidColorBrush(Color.FromRgb(0xD4, 0x5B, 0x5B));
    private static readonly Brush FallbackNormal = new SolidColorBrush(Color.FromRgb(0x34, 0xB3, 0x7E));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool clipping = value is float f && f >= 0.99f;
        string key = clipping ? "ClipBrush" : "AccentBrush";
        Brush fallback = clipping ? FallbackClip : FallbackNormal;
        return (Application.Current?.TryFindResource(key) as Brush) ?? fallback;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>
/// RadioButton/分段按钮绑定字符串值：Convert(value, param) = (value == param)；
/// ConvertBack：IsChecked=true 时返回 param，false 返回 DoNothing（不触发更新）。
/// </summary>
public class StringEqualConverter : IValueConverter
{
    public static readonly StringEqualConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string s && parameter is string p && string.Equals(s, p, StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true && parameter is string p ? p : System.Windows.Data.Binding.DoNothing;
}
