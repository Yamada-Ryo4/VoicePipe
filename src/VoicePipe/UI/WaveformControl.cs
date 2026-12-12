using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VoicePipe.UI;

/// <summary>
/// 顺滑对称波形可视化控件：将实时峰值包络做平滑与中心镜像渲染，配合淡色半透填充呈现现代音频工作站观感。
/// </summary>
public class WaveformControl : Control
{
    private static readonly Pen _centerLinePen;
    private Pen? _cachedLinePen;
    private Brush? _cachedFillBrush;
    private Brush? _cachedLineBrushRef;
    private float[] _smoothed = Array.Empty<float>();

    static WaveformControl()
    {
        _centerLinePen = new Pen(new SolidColorBrush(Color.FromArgb(36, 161, 161, 170)), 1.0);
        _centerLinePen.Freeze();
    }

    public static readonly DependencyProperty WaveformDataProperty =
        DependencyProperty.Register(nameof(WaveformData), typeof(float[]),
            typeof(WaveformControl),
            new FrameworkPropertyMetadata(Array.Empty<float>(),
                FrameworkPropertyMetadataOptions.AffectsRender));

    public float[] WaveformData
    {
        get => (float[])GetValue(WaveformDataProperty);
        set => SetValue(WaveformDataProperty, value);
    }

    public static readonly DependencyProperty LineBrushProperty =
        DependencyProperty.Register(nameof(LineBrush), typeof(Brush),
            typeof(WaveformControl),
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

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        dc.DrawRectangle(Background ?? Brushes.Transparent, null, new Rect(0, 0, w, h));
        double midY = h * 0.5;
        dc.DrawLine(_centerLinePen, new Point(0, midY), new Point(w, midY));

        var data = WaveformData;
        if (data == null || data.Length < 4) return;

        var lineBrush = LineBrush ?? Brushes.White;
        if (_cachedLinePen == null || !ReferenceEquals(_cachedLineBrushRef, lineBrush))
        {
            _cachedLinePen = new Pen(lineBrush, 1.45)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            if (_cachedLinePen.CanFreeze) _cachedLinePen.Freeze();

            Color fillColor = lineBrush is SolidColorBrush scb ? scb.Color : Colors.White;
            var fill = new SolidColorBrush(Color.FromArgb(42, fillColor.R, fillColor.G, fillColor.B));
            fill.Freeze();
            _cachedFillBrush = fill;
            _cachedLineBrushRef = lineBrush;
        }

        // 将 512 点包络降采样为 ~128 个平滑包络点，消除生硬毛刺，同时保持 60fps 丝滑滚动。
        const int points = 128;
        if (_smoothed.Length != points) _smoothed = new float[points];

        int n = data.Length;
        double bucket = (double)n / points;
        for (int p = 0; p < points; p++)
        {
            int start = (int)(p * bucket);
            int end = Math.Min(n, (int)((p + 1) * bucket) + 1);
            float peak = 0f;
            for (int k = start; k < end; k++)
            {
                float v = MathF.Abs(data[k]);
                if (v > peak) peak = v;
            }
            // 轻度视觉压缩让中等说话音量清晰饱满，同时仍完整保留大声动态
            float shaped = peak > 0.0005f ? MathF.Pow(Math.Clamp(peak, 0f, 1f), 0.72f) : 0f;
            _smoothed[p] = shaped;
        }

        // 3 点空间平滑滤除相邻像素锯齿
        double scaleX = w / (points - 1);
        double maxAmp = h * 0.43;

        var fillGeo = new StreamGeometry();
        var topGeo = new StreamGeometry();
        var botGeo = new StreamGeometry();

        using (var fCtx = fillGeo.Open())
        using (var tCtx = topGeo.Open())
        using (var bCtx = botGeo.Open())
        {
            for (int p = 0; p < points; p++)
            {
                float prev = p > 0 ? _smoothed[p - 1] : _smoothed[p];
                float curr = _smoothed[p];
                float next = p < points - 1 ? _smoothed[p + 1] : _smoothed[p];
                double amp = (prev * 0.25 + curr * 0.5 + next * 0.25) * maxAmp;
                double x = p * scaleX;
                double yTop = midY - amp;
                double yBot = midY + amp;

                if (p == 0)
                {
                    tCtx.BeginFigure(new Point(x, yTop), false, false);
                    bCtx.BeginFigure(new Point(x, yBot), false, false);
                    fCtx.BeginFigure(new Point(x, yTop), true, true);
                }
                else
                {
                    tCtx.LineTo(new Point(x, yTop), true, true);
                    bCtx.LineTo(new Point(x, yBot), true, true);
                    fCtx.LineTo(new Point(x, yTop), false, true);
                }
            }
            for (int p = points - 1; p >= 0; p--)
            {
                float prev = p > 0 ? _smoothed[p - 1] : _smoothed[p];
                float curr = _smoothed[p];
                float next = p < points - 1 ? _smoothed[p + 1] : _smoothed[p];
                double amp = (prev * 0.25 + curr * 0.5 + next * 0.25) * maxAmp;
                fCtx.LineTo(new Point(p * scaleX, midY + amp), false, true);
            }
        }
        fillGeo.Freeze();
        topGeo.Freeze();
        botGeo.Freeze();

        dc.DrawGeometry(_cachedFillBrush, null, fillGeo);
        dc.DrawGeometry(null, _cachedLinePen, topGeo);
        dc.DrawGeometry(null, _cachedLinePen, botGeo);
    }
}
