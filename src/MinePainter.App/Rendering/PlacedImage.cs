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
    /// <summary>浮動內容。</summary>
    public static PlacedImage Of(FloatingSelection floating, SKFilterQuality quality = SKFilterQuality.None) =>
        Of(floating.Pixels, floating.TargetRect, default, 0, quality);

    /// <summary>變形手勢的一項。矩陣是逐項的：像素與物件快照的基準時間不同（見 TransformSession.GestureOverlay.Items）。</summary>
    public static PlacedImage Of(TransformSession.GestureItem item, WarpMesh? warp) => new(item.Image!,
        SKRect.Create(item.SrcBounds.Left, item.SrcBounds.Top, item.Image!.Width, item.Image.Height),
        item.Matrix, warp, SKFilterQuality.Low, true);

    /// <summary>手勢中的文字物件：一張快照跟著滑鼠走／轉／縮（原件已隱藏）。</summary>
    public static PlacedImage Of(EditorSession.ElementDragOverlay overlay, SKFilterQuality quality = SKFilterQuality.None) =>
        Of(overlay.Image!, overlay.CurrentRect, overlay.Pivot, overlay.Rotation, quality);

    /// <summary>落地／取消後的殘影：畫法跟它接手的那張一樣，放開的那一刻才看不出來換了。</summary>
    public static PlacedImage Of(EditorSession.OverlayGhost ghost, SKFilterQuality quality = SKFilterQuality.None) =>
        Of(ghost.Image, ghost.Rect, ghost.Pivot, ghost.Rotation, quality);

    /// <summary>
    /// 原尺寸、對齊整數像素就照 <paramref name="quality"/>（不重取樣，才不會糊），其他的預覽都用 Low —— 落地時才用高品質重取樣。
    /// 比的是影像本身的大小：續接的浮動內容、縮小過的物件快照，都不是當初那個框的大小。
    /// </summary>
    private static PlacedImage Of(SKImage image, SKRect rect, SKPoint pivot, float rotation, SKFilterQuality quality)
    {
        var resampled = rotation != 0 || Math.Abs(rect.Width - image.Width) > .001f || Math.Abs(rect.Height - image.Height) > .001f ||
                        rect.Left != MathF.Floor(rect.Left) || rect.Top != MathF.Floor(rect.Top);
        var matrix = rotation == 0 ? SKMatrix.Identity : SKMatrix.CreateRotationDegrees(rotation, pivot.X, pivot.Y);
        return new PlacedImage(image, rect, matrix, null, resampled ? SKFilterQuality.Low : quality, resampled);
    }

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
