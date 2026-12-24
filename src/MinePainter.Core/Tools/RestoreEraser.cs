using System.Numerics;
using System.Runtime.CompilerServices;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 反向橡皮擦（橡皮擦／去背筆按住 Alt）刷回去的「原本」，每層一份：
/// 做過 AI 去背的層＝第一次去背之前；其他的層＝這一輪擦除之前。
///
/// 之後在這層畫過、調過顏色都照樣能刷，跟原本不一樣的通通刷回原本（使用者 2026-12-22 指定）。
/// 只有兩種情況刷不了：那次去背／擦除已經被 undo 掉，或圖層縮放、旋轉、翻轉過，原本的位置對不上。
///
/// 快照是引用式的（<see cref="TileSnapshot"/> 對每格 AddRef），只有後來改過的格才多佔記憶體。
/// </summary>
public sealed class EraseBaseline : IDisposable
{
    private sealed class Original(TileSnapshot snapshot, RasterLayer layer, bool fromRemoval)
    {
        public readonly TileSnapshot Snapshot = snapshot;
        public readonly bool FromRemoval = fromRemoval;

        /// <summary>第一步去背／擦除做完的 <see cref="HistoryManager.StateId"/>；那一步還沒推進歷史是 null。</summary>
        public long? Anchor;

        /// <summary>最後一次擦除／還原後的像素版本與狀態：看得出這一輪中間有沒有別的操作插隊。</summary>
        public int Revision = layer.Surface.Revision;
        public readonly HashSet<long> States = [];

        private readonly TileSurface _surface = layer.Surface;
        private readonly object _frame = layer.PixelFrame;

        public bool Fits(RasterLayer l) => ReferenceEquals(_surface, l.Surface) && ReferenceEquals(_frame, l.PixelFrame);
    }

    // shortcut: 去背過的層刪掉後快照留到關檔才放, 有人反覆「去背→刪層」吃光記憶體時再清
    private readonly Dictionary<Guid, Original> _originals = [];

    /// <summary>
    /// 開始一筆擦除：需要的話重新拍一張。
    /// 不要在 Document.SyncRoot 內呼叫：這裡會拿歷史鎖，順序與 Undo（歷史鎖 → SyncRoot）相反。
    /// </summary>
    public void BeginErase(RasterLayer layer, HistoryManager history)
    {
        if (layer.Document is not { } doc) return;
        // 一般擦除中間插了別的操作就算新的一輪：不然一路畫下來，Alt 會退回第一次擦之前的老樣子
        if (InRound(layer, history))
        {
            _originals[layer.Id].States.Add(history.StateId);
            return;
        }
        // 擦除的只留最近一層的
        foreach (var id in _originals.Where(p => !p.Value.FromRemoval).Select(p => p.Key).ToList()) Forget(id);
        lock (doc.SyncRoot) Set(layer, layer.Surface.Snapshot(), fromRemoval: false);
        _originals[layer.Id].States.Add(history.StateId);
    }

    /// <summary>還在同一輪嗎：上次擦除／還原之後，這層像素沒被別的操作改過。去背過的層永遠算。</summary>
    public bool InRound(RasterLayer layer, HistoryManager history) =>
        CanRestore(layer, history) && _originals[layer.Id] is var o &&
        (o.FromRemoval || o.Revision == layer.Surface.Revision || o.States.Contains(history.StateId));

    /// <summary>AI 去背推完歷史後呼叫；<paramref name="snapshot"/> 是去掉之前的像素（所有權轉移）。</summary>
    public void AfterRemoval(TileSnapshot snapshot, RasterLayer layer, HistoryManager history)
    {
        // 連去好幾次：原本＝第一次之前的樣子
        if (CanRestore(layer, history) && _originals[layer.Id].FromRemoval) snapshot.Dispose();
        else Set(layer, snapshot, fromRemoval: true);
        AfterStroke(layer, history);
    }

    /// <summary>一筆擦除／還原推完歷史後呼叫。</summary>
    public void AfterStroke(RasterLayer layer, HistoryManager history)
    {
        if (!_originals.TryGetValue(layer.Id, out var o)) return;
        o.Anchor ??= history.StateId;
        o.Revision = layer.Surface.Revision;
        o.States.Add(history.StateId);
    }

    /// <summary>這個圖層現在有東西可以刷回來嗎。</summary>
    public bool CanRestore(RasterLayer layer, HistoryManager history) =>
        _originals.TryGetValue(layer.Id, out var o) && o.Fits(layer) &&
        o.Anchor is { } anchor && history.IsApplied(anchor);

    /// <summary>原本的那一格（null＝這一格當時是空的）。</summary>
    public Tile? TileAt(RasterLayer layer, TileIndex idx) => _originals[layer.Id].Snapshot.GetTile(idx);

    private void Set(RasterLayer layer, TileSnapshot snapshot, bool fromRemoval)
    {
        Forget(layer.Id);
        _originals[layer.Id] = new Original(snapshot, layer, fromRemoval);
    }

    private void Forget(Guid id)
    {
        if (_originals.Remove(id, out var o)) o.Snapshot.Dispose();
    }

    public void Dispose()
    {
        foreach (var id in _originals.Keys.ToList()) Forget(id);
    }
}

/// <summary>
/// 反向橡皮擦的筆劃：沿著游標用圓形 dab 把基準快照的像素混回圖層。
///
/// 這條路徑不走 StrokeBuffer —— 那個緩衝只帶「一個顏色 + 一張遮罩」，
/// 畫得出擦除（DstOut）與上色（SrcOver），畫不出「把原本的像素放回來」。
/// 所以直接寫進圖層的 tile（同去背筆的 dab 步調），拖曳中就看得到內容長回來，
/// undo 仍然是整筆一步（落筆前的快照 + TileDeltaEntry）。
/// </summary>
public sealed class RestoreStroke
{
    private TileSnapshot? _before;
    private RasterLayer? _layer;
    private SKPoint _last;
    private float _carry;
    private SKRectI _dirtyDoc;
    private float _radius;
    private float _hardness;
    private float _opacity;
    private bool _inRound;

    public bool IsActive { get; private set; }

    /// <summary>落筆。回傳 false＝沒有原本可刷（呼叫端自己提示）。</summary>
    public bool Begin(EditorSession session, RasterLayer layer, SKPoint p,
        float radius, float hardness, float opacity)
    {
        var doc = session.Document;
        if (!session.EraseBaseline.CanRestore(layer, session.History)) return false;
        _inRound = session.EraseBaseline.InRound(layer, session.History);

        _layer = layer;
        _radius = Math.Max(0.5f, radius);
        _hardness = Math.Clamp(hardness, 0f, 1f);
        _opacity = Math.Clamp(opacity, 0f, 1f);
        _last = p;
        _carry = 0f;
        _dirtyDoc = SKRectI.Empty;
        IsActive = true;

        SKRectI dirty;
        lock (doc.SyncRoot)
        {
            _before = layer.Surface.Snapshot();
            dirty = Dab(session, p);
        }
        if (!dirty.IsEmpty) layer.Invalidate(dirty);
        return true;
    }

    public void Continue(EditorSession session, ReadOnlySpan<ToolPointerEvent> points)
    {
        if (!IsActive || _layer == null) return;
        var dirty = SKRectI.Empty;
        lock (session.Document.SyncRoot)
        {
            foreach (var e in points) dirty = Union(dirty, Advance(session, e.DocPosition));
        }
        if (!dirty.IsEmpty) _layer.Invalidate(dirty);
    }

    /// <summary>放開：推一步 undo（沒動到任何像素就不推）。</summary>
    public void End(EditorSession session, SKPoint p)
    {
        if (!IsActive) return;
        IsActive = false;
        var layer = _layer;
        _layer = null;

        TileDeltaEntry? entry = null;
        lock (session.Document.SyncRoot)
        {
            if (layer != null) Advance(session, p);
            if (layer != null && layer.Document == session.Document && !_dirtyDoc.IsEmpty)
            {
                var affected = new SKRectI(
                    _dirtyDoc.Left - layer.Offset.X, _dirtyDoc.Top - layer.Offset.Y,
                    _dirtyDoc.Right - layer.Offset.X, _dirtyDoc.Bottom - layer.Offset.Y);
                entry = TileDeltaEntry.Capture("反向橡皮擦", layer, _before!, affected);
            }
            _before?.Dispose();
            _before = null;
        }

        if (entry != null)
        {
            session.History.Push(entry);
            // 中間插過別的操作：不接回同一輪，下一次擦才會把後來畫的也拍進去
            if (_inRound) session.EraseBaseline.AfterStroke(layer!, session.History);
        }
        if (!_dirtyDoc.IsEmpty) layer?.Invalidate(_dirtyDoc);
    }

    /// <summary>沿 _last→p 以固定間距落 dab（同去背筆：間距 = 半徑/4，最少 1px）。</summary>
    private SKRectI Advance(EditorSession session, SKPoint p)
    {
        var spacing = Math.Max(1f, _radius * 0.25f);
        var dx = p.X - _last.X;
        var dy = p.Y - _last.Y;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3f) return SKRectI.Empty;

        var dirty = SKRectI.Empty;
        var t = spacing - _carry;
        while (t <= len)
        {
            var q = new SKPoint(_last.X + dx * (t / len), _last.Y + dy * (t / len));
            dirty = Union(dirty, Dab(session, q));
            t += spacing;
        }
        _carry = len - (t - spacing);
        _last = p;
        return dirty;
    }

    /// <summary>
    /// 單個 dab：圈內每個像素依覆蓋度往基準色靠回去（premul 線性內插）。
    /// 已經跟基準一樣的格、列、像素直接跳過；真的有像素要改才取寫入權 —— 取了就整格複製、還會記進 undo。
    /// </summary>
    private unsafe SKRectI Dab(EditorSession session, SKPoint center)
    {
        var layer = _layer!;
        var tip = new Capsule(center, center, _radius, _hardness);
        var rect = SKRectI.Intersect(tip.Bounds, session.Document.Bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return SKRectI.Empty;
        var rows = new StampRow[rect.Height];
        tip.Rows(rect, rows);

        var selection = session.Selection?.Mask;
        Span<float> amount = stackalloc float[BrushRaster.RowCapacity];
        Span<byte> selected = stackalloc byte[Tile.Size];
        Span<uint> mixed = stackalloc uint[Tile.Size];
        Span<uint> blank = stackalloc uint[Tile.Size];
        blank.Clear();
        selected.Fill(255);

        var off = layer.Offset;
        var inLayer = rect;
        inLayer.Offset(-off.X, -off.Y);
        var dirty = SKRectI.Empty;
        foreach (var idx in TileIndex.CoveringRect(inLayer))
        {
            var source = session.EraseBaseline.TileAt(layer, idx);
            var tile = layer.Surface.GetTileForRead(idx);
            if (ReferenceEquals(source, tile)) continue; // 還共用著同一格（或兩邊都空）

            var cell = idx.ToPixelRect();
            var part = SKRectI.Intersect(cell, inLayer);
            var changed = false;
            for (var y = part.Top; y < part.Bottom; y++)
            {
                var (docY, row) = (y + off.Y, rows[y - inLayer.Top]);
                var left = Math.Max(part.Left + off.X, row.Left); // 從這裡開始左右都是 doc 座標
                var right = Math.Min(part.Right + off.X, row.Right);
                if (left >= right) continue;

                var at = (y - cell.Top) * Tile.Size + (left - off.X - cell.Left);
                ReadOnlySpan<uint> to = source == null ? blank : new((uint*)source.Pixels + at, right - left);
                ReadOnlySpan<uint> from = tile == null ? blank : new((uint*)tile.Pixels + at, right - left);
                var same = from[..(right - left)].CommonPrefixLength(to);
                if (same == right - left) continue;
                left += same;
                at += same;
                var count = right - left;
                from = from.Slice(same, count);
                to = to.Slice(same, count);

                tip.Coverage(docY, row, left, right, amount);
                if (selection != null || _opacity < 1f)
                {
                    selection?.CopyRow(left, docY, selected[..count]);
                    for (var i = 0; i < count; i++) amount[i] = amount[i] * _opacity * (selected[i] / 255f);
                }
                Lerp(from, to, amount, mixed);
                if (from.SequenceEqual(mixed[..count])) continue;

                if (!changed) tile = layer.Surface.GetTileForWrite(idx);
                changed = true;
                mixed[..count].CopyTo(new Span<uint>((uint*)tile!.Pixels + at, count));
            }

            if (!changed) continue;
            part.Offset(off.X, off.Y);
            dirty = Union(dirty, part);
        }

        _dirtyDoc = Union(_dirtyDoc, dirty);
        return dirty;
    }

    /// <summary>一列像素的內插，與逐像素的 <see cref="Lerp(uint, uint, float)"/> 逐位元相同。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Lerp(ReadOnlySpan<uint> from, ReadOnlySpan<uint> to, ReadOnlySpan<float> amount, Span<uint> mixed)
    {
        var i = 0;
        for (; i <= from.Length - Vector<uint>.Count; i += Vector<uint>.Count)
        {
            var a = new Vector<uint>(from[i..]);
            var b = new Vector<uint>(to[i..]);
            var t = new Vector<float>(amount[i..]);
            (Channel(a, b, t, 0) | Channel(a, b, t, 8) | Channel(a, b, t, 16) | Channel(a, b, t, 24)).CopyTo(mixed[i..]);
        }
        for (; i < from.Length; i++) mixed[i] = Lerp(from[i], to[i], amount[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> Channel(Vector<uint> from, Vector<uint> to, Vector<float> t, int shift)
    {
        var mask = new Vector<uint>(255u);
        var a = Vector.ConvertToSingle(Vector.AsVectorInt32(Vector.ShiftRightLogical(from, shift) & mask));
        var b = Vector.ConvertToSingle(Vector.AsVectorInt32(Vector.ShiftRightLogical(to, shift) & mask));
        var v = Vector.ConvertToInt32(a + (b - a) * t + new Vector<float>(0.5f));
        return Vector.ShiftLeft(Vector.AsVectorUInt32(v), shift);
    }

    /// <summary>premul BGRA 的逐通道內插（t = 1 完全回到基準）。</summary>
    private static uint Lerp(uint from, uint to, float t)
    {
        if (t >= 1f) return to;
        uint result = 0;
        for (var shift = 0; shift < 32; shift += 8)
        {
            var a = (int)((from >> shift) & 0xFF);
            var b = (int)((to >> shift) & 0xFF);
            var v = (uint)(a + (b - a) * t + 0.5f);
            result |= Math.Min(v, 255u) << shift;
        }
        return result;
    }

    private static SKRectI Union(SKRectI a, SKRectI b) =>
        a.IsEmpty ? b : b.IsEmpty ? a : SKRectI.Union(a, b);
}
