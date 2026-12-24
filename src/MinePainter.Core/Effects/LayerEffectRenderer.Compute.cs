using System.Diagnostics;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

// 計算與寫回：領到工作之後的事。只有讀群組來源與過戶那兩小段握著 Document.SyncRoot。
public static partial class LayerEffectRenderer
{
    /// <summary>算壞了（例如記憶體不足）的工作隔多久再試。</summary>
    private const int RetryMs = 1000;

    /// <summary>群組來源一次握鎖合成幾格：剛好夠 <see cref="CompositeWorkers"/> 分給多條執行緒。</summary>
    private const int StripCells = 8;

    /// <summary>
    /// 群組效果的來源像素：把這一組合成起來的樣子（doc 座標）寫進一塊緩衝，每個像素都要寫到。
    /// 由合成器提供（它才有筆劃緩衝／浮動內容那些進行中的預覽）；在 Document.SyncRoot 內呼叫。
    /// </summary>
    public delegate void GroupPixelReader(GroupLayer group, SKRectI docRect, IntPtr destination, int rowBytes);

    /// <summary>
    /// 算完一份工作並寫回。算到一半來源又變了就丟 OperationCanceledException；
    /// 不管怎麼離開，領走的髒區都會還回去或寫回，不會弄丟。
    /// </summary>
    private static void Execute(Document doc, EffectJob job, GroupPixelReader? groupReader)
    {
        var cache = job.Layer.FxCache;
        var cells = new List<TileIndex>();
        Tile?[] built = [];
        bool published;
        try
        {
            uint[] result = [];
            if (job.Compute.Width > 0)
            {
                var started = Stopwatch.GetTimestamp();
                var source = job.RasterSource?.Read(job.Token)
                             ?? ReadGroupSource(doc, (GroupLayer)job.Layer, job.Compute, groupReader, job.Token);
                result = ApplyStack(job.Layer, job.Effects, source, job.Compute, job.Offset, job.Canvas,
                    job.ContentRotation, job.PatternOrigin, job.Token);
                cache.Measured(job.Compute, 0, Stopwatch.GetElapsedTime(started));
            }

            cells.AddRange(TileIndex.CoveringRect(job.Write));
            if (job.Full) cells = cells.Union(job.Previous!.Tiles.Keys).ToList(); // 範圍外的舊格也要收掉
            built = new Tile?[cells.Count];
            BuildTiles(job, result, cells, built);
            ScratchArrays.Return(result);

            lock (doc.SyncRoot)
            {
                published = PublishLocked(doc, job, cells, built);
                Monitor.PulseAll(doc.SyncRoot); // RenderLayerNow 可能在等這一份
            }
        }
        catch (Exception ex)
        {
            var cancelled = job.Cancelled;
            cache.GiveBack(job, cancelled ? 0 : RetryMs);
            lock (doc.SyncRoot) Monitor.PulseAll(doc.SyncRoot);
            if (cancelled && ex is not OperationCanceledException) throw new OperationCanceledException(ex.Message, ex);
            throw;
        }
        finally
        {
            foreach (var tile in built) tile?.Release();
            job.Dispose();
        }
        if (published) LayerRendered?.Invoke(job.Layer);
    }

    /// <summary>
    /// 群組的來源＝整組合成起來的樣子。整張大圖要合成上百毫秒，所以一次握鎖只做一小條，中間放手讓別人插隊。
    /// 途中內容變了也沒關係：變的那一塊會被標髒，過戶前對帳時作廢（見 <see cref="LayerEffectCache.Reconcile"/>）。
    /// </summary>
    internal static unsafe uint[] ReadGroupSource(Document doc, GroupLayer group, SKRectI rect,
        GroupPixelReader? reader, CancellationToken ct)
    {
        reader ??= Compositor.StaticGroupSourceLocked; // 烙印、預覽、測試直接呼叫：不含進行中的筆劃／浮動內容
        var pixels = ScratchArrays.Rent<uint>(rect.Width * rect.Height);
        var cells = SnapOutToTiles(rect);
        fixed (uint* origin = pixels)
        {
            for (var top = cells.Top; top < cells.Bottom; top += Tile.Size)
            for (var left = cells.Left; left < cells.Right; left += StripCells * Tile.Size)
            {
                var strip = SKRectI.Intersect(rect, SKRectI.Create(left, top, StripCells * Tile.Size, Tile.Size));
                var destination = origin + (long)(strip.Top - rect.Top) * rect.Width + (strip.Left - rect.Left);
                lock (doc.SyncRoot)
                {
                    ct.ThrowIfCancellationRequested(); // 等鎖的期間可能已經作廢
                    reader(group, strip, (IntPtr)destination, rect.Width * sizeof(uint));
                }
                Thread.SpinWait(Compositor.LockGapSpins);
            }
        }
        return pixels;
    }

    /// <summary>
    /// 依序套上每一條效果。<paramref name="maskOffset"/>＝圖層座標到遮罩座標的位移
    /// （那條效果沒記 <see cref="LayerEffect.MaskAnchor"/> 時用）；null＝不看遮罩。
    /// <paramref name="level"/>：來源、<paramref name="rect"/> 與 <paramref name="canvas"/> 都縮小了 2^level 倍（預覽用），
    /// 長度參數由呼叫端縮好。
    /// </summary>
    private static uint[] ApplyStack(LayerNode layer, IReadOnlyList<LayerEffect> effects, uint[] current, SKRectI rect,
        SKPointI? maskOffset, SKRectI canvas, float contentRotation, SKPointI patternOrigin, CancellationToken ct, int level = 0)
    {
        var scale = 1f / (1 << level);
        foreach (var entry in effects)
        {
            ct.ThrowIfCancellationRequested();
            var mask = maskOffset == null ? null : entry.Mask;
            var anchor = entry.MaskAnchor ?? maskOffset ?? default;
            var area = mask == null ? rect : SKRectI.Intersect(rect, TileMip.Shrink(MaskExtent(mask, anchor), level));
            if (area.Width <= 0 || area.Height <= 0) continue;

            // 遮罩外的結果反正不要：只看鄰域的效果就只算遮罩那一塊，選一小角不必付整層的錢
            var around = area == rect || !CanRenderPart(entry.Effect)
                ? rect
                : SKRectI.Intersect(rect, LayerEffectCache.Inflated(area, entry.Effect.SourceMargin));
            var source = Crop(current, rect, around);
            var ctx = new EffectContext(around, around, source, canvas.Size)
            {
                Canvas = canvas,
                PrimaryColor = entry.Color,
                Cancellation = ct,
                ContentRotation = contentRotation,
                PatternOrigin = new SKPoint(patternOrigin.X * scale, patternOrigin.Y * scale),
                Scale = scale,
            };
            try
            {
                ScratchArrays.Reclaim(() => entry.Effect.Render(ctx));
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct); // 平行迴圈會把取消包成別的例外：那不是效果壞了
            }
            catch (Exception ex)
            {
                // 單一效果壞掉不該拖垮整層：跳過它，但一定要講 —— 悄悄略過會讓畫面跟文件對不上
                ReportFailure(layer, entry, ex);
                continue;
            }
            ct.ThrowIfCancellationRequested(); // 有的效果被叫停就提早返回，結果只有半張
            ClearFailure(entry);

            if (mask == null)
            {
                ScratchArrays.Return(current);
                current = ctx.Dst;
                continue;
            }
            var coverage = ReadMask(mask, area, anchor, level);
            BlendMasked(current, rect, ctx, area, coverage);
            ScratchArrays.Return(coverage);
            ScratchArrays.Return(ctx.Dst);
            if (source != current) ScratchArrays.Return(source);
        }
        return current;
    }

    /// <summary>
    /// 只算一塊，跟整層算完再裁下那一塊一樣：不看整層、不看位置。
    /// 列出來的兩個，亂數是從「算的那一塊」的左上角數起的，換一塊算就換一批。
    /// </summary>
    private static bool CanRenderPart(IEffect effect) =>
        effect.SourceMargin != EffectContext.WholeLayer && effect.IsPositionIndependent &&
        effect is not (AddNoiseEffect or FrostedGlassEffect);

    /// <summary>遮罩碰得到的範圍（圖層座標）。</summary>
    private static SKRectI MaskExtent(MaskSurface mask, SKPointI anchor)
    {
        var extent = mask.TileExtent;
        extent.Offset(-anchor.X, -anchor.Y);
        return extent;
    }

    /// <summary>從一塊（<paramref name="rect"/>）裡裁出一部分；整塊都要就直接給原來那份。</summary>
    private static uint[] Crop(uint[] pixels, SKRectI rect, SKRectI part)
    {
        if (part == rect) return pixels;
        var cropped = ScratchArrays.Rent<uint>(part.Width * part.Height);
        Parallel.For(0, part.Height, BackgroundCores.Options(), y => pixels
            .AsSpan((part.Top + y - rect.Top) * rect.Width + part.Left - rect.Left, part.Width)
            .CopyTo(cropped.AsSpan(y * part.Width)));
        return cropped;
    }

    /// <summary>把算好的結果依遮罩混回去；<paramref name="area"/> 以外一格都不動。</summary>
    private static void BlendMasked(uint[] current, SKRectI rect, EffectContext ctx, SKRectI area, byte[] mask) =>
        Parallel.For(0, area.Height, BackgroundCores.Options(), y =>
        {
            var to = current.AsSpan((area.Top + y - rect.Top) * rect.Width + area.Left - rect.Left, area.Width);
            var from = ctx.Dst.AsSpan((area.Top + y - ctx.Region.Top) * ctx.Width + area.Left - ctx.Region.Left, area.Width);
            var coverage = mask.AsSpan(y * area.Width, area.Width);
            for (var x = 0; x < to.Length; x++)
            {
                var m = coverage[x];
                if (m == 255) to[x] = from[x];
                else if (m > 0) to[x] = EffectMath.Lerp256(to[x], from[x], m + (m >> 7));
            }
        });

    private static void BuildTiles(EffectJob job, uint[] result, List<TileIndex> cells, Tile?[] built) =>
        Parallel.For(0, built.Length, BackgroundCores.Options(job.Token),
            i => built[i] = BuildTile(job, result, cells[i]));

    /// <summary>
    /// 把結果裝成一格：寫回範圍以外接舊的內容，算不到的部分是透明。null＝全透明。
    /// 內容跟快取裡那格一樣就沿用那格、跟底圖一樣就跟底圖共用：版本號不變，畫面不必重傳貼圖，也不多佔記憶體。
    /// </summary>
    private static unsafe Tile? BuildTile(EffectJob job, uint[] result, TileIndex idx)
    {
        var tileRect = idx.ToPixelRect();
        var write = SKRectI.Intersect(tileRect, job.Write);
        if (job.Touched is { } touched && !touched.IntersectsWith(tileRect))
        {
            var untouched = write.Width > 0 && write.Height > 0 ? job.RasterSource!.GetTile(idx) : null;
            untouched?.AddRef();
            return untouched;
        }

        var inside = SKRectI.Intersect(write, job.Compute);
        var hasInside = inside.Width > 0 && inside.Height > 0;
        var previous = job.Previous!.GetTile(idx);
        var kept = job.Full || write == tileRect ? null : previous;
        if (!hasInside && kept == null) return null;

        var tile = Tile.Rent(TilePool.Shared, zeroed: false);
        if (kept != null) kept.PixelSpan.CopyTo(tile.PixelSpan);
        else if (inside != tileRect) tile.PixelSpan.Clear();

        var pixels = (uint*)tile.Pixels;
        for (var y = write.Top; y < write.Bottom; y++)
        {
            var row = new Span<uint>(pixels + (y - tileRect.Top) * Tile.Size + (write.Left - tileRect.Left), write.Width);
            if (kept != null) row.Clear();
            if (!hasInside || y < inside.Top || y >= inside.Bottom) continue;
            result.AsSpan((y - job.Compute.Top) * job.Compute.Width + (inside.Left - job.Compute.Left), inside.Width)
                .CopyTo(row[(inside.Left - write.Left)..]);
        }

        if (tile.IsBlank())
        {
            tile.Release();
            return null;
        }
        return ReuseIfSame(tile, previous) ?? ReuseIfSame(tile, job.RasterSource?.GetTile(idx)) ?? tile;
    }

    /// <summary>內容一樣就改用既有的那一格（多佔一份引用），剛裝好的還回去；不一樣回 null。</summary>
    private static Tile? ReuseIfSame(Tile tile, Tile? existing)
    {
        if (existing == null || !existing.PixelSpan.SequenceEqual(tile.PixelSpan)) return null;
        existing.AddRef();
        tile.Release();
        return existing;
    }

    /// <summary>
    /// 過戶：鎖內只換格子的主人，一個像素都不搬，換下來的舊格由 <see cref="EffectJob.Previous"/> 抓著、出鎖後才釋放。
    /// 計算期間來源又變了的部分不寫（快速藏起／移動／放開：舊工作不能把已清除的文字寫回畫面），
    /// 其餘照樣生效。回傳 false＝整份作廢，髒區已經還回去。在 Document.SyncRoot 內呼叫。
    /// </summary>
    private static bool PublishLocked(Document doc, EffectJob job, List<TileIndex> cells, Tile?[] built)
    {
        var layer = job.Layer;
        var cache = layer.FxCache;
        if (layer.Document != doc || !cache.Reconcile(job, out var stale))
        {
            cache.GiveBack(job);
            return false;
        }

        var complete = stale.Width <= 0;
        for (var i = 0; i < cells.Count; i++)
        {
            if (!complete && cells[i].ToPixelRect().IntersectsWith(stale)) continue;
            if (ReferenceEquals(cache.Surface.GetTileForRead(cells[i]), built[i])) continue;
            cache.Surface.RestoreTile(cells[i], built[i]);
        }

        var covered = LayerEffectCache.Union(cache.LastRegion, job.Region);
        cache.LastRegion = complete ? job.Region : covered;
        var firstTime = complete && !cache.Rendered; // 從這一刻起畫面改看快取，整層都換了樣子
        cache.End(job, complete);

        var write = job.Full || firstTime ? LayerEffectCache.Union(covered, job.Write) : job.Write;
        var off = layer.EffectOffset;
        layer.InvalidateComposite(new SKRectI(
            write.Left + off.X, write.Top + off.Y,
            write.Right + off.X, write.Bottom + off.Y));
        return true;
    }

    /// <summary>
    /// 單一物件套上這層效果堆疊的預覽（拖曳覆疊用）：只渲染這個物件、跑一遍堆疊，
    /// 回傳的範圍 = 物件外框外擴總 margin（doc 座標）。遮罩不看（拖曳中的近似）。
    /// 整層來源的效果（例如物件漸層）只看得到這個物件，對單一物件而言結果相同。
    /// </summary>
    public static unsafe uint[] RenderElementPreview(RasterLayer layer, Vectors.VectorElement element, out SKRectI bounds)
    {
        bounds = element.Bounds;
        var margin = TotalMargin(layer);
        bounds.Inflate(margin + 1, margin + 1);
        var pixels = new uint[Math.Max(0, bounds.Width * bounds.Height)];
        if (bounds.Width <= 0 || bounds.Height <= 0) return pixels;

        fixed (uint* ptr = pixels)
        {
            var info = new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, (IntPtr)ptr, bounds.Width * 4);
            if (surface == null) return pixels;
            var canvas = surface.Canvas;
            canvas.Translate(-bounds.Left, -bounds.Top);
            element.Render(canvas);
            canvas.Flush();
        }

        var onLayer = bounds;
        onLayer.Offset(-layer.Offset.X, -layer.Offset.Y); // 雲朵、凹痕的圖樣是照圖層座標排的：換成文件座標算，一拖就變了樣
        return ApplyStack(layer, layer.FxCache.Stack, pixels, onLayer, maskOffset: null,
            layer.Document is { } doc ? CanvasInLayer(doc, layer) : onLayer,
            element is Vectors.TextElement rotated ? rotated.Rotation : 0f, PatternOriginOf(layer), CancellationToken.None);
    }

    /// <summary>
    /// 效果堆疊的輸入 = 基底像素 + 這層的物件（文字）畫上去 —— 文字圖層的外框／陰影／光暈
    /// 全靠堆疊做，所以物件必須在效果之前併進來。畫布內編輯中被藏起來的物件不畫。
    /// </summary>
    public static unsafe uint[] ReadPixelsWithElements(RasterLayer layer, SKRectI rect)
    {
        var pixels = ReadPixels(layer.Surface, rect);
        if (!layer.HasElements || rect.Width <= 0 || rect.Height <= 0) return pixels;

        fixed (uint* ptr = pixels)
        {
            var info = new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, (IntPtr)ptr, rect.Width * 4);
            if (surface == null) return pixels;
            var canvas = surface.Canvas;
            // 物件是 doc 座標；rect 是圖層座標
            canvas.Translate(-rect.Left - layer.Offset.X, -rect.Top - layer.Offset.Y);
            var docRect = new SKRectI(rect.Left + layer.Offset.X, rect.Top + layer.Offset.Y,
                rect.Right + layer.Offset.X, rect.Bottom + layer.Offset.Y);
            foreach (var el in layer.Elements)
            {
                if (layer.IsElementHidden(el.Id)) continue;
                if (!el.Bounds.IntersectsWith(docRect)) continue;
                el.Render(canvas);
            }
            canvas.Flush();
        }
        return pixels;
    }

    /// <summary>讀基底像素（圖層座標範圍）成 premul uint 陣列。</summary>
    public static unsafe uint[] ReadPixels(TileSurface surface, SKRectI rect)
    {
        var pixels = new uint[Math.Max(0, rect.Width * rect.Height)];
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var tile = surface.GetTileForRead(idx);
            if (tile == null) continue;
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, rect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            var src = (uint*)tile.Pixels;
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                var srcRow = src + (y - tileRect.Top) * Tile.Size + (inter.Left - tileRect.Left);
                var dstIndex = (y - rect.Top) * rect.Width + (inter.Left - rect.Left);
                new ReadOnlySpan<uint>(srcRow, inter.Width).CopyTo(pixels.AsSpan(dstIndex, inter.Width));
            }
        }
        return pixels;
    }

    /// <summary>
    /// 把遮罩讀成 <paramref name="rect"/>（圖層座標，縮小了 2^<paramref name="level"/> 倍）那麼大的陣列；
    /// 縮小時每一塊看正中央那一格。<paramref name="offset"/>＝圖層座標 → 遮罩座標的位移
    /// （<see cref="LayerEffect.MaskAnchor"/>：遮罩建立當時的圖層位移，不是現在的）。
    /// 選取與效果的遮罩建好就不再改，不必握鎖；逐列分給背景執行緒，所以也不可以握著鎖呼叫。
    /// </summary>
    internal static byte[] ReadMask(MaskSurface mask, SKRectI rect, SKPointI offset, int level = 0)
    {
        var result = ScratchArrays.Rent<byte>(rect.Width * rect.Height);
        var middle = (1 << level) >> 1;
        Parallel.For(0, rect.Height, BackgroundCores.Options(), y =>
        {
            var row = result.AsSpan(y * rect.Width, rect.Width);
            var maskX = (rect.Left << level) + offset.X;
            var maskY = ((rect.Top + y) << level) + middle + offset.Y;
            if (level == 0)
            {
                mask.CopyRow(maskX, maskY, row);
                return;
            }
            Span<byte> full = stackalloc byte[rect.Width << level];
            mask.CopyRow(maskX, maskY, full);
            for (var x = 0; x < row.Length; x++) row[x] = full[(x << level) + middle];
        });
        return result;
    }
}
