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
                var source = job.RasterSource?.Read(job.Token)
                             ?? ReadGroupSource(doc, (GroupLayer)job.Layer, job.Compute, groupReader, job.Token);
                result = ApplyStack(job.Layer, job.Effects, source, job.Compute, job.Offset, job.DocSize,
                    job.ContentRotation, job.Token);
            }

            cells.AddRange(TileIndex.CoveringRect(job.Write));
            if (job.Full) cells = cells.Union(job.Previous!.Tiles.Keys).ToList(); // 範圍外的舊格也要收掉
            built = new Tile?[cells.Count];
            Parallel.For(0, built.Length, new ParallelOptions { CancellationToken = job.Token },
                i => built[i] = BuildTile(job, result, cells[i]));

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
    private static unsafe uint[] ReadGroupSource(Document doc, GroupLayer group, SKRectI rect,
        GroupPixelReader? reader, CancellationToken ct)
    {
        reader ??= Compositor.StaticGroupSourceLocked; // 烙印、預覽、測試直接呼叫：不含進行中的筆劃／浮動內容
        var pixels = new uint[rect.Width * rect.Height];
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
    /// </summary>
    private static uint[] ApplyStack(LayerNode layer, List<LayerEffect> effects, uint[] current, SKRectI rect,
        SKPointI? maskOffset, SKSizeI docSize, float contentRotation, CancellationToken ct)
    {
        foreach (var entry in effects)
        {
            ct.ThrowIfCancellationRequested();
            var ctx = new EffectContext(rect, rect, current, docSize)
            {
                PrimaryColor = entry.Color,
                Cancellation = ct,
                ContentRotation = contentRotation,
            };
            try
            {
                entry.Effect.Render(ctx);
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

            var output = ctx.Dst;
            if (entry.Mask != null && maskOffset is { } offset)
            {
                var mask = ReadMask(entry.Mask, rect, entry.MaskAnchor ?? offset);
                for (var p = 0; p < output.Length; p++)
                {
                    var m = mask[p];
                    if (m == 0) output[p] = current[p];
                    else if (m < 255) output[p] = EffectMath.Lerp256(current[p], output[p], m + (m >> 7));
                }
            }
            current = output;
        }
        return current;
    }

    /// <summary>
    /// 把結果裝成一格：寫回範圍以外接舊的內容，算不到的部分是透明。null＝全透明。
    /// 內容跟快取裡那格一樣就沿用那格、跟底圖一樣就跟底圖共用：版本號不變，畫面不必重傳貼圖，也不多佔記憶體。
    /// </summary>
    private static unsafe Tile? BuildTile(EffectJob job, uint[] result, TileIndex idx)
    {
        var tileRect = idx.ToPixelRect();
        var write = SKRectI.Intersect(tileRect, job.Write);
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
        if (complete) cache.Rendered = true;

        var write = job.Full || firstTime ? LayerEffectCache.Union(covered, job.Write) : job.Write;
        var off = layer.EffectOffset;
        layer.InvalidateComposite(new SKRectI(
            write.Left + off.X, write.Top + off.Y,
            write.Right + off.X, write.Bottom + off.Y));
        cache.End(job);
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

        var doc = layer.Document;
        return ApplyStack(layer, layer.Effects.Where(e => e.Enabled).ToList(), pixels, bounds, maskOffset: null,
            doc == null ? new SKSizeI(bounds.Width, bounds.Height) : new SKSizeI(doc.Width, doc.Height),
            element is Vectors.TextElement rotated ? rotated.Rotation : 0f, CancellationToken.None);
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
    /// 把遮罩讀成圖層座標範圍的 byte 陣列。<paramref name="offset"/>＝圖層座標 → 遮罩座標的位移
    /// （<see cref="LayerEffect.MaskAnchor"/>：遮罩建立當時的圖層位移，不是現在的）。
    /// </summary>
    internal static byte[] ReadMask(MaskSurface mask, SKRectI layerRect, SKPointI offset)
    {
        var result = new byte[layerRect.Width * layerRect.Height];
        var docRect = new SKRectI(layerRect.Left + offset.X, layerRect.Top + offset.Y,
            layerRect.Right + offset.X, layerRect.Bottom + offset.Y);
        foreach (var (idx, tile) in mask.Tiles)
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, docRect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                Array.Copy(tile.Alpha, (y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left),
                    result, (y - docRect.Top) * layerRect.Width + (inter.Left - docRect.Left), inter.Width);
            }
        }
        return result;
    }
}
