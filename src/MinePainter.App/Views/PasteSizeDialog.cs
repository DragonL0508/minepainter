using Avalonia.Controls;
using Avalonia.Media;
using SkiaSharp;

namespace MinePainter.App.Views;

/// <summary>
/// 貼上的影像大於畫布時的三選一（paint.net 的同名對話框）：
/// 延展畫布（預設、Enter）／維持畫布大小（超出部分先看不到，可再移動）／取消。
/// </summary>
public sealed class PasteSizeDialog : ModalDialog
{
    public enum Choice
    {
        Cancel,
        KeepCanvas,
        ExpandCanvas,
    }

    public Choice Result { get; private set; } = Choice.Cancel;

    public PasteSizeDialog(SKSizeI image, SKSizeI canvas) : base("貼上的影像大於畫布", 420)
    {
        var body = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock
                {
                    Text = $"貼上的影像（{image.Width} × {image.Height}）超出目前的畫布（{canvas.Width} × {canvas.Height}）。",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };

        SetBody(body, ButtonRow(
            MakeButton("延展畫布大小", () => Result = Choice.ExpandCanvas, primary: true),
            MakeButton("維持畫布大小", () => Result = Choice.KeepCanvas),
            MakeButton("取消", () => Result = Choice.Cancel)));
    }

    /// <summary>Enter = 預設鍵（延展畫布），與 paint.net 一致。</summary>
    protected override void OnConfirmKey()
    {
        Result = Choice.ExpandCanvas;
        Close();
    }
}
