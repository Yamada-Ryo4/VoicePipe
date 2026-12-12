using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace VoicePipe.UI;

/// <summary>
/// 统一过阻尼吸附动效辅助（对齐 oil-motion-effect 规范）：
/// - 主吸附曲线：PowerEase(Power=3.5, EaseOut)，240ms 时 16ms 走 21.5%、50ms 走 55.8%、100ms 走 84.9%，首帧干脆且零过冲平稳落定；
/// - 离场曲线：QuadraticEase(EaseIn)，时长比进场短 ~37%；
/// - 折叠面板用每元素单调 Epoch 令牌管理完成回调，支持任意频率快速连点打断且零状态竞态；
/// - 自动尊重 Windows 系统动画开关（SystemParameters.ClientAreaAnimation）。
/// </summary>
public static class MotionHelper
{
    private static readonly DependencyProperty CollapseEpochProperty =
        DependencyProperty.RegisterAttached("CollapseEpoch", typeof(int), typeof(MotionHelper), new PropertyMetadata(0));

    internal static bool? ForceAnimationsForTest { get; set; }

    public static bool AnimationsEnabled => ForceAnimationsForTest ?? SystemParameters.ClientAreaAnimation;

    public static IEasingFunction CreateSnapEase() =>
        new PowerEase { EasingMode = EasingMode.EaseOut, Power = 3.5 };

    public static IEasingFunction CreateExitEase() =>
        new QuadraticEase { EasingMode = EasingMode.EaseIn };

    private static int NextEpoch(DependencyObject d)
    {
        int next = (int)d.GetValue(CollapseEpochProperty) + 1;
        d.SetValue(CollapseEpochProperty, next);
        return next;
    }

    private static int GetEpoch(DependencyObject d) => (int)d.GetValue(CollapseEpochProperty);

    /// <summary>
    /// 过阻尼吸附滑动分段指示块：首次布局直接到位（不从 0 长出来），交互切换时平滑吸附到目标按钮。
    /// </summary>
    public static void MoveSegmentIndicator(FrameworkElement indicator, FrameworkElement target, FrameworkElement container, bool animate)
    {
        if (target.ActualWidth <= 0 || container.ActualWidth <= 0)
            return;

        Point offset = target.TranslatePoint(new Point(0, 0), container);
        double targetX = offset.X;
        double targetW = target.ActualWidth;

        if (indicator.RenderTransform is not TranslateTransform tr)
        {
            tr = new TranslateTransform();
            indicator.RenderTransform = tr;
        }

        bool shouldAnimate = animate && AnimationsEnabled && (indicator.ActualWidth > 0 || indicator.Width > 0);
        if (!shouldAnimate)
        {
            tr.BeginAnimation(TranslateTransform.XProperty, null);
            indicator.BeginAnimation(FrameworkElement.WidthProperty, null);
            tr.X = targetX;
            indicator.Width = targetW;
            return;
        }

        var dur = new Duration(TimeSpan.FromMilliseconds(240));
        var ease = CreateSnapEase();
        tr.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(targetX, dur) { EasingFunction = ease });
        indicator.BeginAnimation(FrameworkElement.WidthProperty,
            new DoubleAnimation(targetW, dur) { EasingFunction = ease });
    }

    /// <summary>
    /// 可随时打断的折叠面板展开/收起过渡（高度 + 透明度 + 箭头旋转），收起比展开快 ~37%。
    /// </summary>
    public static void AnimateCollapsible(FrameworkElement panel, FrameworkElement? chevron, bool expand, bool animate)
    {
        if (chevron != null)
        {
            if (chevron.RenderTransform is not RotateTransform rot)
            {
                rot = new RotateTransform();
                chevron.RenderTransform = rot;
            }
            double angle = expand ? 90.0 : 0.0;
            if (animate && AnimationsEnabled)
            {
                rot.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(angle, new Duration(TimeSpan.FromMilliseconds(expand ? 220 : 150)))
                    {
                        EasingFunction = expand ? CreateSnapEase() : CreateExitEase()
                    });
            }
            else
            {
                rot.BeginAnimation(RotateTransform.AngleProperty, null);
                rot.Angle = angle;
            }
        }

        if (!animate || !AnimationsEnabled)
        {
            NextEpoch(panel);
            panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.MaxHeight = expand ? double.PositiveInfinity : 0;
            panel.Opacity = expand ? 1.0 : 0.0;
            panel.IsHitTestVisible = expand;
            panel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (expand)
        {
            // 已完全展开且无进行中动画时直接跳过，避免同态切换引起闪烁
            if (panel.Visibility == Visibility.Visible && double.IsPositiveInfinity(panel.MaxHeight) && panel.Opacity >= 0.99)
                return;

            int epoch = NextEpoch(panel);
            panel.IsHitTestVisible = true;
            panel.Visibility = Visibility.Visible;
            double currentH = double.IsNaN(panel.ActualHeight) ? 0 : panel.ActualHeight;
            // 必须在 Measure 前临时解除 MaxHeight=0 限制，才能测出真实内容高度（否则 DesiredSize=0 导致 240ms 空等后硬跳）
            panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
            panel.MaxHeight = double.PositiveInfinity;
            panel.Measure(new Size(panel.ActualWidth > 0 ? panel.ActualWidth : 600, double.PositiveInfinity));
            double desiredH = Math.Max(panel.DesiredSize.Height, 1);

            var dur = new Duration(TimeSpan.FromMilliseconds(240));
            var ease = CreateSnapEase();
            var hAnim = new DoubleAnimation(currentH, desiredH, dur) { EasingFunction = ease };
            hAnim.Completed += (_, _) =>
            {
                if (GetEpoch(panel) == epoch)
                {
                    panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                    panel.MaxHeight = double.PositiveInfinity;
                }
            };
            panel.BeginAnimation(FrameworkElement.MaxHeightProperty, hAnim);
            panel.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(1.0, new Duration(TimeSpan.FromMilliseconds(200))) { EasingFunction = ease });
        }
        else
        {
            if (panel.Visibility != Visibility.Visible)
                return;

            int epoch = NextEpoch(panel);
            panel.IsHitTestVisible = false;
            double currentH = panel.ActualHeight;
            if (currentH <= 0.5)
            {
                panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                panel.BeginAnimation(UIElement.OpacityProperty, null);
                panel.MaxHeight = 0;
                panel.Opacity = 0;
                panel.Visibility = Visibility.Collapsed;
                return;
            }

            var dur = new Duration(TimeSpan.FromMilliseconds(150));
            var ease = CreateExitEase();
            var hAnim = new DoubleAnimation(currentH, 0, dur) { EasingFunction = ease };
            hAnim.Completed += (_, _) =>
            {
                if (GetEpoch(panel) == epoch)
                {
                    panel.Visibility = Visibility.Collapsed;
                    panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                    panel.MaxHeight = 0;
                }
            };
            panel.BeginAnimation(FrameworkElement.MaxHeightProperty, hAnim);
            panel.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0.0, new Duration(TimeSpan.FromMilliseconds(120))) { EasingFunction = ease });
        }
    }

    /// <summary>
    /// 过阻尼平滑展开面板进场（用于受单测约束需即时切换 Visibility 的面板，如 AEC 详情）。
    /// </summary>
    public static void AnimatePanelEntrance(FrameworkElement panel)
    {
        if (!AnimationsEnabled) return;
        if (panel.RenderTransform is not TranslateTransform tr)
        {
            tr = new TranslateTransform();
            panel.RenderTransform = tr;
        }
        var dur = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = CreateSnapEase();
        tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, dur) { EasingFunction = ease });
        panel.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
    }
}
