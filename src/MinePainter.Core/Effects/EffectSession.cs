using MinePainter.Core.Compositing;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 一次「效果／調整」套用的生命週期（paint.net 的效果對話框流程）：
/// 開始時快照圖層（COW，零拷貝），每次預覽都從快照讀來源、算完寫回圖層（受選取遮罩混合），
/// 確定時以快照 vs 現況擷取 TileDeltaEntry 進 history，取消時把快照裝回。
/// 來源永遠是快照，所以連續預覽不會累積。
/// </summary>
public sealed class EffectSession : IEffectPreviewTarget, IDisposable
{
    private readonly EditorSession _session;
    private readonly RasterLayer _layer;
    private readonly TileSnapshot _before;
    private readonly SKRectI _regionDoc;
    private readonly SKRectI _regionLayer;
    private readonly MaskSurface? _selection; // 選取的遮罩（doc 座標，建好就不再改）；null = 無選取（全 255）
    private readonly object _sourceGate = new();
    private SKRectI _sourceRect;
    private uint[]? _sourcePixels;
    private long[]? _histogram;
    private bool _disposed;

    public RasterLayer Layer => _layer;
    public SKRectI Region => _regionDoc;
    public bool IsEmpty => _regionDoc.Width <= 0 || _regionDoc.Height <= 0;

    public EffectSession(EditorSession session, RasterLayer layer)
    {
        _session = session;
        _layer = layer;
        var doc = session.Document;

        lock (doc.SyncRoot)
        {
            _before = layer.Surface.Snapshot();
            var selection = session.Selection is { IsEmpty: false } s ? s : null;
            _regionDoc = SKRectI.Intersect(selection?.Bounds ?? doc.Bounds, doc.Bounds);
            if (_regionDoc.Width <= 0 || _regionDoc.Height <= 0) _regionDoc = SKRectI.Empty;
            _regionLayer = ToLayer(_regionDoc);
            _selection = selection?.Mask;
        }
    }

    private SKRectI ToLayer(SKRectI doc) => new(
        doc.Left - _layer.Offset.X, doc.Top - _layer.Offset.Y,
        doc.Right - _layer.Offset.X, doc.Bottom - _layer.Offset.Y);

    /// <summary>建立渲染上下文（來源依 margin 從快照讀出並快取）。可在背景執行緒呼叫。</summary>
    public EffectContext CreateContext(IEffect effect, CancellationToken ct = default)
    {
        var doc = _session.Document;
        var margin = effect.SourceMargin;
        SKRectI srcDoc;
        if (margin == EffectContext.WholeLayer)
        {
            srcDoc = doc.Bounds;
        }
        else
        {
            srcDoc = _regionDoc;
            srcDoc.Inflate(Math.Max(0, margin), Math.Max(0, margin));
            srcDoc = SKRectI.Intersect(srcDoc, doc.Bounds);
        }

        uint[] pixels;
        lock (_sourceGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 全圖預覽在任何半徑下都讀同一範圍，按 margin 存會累積數百份相同原圖。
            // 選取範圍變大時只保留最新來源；已交出的 context 自己持有陣列，仍可安全算完。
            if (_sourcePixels == null || _sourceRect != srcDoc)
            {
                _sourcePixels = TileMip.Read(_before, 0, ToLayer(srcDoc));
                _sourceRect = srcDoc;
            }
            pixels = _sourcePixels;
        }

        return new EffectContext(_regionDoc, srcDoc, pixels, new SKSizeI(doc.Width, doc.Height))
        {
            PrimaryColor = _session.Foreground,
            Cancellation = ct,
        };
    }

    /// <summary>
    /// 渲染並寫回圖層（預覽）。在背景執行緒呼叫；取消時丟 OperationCanceledException、不動圖層。
    /// 回傳後呼叫端負責 <see cref="Invalidate"/>（或直接用 <see cref="RenderAndApply"/>）。
    /// </summary>
    public void RenderAndApply(IEffect effect, CancellationToken ct = default)
    {
        if (IsEmpty) return;
        var ctx = CreateContext(effect, ct);
        effect.Render(ctx);
        ct.ThrowIfCancellationRequested();
        Apply(ctx.Dst);
        Invalidate();
    }

    /// <summary>把目標像素（Region 大小）寫進圖層，依選取遮罩與快照混合。</summary>
    public unsafe void Apply(uint[] dst)
    {
        if (IsEmpty) return;
        var doc = _session.Document;
        var w = _regionDoc.Width;
        var selected = _selection == null ? null : LayerEffectRenderer.ReadMask(_selection, _regionDoc, SKPointI.Empty);
        lock (doc.SyncRoot)
        {
            foreach (var idx in TileIndex.CoveringRect(_regionLayer))
            {
                var tileRect = idx.ToPixelRect();
                var inter = SKRectI.Intersect(tileRect, _regionLayer);
                if (inter.Width <= 0 || inter.Height <= 0) continue;

                var beforeTile = _before.GetTile(idx);
                var tile = _layer.Surface.GetTileForWrite(idx);
                var dstPtr = (uint*)tile.Pixels;
                var beforePtr = beforeTile == null ? null : (uint*)beforeTile.Pixels;

                for (var y = inter.Top; y < inter.Bottom; y++)
                {
                    var rowLocal = (y - _regionLayer.Top) * w;
                    var tileRow = (y - tileRect.Top) * Tile.Size;
                    if (selected == null)
                    {
                        // 沒有選取＝整列照搬（這段持有 SyncRoot，愈短愈好）
                        dst.AsSpan(rowLocal + (inter.Left - _regionLayer.Left), inter.Width)
                            .CopyTo(new Span<uint>(dstPtr + tileRow + (inter.Left - tileRect.Left), inter.Width));
                        continue;
                    }
                    for (var x = inter.Left; x < inter.Right; x++)
                    {
                        var local = rowLocal + (x - _regionLayer.Left);
                        var value = dst[local];
                        var m = selected[local];
                        if (m < 255)
                        {
                            var before = beforePtr == null ? 0 : beforePtr[tileRow + (x - tileRect.Left)];
                            value = m == 0 ? before : EffectMath.Lerp256(before, value, m + (m >> 7));
                        }
                        dstPtr[tileRow + (x - tileRect.Left)] = value;
                    }
                }

                if (tile.IsBlank()) _layer.Surface.RemoveTile(idx);
            }
        }
    }

    public void Invalidate() => _layer.Invalidate(_regionDoc);

    void IEffectPreviewTarget.Preview(IEffect effect, CancellationToken ct) => RenderAndApply(effect, ct);

    /// <summary>確定：擷取差異進 history。回傳 false = 沒有任何像素改變。</summary>
    public bool Commit(string label)
    {
        if (IsEmpty) return false;
        var doc = _session.Document;
        TileDeltaEntry? entry;
        lock (doc.SyncRoot)
        {
            entry = TileDeltaEntry.Capture(label, _layer, _before, _regionLayer);
        }
        if (entry == null) return false;
        _session.History.Push(entry);
        Invalidate();
        return true;
    }

    /// <summary>取消：把快照裝回受影響的格。</summary>
    public void Cancel()
    {
        if (IsEmpty) return;
        var doc = _session.Document;
        lock (doc.SyncRoot)
        {
            foreach (var idx in TileIndex.CoveringRect(_regionLayer))
            {
                var before = _before.GetTile(idx);
                if (ReferenceEquals(before, _layer.Surface.GetTileForRead(idx))) continue;
                _layer.Surface.RestoreTile(idx, before);
            }
        }
        Invalidate();
    }

    /// <summary>來源範圍縮成小圖（選點器的底圖），最長邊 ≤ maxSize；caller 負責 Dispose。</summary>
    public SKBitmap RenderThumbnail(int maxSize)
    {
        // 從夠用的那一階縮小版縮下去，不必為了一張小圖把整張相片讀過一遍
        var level = 0;
        while (level < TileMip.MaxLevel && Math.Max(_regionDoc.Width, _regionDoc.Height) >> (level + 1) >= maxSize) level++;
        var rect = LayerEffectRenderer.Shrink(_regionLayer, level);
        return ThumbnailOf(TileMip.Read(_before, level, rect), rect, maxSize);
    }

    /// <summary>把一塊 BGRA premul 緩衝區縮成縮圖（群組效果也用這個 —— 它沒有自己的像素表面）。</summary>
    public static unsafe SKBitmap ThumbnailOf(uint[] pixels, SKRectI rect, int maxSize)
    {
        var w = Math.Max(1, rect.Width);
        var h = Math.Max(1, rect.Height);
        var scale = Math.Min(1f, maxSize / (float)Math.Max(w, h));
        var tw = Math.Max(1, (int)MathF.Round(w * scale));
        var th = Math.Max(1, (int)MathF.Round(h * scale));
        var thumb = new SKBitmap(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (pixels.Length < w * h) return thumb;

        using var canvas = new SKCanvas(thumb);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        canvas.Clear(SKColors.Transparent);
        fixed (uint* ptr = pixels)
        {
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var image = SKImage.FromPixels(info, (IntPtr)ptr, w * 4);
            canvas.DrawImage(image, SKRect.Create(0, 0, tw, th), paint);
            canvas.Flush();
        }
        return thumb;
    }

    /// <summary>
    /// 來源範圍的 RGB 合併直方圖（straight 色、只計 alpha &gt; 0；色階／自動色階用）。
    /// 直接逐格讀快照，不先拼成一整塊；大圖一樣要幾十毫秒，別在介面執行緒上算。
    /// </summary>
    public unsafe long[] Histogram()
    {
        if (IsEmpty) return new long[256];
        if (_histogram != null) return _histogram;
        var cells = _before.Tiles.Where(t => t.Key.ToPixelRect().IntersectsWith(_regionLayer)).ToArray();
        return _histogram = Tally(cells.Length, (i, counts) =>
        {
            var cell = cells[i].Key.ToPixelRect();
            var part = SKRectI.Intersect(cell, _regionLayer);
            Span<byte> coverage = stackalloc byte[_selection == null ? 0 : part.Width];
            for (var y = part.Top; y < part.Bottom; y++)
            {
                _selection?.CopyRow(part.Left - _regionLayer.Left + _regionDoc.Left, y - _regionLayer.Top + _regionDoc.Top, coverage);
                var row = (uint*)cells[i].Value.Pixels + (y - cell.Top) * Tile.Size + part.Left - cell.Left;
                Count(new ReadOnlySpan<uint>(row, part.Width), coverage, counts);
            }
        });
    }

    /// <summary>一塊緩衝區的 RGB 合併直方圖（straight 色、只計 alpha &gt; 0）。</summary>
    public static long[] HistogramOf(uint[] pixels)
    {
        const int Chunk = 1 << 16;
        return Tally((pixels.Length + Chunk - 1) / Chunk, (i, counts) =>
            Count(pixels.AsSpan(i * Chunk, Math.Min(Chunk, pixels.Length - i * Chunk)), default, counts));
    }

    /// <summary>每條執行緒各數各的，最後再加總。</summary>
    private static long[] Tally(int parts, Action<int, long[]> count)
    {
        var total = new long[256];
        Parallel.For(0, parts, BackgroundCores.Options(), () => new long[256], (i, _, counts) =>
        {
            count(i, counts);
            return counts;
        }, counts =>
        {
            lock (total)
                for (var i = 0; i < total.Length; i++) total[i] += counts[i];
        });
        return total;
    }

    /// <summary><paramref name="coverage"/> 是 0 的像素不算；空的＝全部都算。</summary>
    private static void Count(ReadOnlySpan<uint> pixels, ReadOnlySpan<byte> coverage, long[] counts)
    {
        for (var i = 0; i < pixels.Length; i++)
        {
            if (EffectMath.A(pixels[i]) == 0 || (!coverage.IsEmpty && coverage[i] == 0)) continue;
            EffectMath.Unpremul(pixels[i], out var b, out var g, out var r, out _);
            counts[r]++;
            counts[g]++;
            counts[b]++;
        }
    }

    public void Dispose()
    {
        lock (_sourceGate)
        {
            if (_disposed) return;
            _disposed = true;
            _sourcePixels = null;
            _before.Dispose();
        }
    }
}
