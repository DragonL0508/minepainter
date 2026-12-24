using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 一張疊在圖層上的影像（浮動內容、變形手勢、物件快照、落地殘影）這一刻要畫成什麼樣：
/// 影像（給了 <paramref name="Source"/> 就只取那一塊）填滿 <paramref name="Target"/>，
/// 套 <paramref name="Matrix"/> 到文件座標，有網格再彎一次。
/// 介面執行緒隨時在改這些東西的位置，所以每個值都只在建這份的時候讀一次。
/// </summary>
internal readonly record struct PlacedImage(SKImage Image, SKRect Target, SKMatrix Matrix, WarpMesh? Warp,
    SKFilterQuality Quality, bool Antialias, SKRect? Source = null)
{
    /// <summary>
    /// 浮動內容。沒縮放就照 <paramref name="quality"/>（不重取樣，才不會糊），縮放中的預覽用 Low —— 落地時才用高品質重取樣。
    /// </summary>
    public static PlacedImage Of(FloatingSelection floating, SKFilterQuality quality = SKFilterQuality.None)
    {
        var rect = floating.TargetRect;
        // 續接時像素是落地前的原始那份，所以比的是像素而不是 SourceBounds
        var scaled = rect.Width != floating.PixelSize.Width || rect.Height != floating.PixelSize.Height;
        return new PlacedImage(floating.Pixels, rect, SKMatrix.Identity, null, scaled ? SKFilterQuality.Low : quality, scaled);
    }

    /// <summary>變形手勢的一項。矩陣是逐項的：像素與物件快照的基準時間不同（見 TransformSession.GestureOverlay.Items）。</summary>
    public static PlacedImage Of(TransformSession.GestureItem item, WarpMesh? warp) => new(item.Image,
        SKRect.Create(item.SrcBounds.Left, item.SrcBounds.Top, item.Image.Width, item.Image.Height),
        item.Matrix, warp, SKFilterQuality.Low, true);

    /// <summary>手勢中的文字物件：一張快照跟著滑鼠走／轉／縮（原件已隱藏）。</summary>
    public static PlacedImage Of(EditorSession.ElementDragOverlay overlay, SKFilterQuality quality = SKFilterQuality.None)
    {
        var rect = overlay.CurrentRect;
        var rotation = overlay.Rotation;
        var image = overlay.Image!;
        var initial = overlay.InitialRect;
        var transformed = rotation != 0 || Math.Abs(image.Width - initial.Width) > .001f ||
                          Math.Abs(rect.Width - initial.Width) > .001f || Math.Abs(rect.Height - initial.Height) > .001f ||
                          rect.Left != MathF.Floor(rect.Left) || rect.Top != MathF.Floor(rect.Top);
        return new PlacedImage(image, rect, Around(overlay.Pivot, rotation), null,
            transformed ? SKFilterQuality.Low : quality, transformed);
    }

    /// <summary>落地／取消後的殘影。</summary>
    public static PlacedImage Of(EditorSession.OverlayGhost ghost, SKFilterQuality quality) => new(ghost.Image, ghost.Rect,
        Around(ghost.Pivot, ghost.Rotation), null, ghost.Rotation != 0 ? SKFilterQuality.Low : quality, ghost.Rotation != 0);

    private static SKMatrix Around(SKPoint pivot, float degrees) =>
        degrees == 0 ? SKMatrix.Identity : SKMatrix.CreateRotationDegrees(degrees, pivot.X, pivot.Y);

    /// <summary>畫到已經在文件座標的 canvas 上。</summary>
    public void Draw(SKCanvas canvas)
    {
        if (Warp != null)
        {
            Warp.Draw(canvas, Image, SKRectI.Round(Target), Matrix, Quality);
            return;
        }
        using var paint = new SKPaint { FilterQuality = Quality, IsAntialias = Antialias };
        var matrix = Matrix;
        canvas.Save();
        canvas.Concat(ref matrix);
        if (Source is { } source) canvas.DrawImage(Image, source, Target, paint);
        else canvas.DrawImage(Image, Target, paint);
        canvas.Restore();
    }
}
