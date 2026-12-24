using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 落地的計算：浮動內容疊上圖層現有的像素、選取框搬到新位置。輸入先拍下來，之後不碰圖層、不握鎖，哪條執行緒算都一樣。
///
/// 3600 萬像素光是照抄就要幾十毫秒，縮放過的重取樣要幾百。所以剛貼上、手勢一放開就先在背景算好
/// （<see cref="PrepareLanding"/>），按 Enter 時只剩換指標。提早算的那份要「什麼都沒變過」才用
/// （<see cref="TakeLanding"/> 逐項比對），之後又拖又縮、圖層被改過，都不必記得來通知這裡。
/// </summary>
internal sealed partial class FloatingEditor
{
    /// <summary>決定落地結果的每一件事：兩份相等，算出來就一樣。</summary>
    private sealed record LandingPlan(FloatingSelection Floating, SKRect Target, SKRect SelectionTarget, SKRectI Canvas,
        TileSurface Surface, int Revision, SKPointI Offset);

    /// <summary>落地之後的樣子，只等換進圖層。</summary>
    /// <param name="Restored">復原這一步之後的選取：提起時的那個，裁回畫布內。</param>
    /// <param name="Moved">跟著內容落在新位置的選取。</param>
    private sealed record Landing(TileStamp Stamp, SelectionMask Restored, SelectionMask Moved);

    private sealed record PreparedLanding(LandingPlan Plan, Task<Landing> Work, CancellationTokenSource Cancel);

    private PreparedLanding? _prepared;

    /// <summary>提起時的選取跟著內容搬、縮之後的範圍（doc 座標，可以超出畫布）。</summary>
    private static SKRect SelectionTarget(FloatingSelection floating) =>
        floating.TransformMatrix.MapRect(floating.SourceSelection.Bounds);

    private LandingPlan PlanLanding(RasterLayer layer, FloatingSelection floating) => new(
        floating, floating.TargetRect, SelectionTarget(floating), Document.Bounds,
        layer.Surface, layer.Surface.Revision, layer.Offset);

    /// <summary>落地會動到像素的話，趁使用者還在看，先在背景算好。</summary>
    private void PrepareLanding(FloatingSelection floating)
    {
        if (!DefersLanding || IsUntouched(floating) || Document.FindLayer(floating.LayerId) is not RasterLayer layer)
        {
            DropLanding();
            return;
        }
        var plan = PlanLanding(layer, floating);
        if (_prepared is { Cancel.IsCancellationRequested: false } prepared && prepared.Plan == plan) return; // 沒真的動過
        DropLanding();
        var cancel = new CancellationTokenSource();
        _prepared = new PreparedLanding(plan, Task.Run(StartLanding(plan, cancel)), cancel);
    }

    /// <summary>這一刻的落地結果：背景算好的還作數就用它（還差一點就等它），不然當場算。不可握著 Document.SyncRoot。</summary>
    private Landing TakeLanding(RasterLayer layer, FloatingSelection floating)
    {
        var plan = PlanLanding(layer, floating);
        if (_prepared is { } prepared && prepared.Plan == plan)
        {
            _prepared = null;
            try
            {
                return prepared.Work.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // 沒算成：途中被拖走又剛好搬回原地（那一份自己停了手），或那一刻記憶體不夠。
                // 提早算是多做的，它失敗不該變成使用者的錯誤：當場重算，真的算不了再由那次丟出去
            }
        }
        DropLanding();
        return StartLanding(plan, new CancellationTokenSource())();
    }

    /// <summary>提早算的那份不要了。不等它停手：它只用自己佔住的引用，做完自己會還。</summary>
    private void DropLanding()
    {
        if (_prepared is not { } prepared) return;
        _prepared = null;
        prepared.Cancel.Cancel();
        prepared.Work.ContinueWith(static work =>
        {
            if (work.Exception == null) work.Result.Stamp.Dispose(); // 算壞的讀過例外就好，反正不要了
        });
    }

    /// <summary>拍下全部輸入，回傳要做的計算；輸入由那份計算歸還，所以拿到就一定要執行。</summary>
    private Func<Landing> StartLanding(LandingPlan plan, CancellationTokenSource cancel)
    {
        var rect = FloatingSelection.BoundsAt(plan.Target, plan.Floating.PixelSize);
        rect.Offset(-plan.Offset.X, -plan.Offset.Y);
        var pixels = plan.Floating.SharePixels();
        TileSnapshot under;
        lock (Document.SyncRoot) under = plan.Surface.Snapshot(rect);
        return () =>
        {
            using (pixels)
            using (under)
            {
                return RenderLanding(plan, rect, pixels, under, cancel);
            }
        };
    }

    /// <param name="rect">會動到的範圍（圖層座標）。</param>
    private static Landing RenderLanding(LandingPlan plan, SKRectI rect, SKImage pixels, TileSnapshot under,
        CancellationTokenSource cancel)
    {
        var floating = plan.Floating;
        var (restored, moved) = (floating.SourceSelection, floating.SourceSelection);
        if (!floating.IsWholeContent) // 整層內容的縮放不是選取操作，用不到選取
        {
            // 選取框跟著落地：這時才柵格化一次（拖曳期間都只變換路徑）。
            // 浮動期間的選取允許超出畫布（貼上「維持畫布大小」）；落地是唯一的裁切點 ——
            // 進 session／history 的選取一律裁回畫布內，超出畫布的選取會讓填色等操作
            // 寫到永遠看不見的像素。
            restored = floating.SourceSelection.ClippedTo(plan.Canvas);
            moved = floating.SourceSelection.TransformedTo(plan.SelectionTarget, plan.Canvas) ?? restored;
        }

        // 蓋章放最後：前面算壞了才不會留下沒人歸還的格子
        if (FloatingSelection.IsPixelExact(plan.Target, floating.PixelSize))
        {
            using var source = pixels.PeekPixels();
            return new Landing(TileStamp.Copy(source, new SKPointI(rect.Left, rect.Top), under, Draw, cancel.Token),
                restored, moved);
        }
        return new Landing(TileStamp.Render(pixels, rect, Draw, under, AI.SystemMemory.SafeRequestBytes, cancel.Token),
            restored, moved);

        void Draw(SKCanvas canvas)
        {
            if (floating.TargetRect != plan.Target) cancel.Cancel(); // 又被拖走了：算完也用不上，別跟手勢搶核心
            canvas.Translate(-plan.Offset.X, -plan.Offset.Y);
            FloatingSelection.Draw(canvas, pixels, floating.PixelSize, plan.Target, preview: false);
        }
    }
}
