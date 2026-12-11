using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace MinePainter.App.Controls;

/// <summary>
/// 彈出層（Flyout／MenuFlyout）的開啟動畫：Quick 淡入 + 從上方 4px 滑下，不縮放（同選單）。
///
/// ComboBox 下拉與選單走 Styles/Animations.axaml 的 keyframe（有 :dropdownopen／:open
/// 偽類可觸發）；Flyout 沒有偽類、presenter 又只建一次，所以用子類在 OnOpened 裡動
/// Popup.Child（＝整塊 presenter）。數字與 Animations.axaml 的選單同一組。
/// </summary>
public static class PopupAnimator
{
    /// <summary>對任一控制項播一次「滑入」（Motion.Quick）。</summary>
    public static void Play(Control target) => Motion.FadeSlideIn(target, "translateY(-4px)", Motion.Quick);
}

/// <summary>會播開啟動畫的 Flyout（用法同 Flyout）。</summary>
public sealed class AnimatedFlyout : Flyout
{
    protected override void OnOpened()
    {
        base.OnOpened();
        if (Popup.Child is Control presenter) PopupAnimator.Play(presenter);
    }
}

/// <summary>會播開啟動畫的 MenuFlyout（用法同 MenuFlyout）。</summary>
public sealed class AnimatedMenuFlyout : MenuFlyout
{
    protected override void OnOpened()
    {
        base.OnOpened();
        if (Popup.Child is Control presenter) PopupAnimator.Play(presenter);
    }
}
