using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 统一过渡动画（规范 7.1：150–250ms，并尊重 Windows“显示动画”设置）。
/// 所有动画只改 Opacity / TranslateTransform，不触发布局，避免页面切换卡顿。
/// </summary>
public static class Motion
{
    public const int FastMs = 150;
    public const int StandardMs = 180;
    public const int PageMs = 180;

    /// <summary>Windows 设置中关闭动画（或远程会话）时返回 true，调用方应直接落到终态。</summary>
    public static bool ReducedMotion
    {
        get
        {
            try
            {
                return !SystemParameters.ClientAreaAnimation;
            }
            catch (Exception)
            {
                // 读取系统参数失败时按正常动画处理，不影响功能
                return false;
            }
        }
    }

    /// <summary>
    /// 内容进入：淡入 + 8 DIP 上移（规范 2.5 标签切换动效）。
    /// 只作用于传入元素本身，不移动壳层。
    /// </summary>
    public static void FadeInSlideUp(FrameworkElement element, double fromOffset = 8, int durationMs = PageMs)
    {
        if (element is null)
        {
            return;
        }

        element.BeginAnimation(UIElement.OpacityProperty, null);

        if (ReducedMotion)
        {
            element.Opacity = 1;
            if (element.RenderTransform is TranslateTransform existing)
            {
                existing.Y = 0;
            }

            return;
        }

        var translate = element.RenderTransform as TranslateTransform;
        if (translate is null)
        {
            translate = new TranslateTransform();
            element.RenderTransform = translate;
        }

        translate.BeginAnimation(TranslateTransform.YProperty, null);
        translate.Y = fromOffset;
        element.Opacity = 0;

        var duration = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, FastMs, 250));
        var easing = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = easing };
        var slide = new DoubleAnimation(fromOffset, 0, duration) { EasingFunction = easing };
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>淡入（用于日志抽屉等显隐），reduced motion 时立即显示。</summary>
    public static void FadeIn(UIElement element, int durationMs = StandardMs)
    {
        if (element is null)
        {
            return;
        }

        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (ReducedMotion)
        {
            element.Opacity = 1;
            return;
        }

        element.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(Math.Clamp(durationMs, FastMs, 250)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}
