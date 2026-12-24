using System.Buffers;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>去背筆的取樣方式（對應 Photoshop 背景橡皮擦的「取樣」）。</summary>
public enum BackgroundSampling
{
    /// <summary>連續：每個 dab 都以筆刷中心（熱點）當時的顏色為背景色。</summary>
    Continuous,
    /// <summary>一次：整劃只用落筆瞬間熱點的顏色。</summary>
    Once,
}

public sealed record BackgroundEraserSettings
{
    public float Radius { get; set; } = 20f;        // doc px
    public float Hardness { get; set; } = 1f;       // 筆刷邊緣硬度 0..1
    public byte Tolerance { get; set; } = 32;       // 與背景色的最大色差（0..255）
    /// <summary>柔邊 0..1：色差超過容許度後再多 Softness×容許度 的漸層帶（0 = 硬切）。</summary>
    public float Softness { get; set; } = 0.5f;
    public BackgroundSampling Sampling { get; set; } = BackgroundSampling.Continuous;
    /// <summary>限制「連續」：只擦與熱點相連的那一片相近色，不擦圈內孤立的相近色區。</summary>
    public bool Contiguous { get; set; } = true;
    /// <summary>保護前景色：與前景色相近的像素不擦；並用「背景色→前景色」的色差軸估計半透明邊緣。</summary>
    public bool ProtectForeground { get; set; }
}

/// <summary>
/// 去背筆（Photoshop「背景橡皮擦」的演算法）：
/// 筆刷中心是一個「熱點」，每個 dab 先取熱點顏色當背景色，圈內與背景色相近的像素才被擦掉、
/// 差很多的（= 前景物件）留著。所以只要沿著物件邊緣塗，背景會被吃掉而物件不受傷，
/// 這是它與普通橡皮擦最大的差別。
///
/// 每個像素的擦除量 = 筆刷覆蓋度 × 色差權重：
/// * 色差 ≤ 容許度 → 全擦；容許度～容許度×(1+柔邊) → smoothstep 漸弱；再遠 → 不擦。
///   漸層帶讓髮絲、毛邊這種「半是背景半是物件」的像素得到部分 alpha，而不是鋸齒硬邊。
/// * 保護前景色開啟時，額外沿「背景色→前景色」這條色軸投影（單軸色差鍵，
///   與去綠幕的 color-difference key 同型）：越靠近前景色越保留，等於一個輕量的 alpha 估計；
///   與前景色本身相近的像素完全不擦。
/// * 限制「連續」時只擦 dab 內與熱點四連通相連的像素（小範圍 flood）。
///
/// 擦除量寫進 StrokeBuffer（取 max，wash 語意），合成器即時預覽、PointerUp 才以 DstOut 烙進圖層，
/// 與橡皮擦共用同一條 commit / undo 路徑。
/// </summary>
public sealed class BackgroundEraserTool : ITool, IBrushCursorTool
{
    public string Name => "去背筆";

    public BackgroundEraserSettings Settings { get; } = new();

    public float CursorRadius => Settings.Radius;

    private readonly RestoreStroke _restore = new();
    private TileSnapshot? _beforeSnapshot;
    private RasterLayer? _targetLayer;
    private bool _strokeActive;
    private SKPoint _last;
    private float _carry; // 上一段沒用完的 dab 間距
    private SKColor? _sampled; // 取樣模式「一次」時整劃固定的背景色（null = 落筆在透明處，整劃不擦）

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (session.Document.ActiveLayer is not RasterLayer layer) return;
        if (layer.IsTextLayer)
        {
            session.Notify("文字圖層不能直接繪製；要畫請先「圖層文字平面化」");
            return;
        }

        // Alt＝反向：把這一輪擦掉的擦回來（與橡皮擦同一套，見 RestoreStroke）
        if (e.Modifiers.HasFlag(ToolModifiers.Alt))
        {
            if (!_restore.Begin(session, layer, e.DocPosition, Settings.Radius, Settings.Hardness, 1f))
                session.Notify("沒有東西可以刷回來：這層還沒擦過或去背過，或之後縮放、旋轉過");
            return;
        }

        var doc = session.Document;
        SKRectI dirty;
        session.EraseBaseline.BeginErase(layer, session.History);
        lock (doc.SyncRoot)
        {
            _beforeSnapshot = layer.Surface.Snapshot();
            session.StrokeBuffer.SettleLinger(doc);
            session.StrokeBuffer.Begin(layer.Id, session.Foreground, 1f, isEraser: true);
            _sampled = Settings.Sampling == BackgroundSampling.Once
                ? SampleAt(layer, e.DocPosition)
                : null;
            _last = e.DocPosition;
            _carry = 0f;
            dirty = Dab(layer, e.DocPosition, session);
        }
        _targetLayer = layer;
        _strokeActive = true;
        // 擦除量還在 StrokeBuffer 裡、圖層像素沒動，只要重新合成（同 BrushTool.OnPointerDown）
        if (!dirty.IsEmpty) layer.InvalidateComposite(dirty);
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session) => OnPointerMoves([e], session);

    /// <summary>每個中間點都要吃：熱點沿著軌跡取色，跳過去就會取錯。整批只拿一次鎖、只標一次髒。</summary>
    public void OnPointerMoves(ReadOnlySpan<ToolPointerEvent> points, EditorSession session)
    {
        if (_restore.IsActive)
        {
            _restore.Continue(session, points);
            return;
        }
        if (!_strokeActive || _targetLayer == null) return;
        var dirty = SKRectI.Empty;
        lock (session.Document.SyncRoot)
        {
            foreach (var e in points) dirty = Union(dirty, Advance(_targetLayer, e.DocPosition, session));
        }
        if (!dirty.IsEmpty) _targetLayer.InvalidateComposite(dirty);
        TilePool.Shared.Reserve(session.StrokeBuffer.Mask.TileCount); // 放開時最多寫這麼多格，記憶體先備好
    }

    public void OnPointerUp(ToolPointerEvent e, EditorSession session)
    {
        if (_restore.IsActive)
        {
            _restore.End(session, e.DocPosition);
            return;
        }
        if (!_strokeActive) return;
        _strokeActive = false;

        var target = _targetLayer!;
        BrushTool.Land(session, Name, target, _beforeSnapshot!, erasing: true,
            () => Advance(target, e.DocPosition, session));
        _targetLayer = null;
        _beforeSnapshot = null;
    }

    /// <summary>沿 _last→p 以固定間距落 dab（間距 = 半徑/4，最少 1px）；回傳 dirty（doc 座標）。</summary>
    private SKRectI Advance(RasterLayer layer, SKPoint p, EditorSession session)
    {
        var spacing = Math.Max(1f, Math.Max(0.5f, Settings.Radius) * 0.25f);
        var dx = p.X - _last.X;
        var dy = p.Y - _last.Y;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3f) return SKRectI.Empty;

        var dirty = SKRectI.Empty;
        var t = spacing - _carry;
        while (t <= len)
        {
            var q = new SKPoint(_last.X + dx * (t / len), _last.Y + dy * (t / len));
            dirty = Union(dirty, Dab(layer, q, session));
            t += spacing;
        }
        _carry = len - (t - spacing);
        _last = p;
        return dirty;
    }

    private static SKRectI Union(SKRectI a, SKRectI b) =>
        a.IsEmpty ? b : b.IsEmpty ? a : SKRectI.Union(a, b);

    /// <summary>讀 doc 座標處的圖層顏色（反 premul）；透明回傳 null。</summary>
    private static unsafe SKColor? SampleAt(RasterLayer layer, SKPoint doc)
    {
        var x = (int)MathF.Floor(doc.X) - layer.Offset.X;
        var y = (int)MathF.Floor(doc.Y) - layer.Offset.Y;
        var tile = layer.Surface.GetTileForRead(new TileIndex(x >> 8, y >> 8));
        if (tile == null) return null;
        var px = ((uint*)tile.Pixels)[((y & 255) << 8) | (x & 255)];
        return Unpremul(px);
    }

    /// <summary>premul BGRA → 直接色（alpha 0 → null）。</summary>
    private static SKColor? Unpremul(uint px)
    {
        var a = (int)(px >> 24);
        if (a == 0) return null;
        var b = (int)(px & 0xFF) * 255 / a;
        var g = (int)((px >> 8) & 0xFF) * 255 / a;
        var r = (int)((px >> 16) & 0xFF) * 255 / a;
        return new SKColor((byte)Math.Min(r, 255), (byte)Math.Min(g, 255), (byte)Math.Min(b, 255), (byte)a);
    }

    /// <summary>單個 dab：以中心熱點顏色為背景色，計算圈內每個像素的擦除量並蓋進 StrokeBuffer。</summary>
    private SKRectI Dab(RasterLayer layer, SKPoint center, EditorSession session)
    {
        var bg = Settings.Sampling == BackgroundSampling.Once ? _sampled : SampleAt(layer, center);
        if (bg is not { } background) return SKRectI.Empty; // 熱點在透明處：沒有背景色可取，不擦

        var tip = new Capsule(center, center, Settings.Radius, Settings.Hardness);
        var rect = SKRectI.Intersect(tip.Bounds, session.Document.Bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return SKRectI.Empty;

        var rented = ArrayPool<byte>.Shared.Rent(rect.Width * rect.Height + 64); // 尾端的餘裕給向量整批讀
        try
        {
            var inLayer = rect;
            inLayer.Offset(-layer.Offset.X, -layer.Offset.Y);
            new BackgroundKey(background, session.Foreground, Settings).Weigh(layer.Surface, inLayer, rented);
            if (Settings.Contiguous && !BackgroundKey.KeepConnected(rented, rect.Width, rect.Height,
                    (int)MathF.Floor(center.X) - rect.Left, (int)MathF.Floor(center.Y) - rect.Top))
            {
                return SKRectI.Empty;
            }
            return BrushRaster.Stamp(session.StrokeBuffer.Mask, tip, rect, session.Selection?.Mask, rented);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
