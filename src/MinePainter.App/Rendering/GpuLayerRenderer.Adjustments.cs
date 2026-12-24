using SkiaSharp;

namespace MinePainter.App.Rendering;

public sealed unsafe partial class GpuLayerRenderer
{
    /// <summary>
    /// 有調整圖層的群組。調整作用在「同群組內、它下方的合成結果」上，所以先畫進一張離屏，
    /// 每遇到一個調整就快照、套色彩濾鏡、與 CPU 合成器同樣以 Src／SrcOver 蓋回去；來源因此只畫一次
    /// （包 SaveLayer 遞迴的話，每個半透明調整都要畫下方兩次，n 層是 2^n 次）。
    /// </summary>
    private void DrawAdjustedGroup(SKCanvas canvas, SceneGroup group)
    {
        // 工作表面只分配可見裝置像素，放大 8K 文件也不建立整份文件尺寸的貼圖。
        var bounds = VisibleOn(canvas);
        if (bounds.IsEmpty) return;
        var info = new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        // 表面留著下一幀再用；巢狀的調整管線範圍只會更小，借用外層那個大小的就好
        if (_scratchInUse.Count == 0 && _scratchInfo != info) ResetScratchPool(info);
        var surface = AcquireScratch() ?? throw new InvalidOperationException("離屏配置失敗");
        try
        {
            var target = surface.Canvas;
            EnterVisible(target, canvas.TotalMatrix, bounds);
            foreach (var child in group.Children)
            {
                if (child is not SceneAdjustment adjustment)
                {
                    DrawNode(target, child);
                    continue;
                }
                using var source = surface.Snapshot();
                using var paint = AdjustmentPaint(adjustment);
                target.Save();
                target.ResetMatrix();
                target.DrawImage(source, 0, 0, paint);
                target.Restore();
            }
            using var result = surface.Snapshot();
            canvas.Save();
            canvas.ResetMatrix();
            canvas.DrawImage(result, bounds.Left, bounds.Top);
            canvas.Restore();
        }
        finally
        {
            ReleaseScratch(surface);
        }
    }

    /// <summary>把下方的合成結果套上調整再蓋回去用的 paint；不透明度＜1＝調整強度。</summary>
    private static SKPaint AdjustmentPaint(SceneAdjustment adjustment) => new()
    {
        ColorFilter = adjustment.Filter,
        Color = SKColors.White.WithAlpha((byte)(adjustment.Opacity * 255)),
        BlendMode = adjustment.Opacity >= 1f ? SKBlendMode.Src : SKBlendMode.SrcOver,
    };

    /// <summary>這一幀看得到的範圍落在 canvas 的哪些裝置像素上（離屏就開這麼大）。</summary>
    private SKRectI VisibleOn(SKCanvas canvas)
    {
        var mapped = canvas.TotalMatrix.MapRect(new SKRect(_visible.Left, _visible.Top, _visible.Right, _visible.Bottom));
        return SKRectI.Intersect(canvas.DeviceClipBounds, new SKRectI(
            (int)Math.Floor(mapped.Left), (int)Math.Floor(mapped.Top),
            (int)Math.Ceiling(mapped.Right), (int)Math.Ceiling(mapped.Bottom)));
    }

    /// <summary>左上角對齊 <paramref name="bounds"/> 的離屏：換到文件座標、夾在看得到的範圍內。</summary>
    private void EnterVisible(SKCanvas target, SKMatrix toDevice, SKRectI bounds)
    {
        target.Translate(-bounds.Left, -bounds.Top);
        target.Concat(ref toDevice);
        target.ClipRect(new SKRect(_visible.Left, _visible.Top, _visible.Right, _visible.Bottom));
    }
}
