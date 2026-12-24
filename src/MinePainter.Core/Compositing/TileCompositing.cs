using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Compositing;

/// <summary>同步圖層像素合成；呼叫端持有文件鎖，排程與影像回收由 Compositor 管理。</summary>
internal static partial class TileCompositing
{
    /// <summary>
    /// 把這一組合成起來的樣子寫進一塊緩衝（premul BGRA）；範圍內每個像素都會寫到。
    /// 格與格獨立，分給合成執行緒一起做 —— 浮動內容與拆離圖層由呼叫端先解析好，body 不能取鎖。
    /// </summary>
    internal static void ReadGroupPixelsLocked(GroupLayer group, SKRectI docRect, IntPtr destination, int rowBytes,
        StrokeBuffer? strokeBuffer, Selections.FloatingSelection? floating,
        (Guid? Id, bool IncludesElements) detachedLayer)
    {
        var cells = TileIndex.CoveringRect(docRect).ToArray();
        CompositeWorkers.Run(cells.Length, i =>
        {
            var tileRect = cells[i].ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, docRect);
            using var surface = SKSurface.Create(Tile.Info) ?? throw new InsufficientMemoryException("配不出合成用的畫布。");
            surface.Canvas.Clear(SKColors.Transparent);
            CompositeGroup(group, surface, tileRect, strokeBuffer, floating, detachedLayer);
            surface.Canvas.Flush();
            var offset = (long)(inter.Top - docRect.Top) * rowBytes + (inter.Left - docRect.Left) * (long)sizeof(uint);
            surface.ReadPixels(new SKImageInfo(inter.Width, inter.Height, SKColorType.Bgra8888, SKAlphaType.Premul),
                destination + (nint)offset, rowBytes, inter.Left - tileRect.Left, inter.Top - tileRect.Top);
        });
    }

    /// <summary>整張合成一批做幾格。執行緒是大家共用的，一次整張丟進去，畫面自己的合成就排不進來。</summary>
    private const int CellsPerBatch = 32;

    /// <summary>
    /// 同步合成整份文件（匯出、縮圖用），拼成一張影像。內部自行取 SyncRoot，但只用來拍凍結複本，之後都從複本算：
    /// 不擋介面，途中誰改了文件，出來的也還是拍的那一刻。算壞任何一格都會丟出來，不會默默少一塊。
    /// </summary>
    public static unsafe SKImage RenderComposite(Document doc)
    {
        using var frozen = FreezeRendered(doc);
        var bounds = frozen.Bounds;
        using var bitmap = new SKBitmap(new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixels = (uint*)bitmap.GetPixels(); // 一開始全透明
        RenderTiles(frozen, (idx, tile) =>
        {
            var cell = idx.ToPixelRect();
            var part = SKRectI.Intersect(cell, bounds);
            for (var y = part.Top; y < part.Bottom; y++)
                new ReadOnlySpan<uint>((uint*)tile.Pixels + (y - cell.Top) * Tile.Size, part.Width)
                    .CopyTo(new Span<uint>(pixels + (long)y * bounds.Width + part.Left, part.Width));
        });
        bitmap.SetImmutable(); // 影像直接接手那塊記憶體，不再複製一次
        return SKImage.FromBitmap(bitmap) ?? throw new InvalidOperationException("合成結果建立失敗");
    }

    /// <summary>同步合成整份文件，結果直接就是一格格 tile（平面化用；不必先拼成一整張再切開）。</summary>
    public static TileSurface RenderToSurface(Document doc)
    {
        using var frozen = FreezeRendered(doc);
        var result = new TileSurface();
        RenderTiles(frozen, result.RestoreTile);
        result.ClearOutside(frozen.Bounds);
        return result;
    }

    /// <summary>拍一份凍結複本，效果堆疊都算到最新；群組效果的來源不含進行中的預覽。</summary>
    private static Document FreezeRendered(Document doc)
    {
        Effects.LayerEffectRenderer.RenderAllNow(doc, Compositor.StaticGroupSourceLocked); // 先在原文件上算（含 worker 正在算的），算好的留得住
        var frozen = OutputRender.Freeze(doc);
        Effects.LayerEffectRenderer.RenderAllNow(frozen, Compositor.StaticGroupSourceLocked); // 拍之前剛好又被改過的那幾層
        return frozen;
    }

    /// <summary>
    /// 把凍結複本的每一格合成好交給 <paramref name="land"/>（全透明的不交）。格子只是借用，要留著就自己佔一份引用；
    /// land 會被好幾條執行緒同時呼叫。
    /// </summary>
    private static void RenderTiles(Document frozen, Action<TileIndex, Tile> land)
    {
        foreach (var cells in TileIndex.CoveringRect(frozen.Bounds).Chunk(CellsPerBatch))
        {
            CompositeWorkers.Run(cells.Length, i =>
            {
                var tile = Tile.Rent(TilePool.Shared);
                try
                {
                    using (var surface = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes))
                    {
                        CompositeGroup(frozen.Root, surface, cells[i].ToPixelRect(), null, null, (null, false));
                        surface.Canvas.Flush();
                    }
                    if (!tile.IsBlank()) land(cells[i], tile);
                }
                finally
                {
                    tile.Release();
                }
            });

            // 這幾格的群組與物件快取用不到了。留到最後的話，每個群組都要再多佔一整份畫布的記憶體
            foreach (var node in frozen.Descendants())
            {
                if (node is GroupLayer group) group.Cache.Release();
                else if (node is RasterLayer raster) raster.ElementCache.Release();
            }
        }
    }

    /// <summary>
    /// 走像素路徑的調整：一格讀成 premul BGRA、就地套、包成新影像（呼叫端 Dispose）。
    /// 直接從 surface 讀（合成用的 surface 一律是一格大小，同 ReadCompositePixels），緩衝從池子借 ——
    /// 先 Snapshot 再讀會多複製一整格，256KB 的陣列每格 new 一塊又直接進 LOH。
    /// </summary>
    private static unsafe SKImage ApplyPixelAdjustment(SKSurface surface, Adjustments.IAdjustment adjustment)
    {
        const int count = Tile.Size * Tile.Size;
        var pool = System.Buffers.ArrayPool<uint>.Shared;
        var pixels = pool.Rent(count);
        try
        {
            fixed (uint* ptr = pixels)
            {
                surface.ReadPixels(Tile.Info, (IntPtr)ptr, Tile.RowBytes, 0, 0);
                adjustment.ApplyPixels(pixels, count);
                return SKImage.FromPixelCopy(Tile.Info, (IntPtr)ptr, Tile.RowBytes);
            }
        }
        finally
        {
            pool.Return(pixels);
        }
    }

    /// <summary>
    /// 把群組內容合成到 surface（canvas 原點 = tileRect 左上）。回傳是否畫了東西。
    /// <paramref name="draft"/>＝先求有：逐像素的調整（3D LUT）改用近似的色彩濾鏡，快上許多，準的之後再合成一次。
    /// </summary>
    internal static bool CompositeGroup(GroupLayer group, SKSurface surface, SKRectI tileRect,
        StrokeBuffer? strokeBuffer, Selections.FloatingSelection? floating, (Guid? Id, bool IncludesElements) detachedLayer,
        bool hasBackdrop = false, bool draft = false)
    {
        var canvas = surface.Canvas;
        var drew = hasBackdrop;
        foreach (var child in group.Children)
        {
            if (!child.IsVisible || child.Opacity <= 0) continue;

            // 限制通道／遮色片：要先留一份「畫之前」的像素，畫完再套回去（見 RestoreChannels）。
            // 遮色片整格 0 的子層在這格根本不用畫；整格 255 又沒限制通道的就當沒有遮色片。
            var childMask = child is GroupLayer ? null : child.Mask;
            var childCoverage = childMask == null ? MaskCoverage.Full : ClassifyMask(childMask, tileRect);
            if (childCoverage == MaskCoverage.Empty) continue;
            var needsBackdrop = child.RestrictedChannels != 0 || childCoverage == MaskCoverage.Partial;
            var channelBackdrop = needsBackdrop ? ReadCompositePixels(surface) : null;
            try
            {

            switch (child)
            {
                case AdjustmentLayer adj:
                {
                    if (!drew) break; // 下方無內容 → 調整無事可做

                    // 套在目前累積的內容（= 同群組內、其下方兄弟的合成結果）上。
                    // Opacity 作為調整強度：filtered 以該 alpha 疊回原圖。
                    canvas.Flush();
                    var full = adj.Opacity >= 1f;
                    using var paint = new SKPaint
                    {
                        BlendMode = full ? SKBlendMode.Src : SKBlendMode.SrcOver,
                        Color = SKColors.White.WithAlpha((byte)(adj.Opacity * 255)),
                    };
                    if (adj.Adjustment.RequiresPixelPath && !draft)
                    {
                        // 色彩濾鏡做不到的調整（3D LUT）：讀出來逐像素算，再當一張圖畫回去
                        using var filtered = ApplyPixelAdjustment(surface, adj.Adjustment);
                        canvas.DrawImage(filtered, 0, 0, paint);
                        break;
                    }
                    using var snap = surface.Snapshot();
                    using var filter = adj.Adjustment.CreateColorFilter();
                    paint.ColorFilter = filter;
                    canvas.DrawImage(snap, 0, 0, paint);
                    break;
                }
                case RasterLayer raster:
                {
                    // 拖曳中被拆下來的圖層（EditorSession.LayerOverlay）：像素改由 render thread
                    // 每幀直接覆疊，合成結果裡不能有它（否則畫面上會出現兩份）。
                    // 但物件（文字）不跟著 Offset 走，仍舊由合成器畫 —— 少了這條文字會在拖曳時消失。
                    var detached = detachedLayer.Id is { } d && raster.Id == d;

                    var stroke = strokeBuffer;
                    var strokeHere = !detached && stroke != null && stroke.ShouldOverlay(raster) &&
                                     stroke.DirtyBounds.IntersectsWith(tileRect);
                    // 效果堆疊作用中：物件已經併進效果快取（外框／陰影要包住文字），不再另外畫
                    var elementsInFx = raster.HasActiveEffects && raster.FxCache.Rendered;
                    var elementTile = raster.HasElements && !elementsInFx ? RenderElementTile(raster, tileRect) : null;
                    var floatingHere = !detached && floating != null && floating.LayerId == raster.Id &&
                                       floating.TargetBounds.IntersectsWith(tileRect);

                    if (detached)
                    {
                        // 覆疊層已含物件（效果快取快照／文字圖層整層拖曳）：這裡不再畫，否則兩份
                        if (elementTile == null || detachedLayer.IncludesElements) break;
                        using (var pixmap = elementTile.AsPixmap())
                        using (var img = SKImage.FromPixels(pixmap))
                        {
                            canvas.DrawImage(img, 0, 0);
                        }
                        drew = true;
                        break;
                    }

                    if (!strokeHere && elementTile == null && !floatingHere && !CustomBlend.IsCustom(raster.BlendMode))
                    {
                        drew |= CompositeRasterContent(raster, canvas, tileRect, raster.Opacity);
                        break;
                    }

                    // 圖層 = 像素 + 物件（+ 進行中的筆劃／浮動內容預覽）。這些疊加內容
                    // 原則上要先在隔離層合成，圖層的 opacity/blend 才會整體套用一次
                    // （否則重疊處會算兩次），橡皮擦的 DstOut 也才不會擦穿到下方圖層。
                    //
                    // 但 SrcOver 有結合律：正常混合 + 不透明度 100% + 不是橡皮擦時，
                    // 直接畫在同一張 canvas 上的結果完全相同 —— 省下的那張 256KB 離屏緩衝
                    // （配置 + 清空 + 疊回）是拖曳大片浮動內容時每格最貴的一筆。
                    var custom = CustomBlend.IsCustom(raster.BlendMode);
                    var isolate = raster.Opacity < 1f ||
                                  raster.BlendMode != BlendMode.Normal ||
                                  (strokeHere && stroke!.IsEraser);

                    // Skia 沒有的混合模式：內容先隔離畫到一格暫存 tile，再由 CustomBlend 逐像素疊上去
                    using var scratch = custom ? SKSurface.Create(Tile.Info) : null;
                    var target = scratch?.Canvas ?? canvas;
                    if (custom) target.Clear(SKColors.Transparent);
                    else if (isolate)
                    {
                        using var layerPaint = new SKPaint
                        {
                            Color = new SKColor(255, 255, 255, (byte)(raster.Opacity * 255)),
                            BlendMode = raster.BlendMode.ToSkia(),
                        };
                        canvas.SaveLayer(layerPaint);
                    }

                    CompositeRasterContent(raster, target, tileRect, isolate ? 1f : raster.Opacity);
                    if (strokeHere) DrawStrokeOverlay(stroke!, target, tileRect);
                    if (floatingHere)
                    {
                        target.Save();
                        target.Translate(-tileRect.Left, -tileRect.Top);
                        floating!.DrawInto(target, preview: true);
                        target.Restore();
                    }
                    if (elementTile != null)
                    {
                        using var pixmap = elementTile.AsPixmap();
                        using var img = SKImage.FromPixels(pixmap);
                        target.DrawImage(img, 0, 0);
                    }

                    if (custom)
                    {
                        target.Flush();
                        using var content = scratch!.Snapshot();
                        CustomBlend.DrawImage(surface, content, 0, 0, raster.Opacity, raster.BlendMode);
                    }
                    else if (isolate) canvas.Restore();
                    drew = true;
                    break;
                }

                case GroupLayer nested:
                {
                    if (nested.IsPassThrough || nested.Mask != null)
                    {
                        drew |= CompositeMaskedGroup(nested, surface, tileRect, strokeBuffer, floating, detachedLayer, drew, draft);
                        break;
                    }
                    // isolated composite：先拿群組內容的快取 tile，再以群組 opacity/blend 疊上。
                    // 群組有效果堆疊且已算好時，拿的是「整組套過效果」的那份（外框／陰影包住整組，
                    // 而不是每個子層各一份）；還沒算好就先畫原本的內容，不要讓整組消失。
                    var groupIdx = TileIndex.FromPixel(tileRect.Left, tileRect.Top);
                    var contentTile = nested.EffectsRendered
                        ? nested.FxCache.Surface.GetTileForRead(groupIdx)
                        : RenderGroupTile(nested, tileRect, strokeBuffer, floating, detachedLayer, draft);
                    if (contentTile != null)
                    {
                        using var pixmap = contentTile.AsPixmap();
                        using var img = SKImage.FromPixels(pixmap);
                        if (CustomBlend.IsCustom(nested.BlendMode))
                        {
                            CustomBlend.DrawImage(surface, img, 0, 0, nested.Opacity, nested.BlendMode);
                        }
                        else
                        {
                            using var paint = new SKPaint
                            {
                                Color = new SKColor(255, 255, 255, (byte)(nested.Opacity * 255)),
                                BlendMode = nested.BlendMode.ToSkia(),
                            };
                            canvas.DrawImage(img, 0, 0, paint);
                        }
                        drew = true;
                    }
                    break;
                }
            }
            if (channelBackdrop != null) RestoreChannels(surface, channelBackdrop, child.RestrictedChannels, childMask, tileRect);
            }
            finally
            {
                channelBackdrop?.Release();
            }
        }
        return drew;
    }

    /// <summary>
    /// 取群組內容在某 doc tile 的隔離合成結果（未套群組 opacity/blend）。
    /// 快取命中直接回傳；否則重新合成進快取。null = 全透明。
    /// 在 compositor 執行緒、Document.SyncRoot 內呼叫。
    /// </summary>
    internal static Tile? RenderGroupTile(GroupLayer group, SKRectI tileRect,
        StrokeBuffer? strokeBuffer, Selections.FloatingSelection? floating, (Guid? Id, bool IncludesElements) detachedLayer,
        bool draft = false)
    {
        var idx = TileIndex.FromPixel(tileRect.Left, tileRect.Top);
        if (group.Cache.IsClean(idx))
            return group.Cache.Surface.GetTileForRead(idx);

        var tile = group.Cache.Surface.GetTileForWrite(idx);
        bool drew;
        using (var surface = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes))
        {
            surface.Canvas.Clear(SKColors.Transparent);
            drew = CompositeGroup(group, surface, tileRect, strokeBuffer, floating, detachedLayer, draft: draft);
            surface.Canvas.Flush();
        }

        if (!drew)
        {
            group.Cache.Surface.RemoveTile(idx);
            tile = null;
        }

        if (!draft) group.Cache.MarkClean(idx); // 近似的那份不能留著：下一趟準的會直接拿去用
        return tile;
    }

    /// <summary>
    /// 取某圖層「物件層」在該 doc tile 的顯示快取。
    /// 物件永不 rasterize 進圖層像素，只進這份快取（保持永遠可再編輯）。
    /// </summary>
    private static Tile? RenderElementTile(RasterLayer layer, SKRectI tileRect)
    {
        var idx = TileIndex.FromPixel(tileRect.Left, tileRect.Top);
        if (layer.ElementCache.IsClean(idx))
            return layer.ElementCache.Surface.GetTileForRead(idx);

        var tile = layer.ElementCache.Surface.GetTileForWrite(idx);
        var drew = false;
        using (var surface = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes))
        {
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(-tileRect.Left, -tileRect.Top);
            foreach (var el in layer.Elements)
            {
                if (layer.IsElementHidden(el.Id)) continue; // 畫布內編輯／手勢快照中，由 overlay 顯示
                if (!el.Bounds.IntersectsWith(tileRect)) continue;
                el.Render(canvas);
                drew = true;
            }
            canvas.Flush();
        }

        if (!drew)
        {
            layer.ElementCache.Surface.RemoveTile(idx);
            tile = null;
        }

        layer.ElementCache.MarkClean(idx);
        return tile;
    }

    private static bool CompositeRasterContent(RasterLayer layer, SKCanvas canvas, SKRectI tileRect, float opacity)
    {
        // 圖層座標系中，此輸出 tile 對應的範圍
        var srcRect = new SKRectI(
            tileRect.Left - layer.Offset.X, tileRect.Top - layer.Offset.Y,
            tileRect.Right - layer.Offset.X, tileRect.Bottom - layer.Offset.Y);

        using var paint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, (byte)(opacity * 255)),
            BlendMode = layer.BlendMode.ToSkia(),
        };

        var drew = false;
        var source = layer.DisplaySurface; // 有效果堆疊時拿套用後的快取
        foreach (var srcIdx in TileIndex.CoveringRect(srcRect))
        {
            var tile = source.GetTileForRead(srcIdx);
            if (tile == null) continue;

            // 畫別人的像素之前先佔一份引用：零拷貝的 SKImage 直接指著那塊緩衝，
            // 中途被釋放（寫時複製、undo 還原）就會還進池子被別人借走 —— 那是原生層的當機。
            if (!tile.TryAddRef()) continue;
            try
            {
                using var pixmap = tile.AsPixmap();
                using var img = SKImage.FromPixels(pixmap); // 零拷貝；引用期間有效
                var srcTileRect = srcIdx.ToPixelRect();
                canvas.DrawImage(
                    img,
                    srcTileRect.Left + layer.Offset.X - tileRect.Left,
                    srcTileRect.Top + layer.Offset.Y - tileRect.Top,
                    paint);
            }
            finally
            {
                tile.Release();
            }
            drew = true;
        }
        return drew;
    }

    /// <summary>
    /// 把筆劃照它在畫面上的樣子直接畫進一張圖層座標的表面（<paramref name="offset"/>＝圖層在文件上的位移）。
    /// 只碰遮罩碰得到的格。在 Document.SyncRoot 內呼叫。
    /// </summary>
    internal static void BakeStroke(StrokeBuffer stroke, TileSurface surface, SKPointI offset)
    {
        var cells = stroke.Mask.Tiles.Keys.SelectMany(idx =>
        {
            var area = idx.ToPixelRect();
            area.Offset(-offset.X, -offset.Y);
            return TileIndex.CoveringRect(area);
        }).Distinct().ToArray();
        CompositeWorkers.Run(cells.Length, i =>
        {
            var tile = surface.GetTileForWrite(cells[i]);
            using var target = SKSurface.Create(Tile.Info, tile.Pixels, Tile.RowBytes);
            var onDocument = cells[i].ToPixelRect();
            onDocument.Offset(offset.X, offset.Y);
            DrawStrokeOverlay(stroke, target.Canvas, onDocument);
            target.Canvas.Flush();
            if (tile.IsBlank()) surface.RemoveTile(cells[i]);
        });
    }

    /// <summary>把進行中筆劃的遮罩畫到隔離層上（doc 座標；canvas 原點 = tileRect 左上）。</summary>
    private static unsafe void DrawStrokeOverlay(StrokeBuffer stroke, SKCanvas canvas, SKRectI tileRect)
    {
        var color = stroke.IsEraser
            ? SKColors.White.WithAlpha((byte)(stroke.Opacity * 255))
            : stroke.Color.WithAlpha((byte)(stroke.Color.Alpha * stroke.Opacity));

        using var paint = new SKPaint
        {
            Color = color,
            BlendMode = stroke.IsEraser ? SKBlendMode.DstOut : SKBlendMode.SrcOver,
        };
        var maskInfo = new SKImageInfo(MaskTile.Size, MaskTile.Size, SKColorType.Alpha8, SKAlphaType.Premul);

        foreach (var (maskIdx, maskTile) in stroke.Mask.Tiles)
        {
            var maskRect = maskIdx.ToPixelRect();
            if (!maskRect.IntersectsWith(tileRect)) continue;

            fixed (byte* ptr = maskTile.Alpha)
            {
                using var img = SKImage.FromPixels(maskInfo, (IntPtr)ptr, MaskTile.Size);
                canvas.DrawImage(img, maskRect.Left - tileRect.Left, maskRect.Top - tileRect.Top, paint);
            }
        }
    }
}
