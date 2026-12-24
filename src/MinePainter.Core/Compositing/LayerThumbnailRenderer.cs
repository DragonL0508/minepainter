using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Compositing;

/// <summary>
/// 圖層縮圖繪製（純 Skia，不依賴 UI 框架）。
/// 把單一節點的內容等比縮進固定大小的框、置中，底下鋪透明棋盤格。
/// 不套用該節點自身的 opacity/blend —— 縮圖顯示的是「這層上有什麼」，
/// 隱藏的圖層也照畫（可見與否由列上的勾選框表示）。
/// </summary>
public static class LayerThumbnailRenderer
{
    /// <summary>棋盤格方格邊長（縮圖尺寸小，用 4px）。</summary>
    private const int CheckerCell = 4;

    /// <summary>文件在縮圖框內的置中等比矩形。</summary>
    public static SKRect FitRect(Document doc, int boxWidth, int boxHeight) => FitRect(doc.Width, doc.Height, boxWidth, boxHeight);

    private static SKRect FitRect(int width, int height, int boxWidth, int boxHeight)
    {
        if (width <= 0 || height <= 0) return SKRect.Empty;
        var scale = Math.Min((float)boxWidth / width, (float)boxHeight / height);
        var w = width * scale;
        var h = height * scale;
        return SKRect.Create((boxWidth - w) / 2, (boxHeight - h) / 2, w, h);
    }

    /// <summary>畫進已備妥的 canvas（原點 = 縮圖框左上）。呼叫端負責清背景。</summary>
    public static void Draw(SKCanvas canvas, Document doc, LayerNode node, int boxWidth, int boxHeight)
    {
        using var scene = LayerThumbnailScene.Capture(doc, node)!; // 沒給比對對象就一定抄得到
        Draw(canvas, scene, boxWidth, boxHeight);
    }

    /// <summary>同上，內容已經抄好了：不取文件鎖，哪條執行緒都能畫。</summary>
    public static void Draw(SKCanvas canvas, LayerThumbnailScene scene, int boxWidth, int boxHeight)
    {
        var dest = FitRect(scene.Width, scene.Height, boxWidth, boxHeight);
        if (dest.IsEmpty) return;

        DrawChecker(canvas, dest);

        canvas.Save();
        canvas.ClipRect(dest);
        canvas.Translate(dest.Left, dest.Top);
        var scale = dest.Width / scene.Width;
        canvas.Scale(scale);
        scene.Draw(canvas, scale);
        canvas.Restore();

        using var border = new SKPaint
        {
            Color = new SKColor(0x55, 0x55, 0x5C),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1,
        };
        canvas.DrawRect(new SKRect(dest.Left + 0.5f, dest.Top + 0.5f, dest.Right - 0.5f, dest.Bottom - 0.5f), border);
    }

    private static void DrawChecker(SKCanvas canvas, SKRect rect)
    {
        using var white = new SKPaint { Color = SKColors.White };
        using var grey = new SKPaint { Color = new SKColor(0xCC, 0xCC, 0xCC) };
        canvas.DrawRect(rect, white);

        canvas.Save();
        canvas.ClipRect(rect);
        for (var y = 0; y * CheckerCell < rect.Height; y++)
        {
            for (var x = 0; x * CheckerCell < rect.Width; x++)
            {
                if (((x + y) & 1) == 0) continue;
                canvas.DrawRect(
                    SKRect.Create(rect.Left + x * CheckerCell, rect.Top + y * CheckerCell, CheckerCell, CheckerCell),
                    grey);
            }
        }
        canvas.Restore();
    }
}
