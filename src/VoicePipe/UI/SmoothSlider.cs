using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace VoicePipe.UI;

/// <summary>
/// 自定义滑块（方案 2-A 无外凸圆角槽 + 过阻尼吸附手感）：
/// - 点击轨道任意位置：120ms 过阻尼平滑滑至目标值，按下移动即刻无缝接管拖拽；
/// - 拖动经过 100%（1.0，当范围跨越 1.0 时）提供轻微磁吸停靠（±2.5%），方便精准回到原声基准；
/// - 完整支持触屏 Stylus 拖拽。
/// </summary>
public class SmoothSlider : Slider
{
    private const double DetentTarget = 1.0;
    private const double DetentHalfWindow = 0.025;
    private const double ThumbVisualWidth = 16.0;

    private bool _isDragging;
    private bool _isStylusDragging;
    private Point _mouseDownPos;
    private bool _movedSinceDown;

    static SmoothSlider()
    {
        DefaultStyleKeyProperty.OverrideMetadata(
            typeof(SmoothSlider),
            new FrameworkPropertyMetadata(typeof(Slider)));
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        CancelValueAnimation();

        if (e.OriginalSource is FrameworkElement fe && IsPartOfThumb(fe))
        {
            base.OnPreviewMouseLeftButtonDown(e);
            return;
        }

        _mouseDownPos = e.GetPosition(this);
        _movedSinceDown = false;
        double target = ComputeTargetValue(_mouseDownPos.X, applyDetent: true);
        AnimateOrSetValue(target);

        CaptureMouse();
        _isDragging = true;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_isDragging && e.LeftButton == MouseButtonState.Pressed)
        {
            Point pos = e.GetPosition(this);
            if (!_movedSinceDown && Math.Abs(pos.X - _mouseDownPos.X) >= 3.0)
            {
                _movedSinceDown = true;
                CancelValueAnimation();
            }
            if (_movedSinceDown)
            {
                Value = ComputeTargetValue(pos.X, applyDetent: true);
            }
            e.Handled = true;
        }
        else
        {
            base.OnMouseMove(e);
        }
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
        else
        {
            base.OnPreviewMouseLeftButtonUp(e);
        }
    }

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        // Thumb 原生拖拽经过 100% 基准时同样应用轻微磁吸
        if (IsMouseCaptureWithin && !_isDragging && !_isStylusDragging && HasCenterDetent())
        {
            if (Math.Abs(newValue - DetentTarget) <= DetentHalfWindow && Math.Abs(newValue - DetentTarget) > 1e-6)
            {
                Value = DetentTarget;
                return;
            }
        }
        base.OnValueChanged(oldValue, newValue);
    }

    // ── 触摸支持：Stylus 事件 ──

    protected override void OnPreviewStylusDown(StylusDownEventArgs e)
    {
        CancelValueAnimation();
        var pos = e.GetPosition(this);
        Value = ComputeTargetValue(pos.X, applyDetent: true);

        CaptureStylus();
        _isStylusDragging = true;
        e.Handled = true;
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        if (_isStylusDragging)
        {
            var pos = e.GetPosition(this);
            Value = ComputeTargetValue(pos.X, applyDetent: true);
            e.Handled = true;
        }
        else
        {
            base.OnStylusMove(e);
        }
    }

    protected override void OnPreviewStylusUp(StylusEventArgs e)
    {
        if (_isStylusDragging)
        {
            _isStylusDragging = false;
            ReleaseStylusCapture();
            e.Handled = true;
        }
        else
        {
            base.OnPreviewStylusUp(e);
        }
    }

    private bool HasCenterDetent() => Minimum < DetentTarget && Maximum > DetentTarget;

    private double ComputeTargetValue(double pointerX, bool applyDetent)
    {
        double usableWidth = Math.Max(1.0, ActualWidth - ThumbVisualWidth);
        double ratio = (pointerX - ThumbVisualWidth * 0.5) / usableWidth;
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        double val = Minimum + (Maximum - Minimum) * ratio;

        if (applyDetent && HasCenterDetent() && Math.Abs(val - DetentTarget) <= DetentHalfWindow)
            val = DetentTarget;

        return val;
    }

    private void AnimateOrSetValue(double target)
    {
        double from = Value;
        // 业务状态立即落定目标值（不等待动画播完），同时以过阻尼动画做视觉丝滑插值
        Value = target;
        if (!MotionHelper.AnimationsEnabled || Math.Abs(from - target) < 0.005)
            return;

        var anim = new DoubleAnimation(from, target, new Duration(TimeSpan.FromMilliseconds(160)))
        {
            EasingFunction = MotionHelper.CreateSnapEase(),
            FillBehavior = FillBehavior.Stop
        };
        BeginAnimation(ValueProperty, anim);
    }

    private void CancelValueAnimation()
    {
        double current = Value;
        BeginAnimation(ValueProperty, null);
        Value = current;
    }

    private static bool IsPartOfThumb(DependencyObject obj)
    {
        while (obj != null)
        {
            if (obj is System.Windows.Controls.Primitives.Thumb)
                return true;
            obj = System.Windows.Media.VisualTreeHelper.GetParent(obj);
        }
        return false;
    }
}
