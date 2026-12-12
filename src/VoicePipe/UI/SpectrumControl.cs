using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VoicePipe.UI;

/// <summary>
/// 顺滑圆角柱状频谱控件：配合 60fps 阻尼频谱数据，呈现类似网页 Demo 的现代圆角柱状跳动效果。
/// </summary>
public class SpectrumControl : Control
{
    private Brush? _cachedBrushRef;
    private Brush? _cachedFill;
    private Brush? _cachedBaseFill;

    public static readonly DependencyProperty SpectrumDataProperty =
        DependencyProperty.Register(nameof(SpectrumData), typeof(float[]),
            typeof(SpectrumControl),
            new FrameworkPropertyMetadata(Array.Empty<float>(),
                FrameworkPropertyMetadataOptions.AffectsRender));

    public float[] SpectrumData
    {
        get => (float[])GetValue(SpectrumDataProperty);
        set => SetValue(SpectrumDataProperty, value);
    }

    public static readonly DependencyProperty LineBrushProperty =
        DependencyProperty.Register(nameof(LineBrush), typeof(Brush),
            typeof(SpectrumControl),
            new FrameworkPropertyMetadata(Brushes.White,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        dc.DrawRectangle(Background ?? Brushes.Transparent, null, new Rect(0, 0, w, h));

        var data = SpectrumData;
        if (data == null || data.Length == 0) return;

        var brush = LineBrush ?? Brushes.White;
        if (_cachedFill == null || !ReferenceEquals(_cachedBrushRef, brush))
        {
            Color c = brush is SolidColorBrush scb ? scb.Color : Colors.White;
            var active = new SolidColorBrush(Color.FromArgb(224, c.R, c.G, c.B));
            active.Freeze();
            var rest = new SolidColorBrush(Color.FromArgb(56, c.R, c.G, c.B));
            rest.Freeze();
            _cachedFill = active;
            _cachedBaseFill = rest;
            _cachedBrushRef = brush;
        }

        const double padX = 8.0;
        const double padY = 8.0;
        double drawW = Math.Max(1, w - padX * 2);
        double drawH = Math.Max(4, h - padY * 2);

        // 40 条现代宽间距圆角柱（与网页 Demo 观感一致）
        int bars = Math.Min(40, data.Length);
        const double gap = 3.0;
        double barW = (drawW - gap * (bars - 1)) / bars;
        if (barW < 2.0) barW = 2.0;

        for (int i = 0; i < bars; i++)
        {
            int srcIdx = (int)((double)i * data.Length / bars);
            double v = Math.Clamp(data[srcIdx], 0f, 1f);
            double barH = Math.Max(2.5, v * drawH);
            double x = padX + i * (barW + gap);
            double y = h - padY - barH;
            double r = Math.Min(barW * 0.5, 2.5);
            dc.DrawRoundedRectangle(v > 0.01 ? _cachedFill : _cachedBaseFill, null, new Rect(x, y, barW, barH), r, r);
        }
    }
}
