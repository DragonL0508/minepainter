using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 筆刷：dab → StrokeBuffer 預覽，PointerUp 一次 commit 進圖層 + TileDeltaEntry。
/// EraserTool 繼承並改為 DstOut。
///
/// 按住 Alt＝反向（與選取工具的 Alt 減選同一個概念）：筆刷變成擦除、
/// 橡皮擦變成「刷回原本的樣子」（見 <see cref="RestoreStroke"/>）。
/// </summary>
public class BrushTool : ITool, IBrushCursorTool
{
    public virtual string Name => "筆刷";
    protected virtual bool IsEraser => false;

    public BrushSettings Settings { get; } = new();

    public float CursorRadius => Settings.Radius;

    private readonly BrushEngine _engine = new();
    private readonly RestoreStroke _restore = new();
    private TileSnapshot? _beforeSnapshot;
    private RasterLayer? _targetLayer;
    private bool _strokeActive;
    private bool _erasing; // 這一劃是擦除嗎（橡皮擦，或筆刷按著 Alt）

    public void OnPointerDown(ToolPointerEvent e, EditorSession session)
    {
        if (session.Document.ActiveLayer is not RasterLayer layer) return;
        if (layer.IsTextLayer)
        {
            session.Notify("文字圖層不能直接繪製；要畫請先「圖層文字平面化」");
            return;
        }

        // Alt＝反向。橡皮擦的反向是「還原這一輪擦掉的」，不是拿主色畫上去 ——
        // 那只是筆刷，救不回被擦掉的原始像素。
        var alt = e.Modifiers.HasFlag(ToolModifiers.Alt);
        if (IsEraser && alt)
        {
            if (!_restore.Begin(session, layer, e.DocPosition,
                    Settings.Radius, Settings.Hardness, Settings.Opacity))
            {
                session.Notify("沒有東西可以刷回來：這層還沒擦過或去背過，或之後縮放、旋轉過");
            }
            return;
        }
        // 上面已經接走「橡皮擦 + Alt」，剩下的：橡皮擦＝擦、筆刷 + Alt＝擦、筆刷＝畫
        _erasing = IsEraser || alt;

        var doc = session.Document;
        SKRectI dirty;
        bool effectOnly;
        // 擦之前先備好還原基準（同一輪連續擦除共用一份，見 EraseBaseline）
        if (_erasing) session.EraseBaseline.BeginErase(layer, session.History);
        lock (doc.SyncRoot)
        {
            effectOnly = _erasing && IsEffectOnly(layer, e.DocPosition);
            _beforeSnapshot = layer.Surface.Snapshot();
            session.StrokeBuffer.Begin(layer.Id, session.Foreground, Settings.Opacity, _erasing);
            // 平滑都以螢幕像素定義（縮小檢視時手抖與整數座標樓梯都被放大同樣倍數）
            var docPerScreenPx = 1f / Math.Max(e.ViewScale, 1e-3f);
            // 樓梯窗 = 三個螢幕像素，滯後不到一個螢幕像素
            _engine.SmoothingWindow = 3f * docPerScreenPx;
            // 手抖穩定：100% = 16 螢幕像素的繩長/平滑距離
            _engine.Stabilize = Math.Clamp(Settings.Smoothing, 0f, 100f) / 100f * 16f * docPerScreenPx;
            dirty = _engine.BeginStroke(e.DocPosition, session.StrokeBuffer, Settings,
                session.Selection?.Mask, doc.Bounds);
        }
        _targetLayer = layer;
        _strokeActive = true;
        // 2026-12-19 回報「文字平面化後橡皮擦擦不掉」：平面化只把文字變成像素，效果堆疊還活著，
        // 而橡皮擦擦的是效果之前的原圖 ——「故障」推出來的碎片、外框、陰影底下原圖是空的，
        // 拖的時候預覽看似擦掉、放開效果重算又長回來。擋不了（筆刷半徑內可能有真的像素），至少講清楚。
        if (effectOnly)
            session.Notify("這裡是圖層效果畫出來的，原圖是空的，橡皮擦擦不到；要照畫面擦，先在「效果堆疊」按「烙印」");
        // 筆劃還在 StrokeBuffer 裡、圖層像素一個都沒動：只要重新合成（合成器把筆劃疊上去），
        // 不能走 Invalidate —— 那會把效果快取標髒，效果堆疊每動一下滑鼠就整段重算一次，
        // 而合成器要等效果算完才肯合成，效果多的專案畫起來就一頓一頓的（2026-09-07 回報）。
        // 祖先群組的快取仍要標髒，InvalidateComposite 有做。
        layer.InvalidateComposite(dirty);
    }

    /// <summary>
    /// 起筆點畫面上有東西、但那是效果畫的（基底像素是空的）。
    /// shortcut: 只看起筆點那一個像素, 有人被「原圖有墨、但效果把它搬到別處」騙到時再改成比對整個筆刷範圍
    /// </summary>
    private static bool IsEffectOnly(RasterLayer layer, SKPoint docPos)
    {
        if (!layer.EffectsRendered) return false;
        var x = (int)MathF.Floor(docPos.X) - layer.Offset.X;
        var y = (int)MathF.Floor(docPos.Y) - layer.Offset.Y;
        var pixel = new SKRectI(x, y, x + 1, y + 1);
        return Effects.LayerEffectRenderer.ReadPixels(layer.Surface, pixel)[0] >> 24 == 0
               && Effects.LayerEffectRenderer.ReadPixels(layer.DisplaySurface, pixel)[0] >> 24 != 0;
    }

    public void OnPointerMove(ToolPointerEvent e, EditorSession session)
    {
        if (_restore.IsActive)
        {
            _restore.Continue(session, e.DocPosition);
            return;
        }
        if (!_strokeActive) return;
        var doc = session.Document;

        SKRectI dirty;
        lock (doc.SyncRoot)
        {
            dirty = _engine.ContinueStroke(e.DocPosition, session.StrokeBuffer, Settings,
                session.Selection?.Mask, doc.Bounds);
        }
        if (!dirty.IsEmpty) _targetLayer?.InvalidateComposite(dirty); // 同 OnPointerDown：像素沒變，效果快取別動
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

        var doc = session.Document;
        var buffer = session.StrokeBuffer;
        var target = _targetLayer;
        _targetLayer = null;

        TileDeltaEntry? entry = null;
        SKRectI dirtyDoc;
        lock (doc.SyncRoot)
        {
            _engine.EndStroke(e.DocPosition, buffer, Settings, session.Selection?.Mask, doc.Bounds);
            dirtyDoc = buffer.DirtyBounds;
            var linger = false;
            if (target != null && target.Document == doc && !dirtyDoc.IsEmpty)
            {
                CommitStroke(target, buffer);

                // 圖層座標的受影響範圍
                var affected = new SKRectI(
                    dirtyDoc.Left - target.Offset.X, dirtyDoc.Top - target.Offset.Y,
                    dirtyDoc.Right - target.Offset.X, dirtyDoc.Bottom - target.Offset.Y);
                entry = TileDeltaEntry.Capture(Name, target, _beforeSnapshot!, affected);

                // 有效果堆疊的層：先在鎖內標髒（渲染端才不會在標髒前誤判快取是新的），
                // 筆劃留成餘暉疊在舊快取上，等快取追上再收（見 StrokeBuffer.IsLingering）
                if (target.HasActiveEffects)
                {
                    target.Invalidate(dirtyDoc);
                    buffer.Linger(target.Surface.Revision);
                    linger = true;
                }
            }

            if (!linger) buffer.End();
            _beforeSnapshot?.Dispose();
            _beforeSnapshot = null;
        }

        if (entry != null)
        {
            session.History.Push(entry);
            // 這一步是我們推的：同一輪的下一筆擦除才不會誤判「中間有人插隊」而重拍基準
            if (_erasing) session.EraseBaseline.AfterStroke(target!, session.History);
        }
        if (!dirtyDoc.IsEmpty && !buffer.IsLingering) target?.Invalidate(dirtyDoc);
    }

    /// <summary>把筆劃遮罩以正確語意烙進圖層（在 SyncRoot 內）。</summary>
    internal static unsafe void CommitStroke(RasterLayer layer, StrokeBuffer buffer)
    {
        var color = buffer.IsEraser
            ? SKColors.White.WithAlpha((byte)(buffer.Opacity * 255))
            : buffer.Color.WithAlpha((byte)(buffer.Color.Alpha * buffer.Opacity));
        var blend = buffer.IsEraser ? SKBlendMode.DstOut : SKBlendMode.SrcOver;

        using var paint = new SKPaint { Color = color, BlendMode = blend };
        var maskInfo = new SKImageInfo(MaskTile.Size, MaskTile.Size, SKColorType.Alpha8, SKAlphaType.Premul);

        // 受影響的「圖層 tile」：stroke 是 doc 座標，先轉圖層座標
        var strokeDoc = buffer.DirtyBounds;
        var strokeLayer = new SKRectI(
            strokeDoc.Left - layer.Offset.X, strokeDoc.Top - layer.Offset.Y,
            strokeDoc.Right - layer.Offset.X, strokeDoc.Bottom - layer.Offset.Y);

        foreach (var layerIdx in TileIndex.CoveringRect(strokeLayer))
        {
            var layerTileRect = layerIdx.ToPixelRect();
            var tileDoc = SKRectI.Create(
                layerTileRect.Left + layer.Offset.X, layerTileRect.Top + layer.Offset.Y, Tile.Size, Tile.Size);

            // 筆劃外接矩形裡沒被畫到的格不要 GetTileForWrite：快照在，每格都會整格複製、還被當成「有變」
            // 記進 undo（4K 上一條對角線就是 64 MB）。只保留原本順手回收全透明格的行為。
            if (!buffer.Mask.TilesIn(tileDoc).Any())
            {
                if (layer.Surface.GetTileForRead(layerIdx) is { } idle && idle.IsBlank())
                    layer.Surface.RemoveTile(layerIdx);
                continue;
            }

            var layerTile = layer.Surface.GetTileForWrite(layerIdx);
            using var surface = SKSurface.Create(Tile.Info, layerTile.Pixels, Tile.RowBytes);
            var canvas = surface.Canvas;

            // canvas 座標 = 圖層 tile 內部；把 doc 座標的 mask 對位過來
            canvas.Translate(-layerTileRect.Left - layer.Offset.X, -layerTileRect.Top - layer.Offset.Y);

            foreach (var (maskIdx, maskTile) in buffer.Mask.TilesIn(tileDoc))
            {
                var maskRect = maskIdx.ToPixelRect(); // doc 座標
                fixed (byte* ptr = maskTile.Alpha)
                {
                    using var img = SKImage.FromPixels(maskInfo, (IntPtr)ptr, MaskTile.Size);
                    canvas.DrawImage(img, maskRect.Left, maskRect.Top, paint);
                }
            }
            canvas.Flush();

            if (layerTile.IsBlank())
                layer.Surface.RemoveTile(layerIdx); // 橡皮擦擦光的格回收
        }
    }
}

public sealed class EraserTool : BrushTool
{
    public override string Name => "橡皮擦";
    protected override bool IsEraser => true;
}

/// <summary>
/// 鉛筆：硬邊、無反鋸齒的方形筆尖（像素繪圖用；paint.net／Aseprite 的鉛筆對應）。
/// 與筆刷共用同一套筆劃流程，只是覆蓋度非 0 即 1，而且不做手抖平滑 ——
/// 像素圖要的是「按下去那一格就是那一格」。
/// </summary>
public sealed class PencilTool : BrushTool
{
    public override string Name => "鉛筆";

    public PencilTool()
    {
        Settings.Radius = 0.5f;   // 1px
        Settings.Hardness = 1f;
        Settings.Smoothing = 0f;
        Settings.Aliased = true;
    }
}
