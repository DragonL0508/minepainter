using MinePainter.Core.Documents;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 一劃筆劃的暫存：覆蓋度遮罩（doc 座標）+ 顏色/不透明度。
/// 筆劃期間 compositor 把它疊在目標圖層上預覽；PointerUp 才 commit 進圖層。
/// 「整劃不透明度」語意：重疊 dab 取 max 覆蓋度，不會自我加深。
/// 存取一律在 Document.SyncRoot 內。
///
/// 餘暉（<see cref="IsLingering"/>）：目標圖層有效果堆疊時，筆劃烙進圖層後效果快取要在背景重算，
/// 這段時間畫面拿的還是舊的快取 —— 預覆疊一收掉，剛擦掉的東西就會「閃回來」一下再消失
/// （使用者 2026-09-06 回報「橡皮擦擦掉的瞬間會回溯」）。所以烙進去之後不立刻收，
/// 繼續疊在舊快取上，等快取追上（或這層又被別人改了）才收。
/// </summary>
public sealed class StrokeBuffer
{
    public MaskSurface Mask { get; } = new() { Recycled = true };

    public bool IsActive { get; private set; }

    /// <summary>已烙進圖層、只是還留在畫面上等效果快取追上。</summary>
    public bool IsLingering { get; private set; }

    private int _lingerRevision;
    private int _lingerMark;
    private readonly object _overlayGate = new();

    // 已經烙進圖層、群組套過效果的那一份裡卻還沒有的筆跡（連續快畫幾筆，效果還沒算到第一筆）
    private readonly List<(Layers.RasterLayer Layer, MaskSurface Mask)> _landed = [];

    public Guid TargetLayerId { get; private set; }
    public SKColor Color { get; private set; }
    public float Opacity { get; private set; } = 1f;
    public bool IsEraser { get; private set; }

    /// <summary>整劃用什麼顏色、怎麼疊上去；橡皮擦是照覆蓋度擦掉。</summary>
    public (SKColor Color, SKBlendMode Blend) Ink => IsEraser
        ? (SKColors.White.WithAlpha((byte)(Opacity * 255)), SKBlendMode.DstOut)
        : (Color.WithAlpha((byte)(Color.Alpha * Opacity)), SKBlendMode.SrcOver);

    public SKRectI DirtyBounds => Mask.Bounds;

    public void Begin(Guid targetLayerId, SKColor color, float opacity, bool isEraser)
    {
        if (IsLingering) End();
        if (IsActive) throw new InvalidOperationException("前一劃尚未結束。");
        IsActive = true;
        TargetLayerId = targetLayerId;
        Color = color;
        Opacity = Math.Clamp(opacity, 0f, 1f);
        IsEraser = isEraser;
        Mask.Clear();
    }

    public void End()
    {
        IsActive = false;
        IsLingering = false;
        Mask.Clear();
    }

    /// <summary>
    /// 筆劃已烙進圖層（表面版本 <paramref name="surfaceRevision"/>、效果快取的時戳 <paramref name="mark"/>），先別收，留成餘暉。
    /// </summary>
    internal void Linger(int surfaceRevision, int mark)
    {
        if (!IsActive) return;
        IsLingering = true;
        _lingerRevision = surfaceRevision;
        _lingerMark = mark;
    }

    /// <summary>效果的代理是烙進去之後才畫的：這一筆已經在裡面，再疊上去半透明的會深一倍。在 Document.SyncRoot 內。</summary>
    public bool IsInProxy(Layers.RasterLayer layer) => IsLingering && layer.FxCache.ProxyHas(_lingerMark);

    /// <summary>
    /// 筆劃烙進 <paramref name="layer"/> 了：它的群組有效果的話把筆跡留著，整組重算好之前
    /// 畫面靠它知道哪裡要改看子層（見 <see cref="MissingFrom"/>）。在 Document.SyncRoot 內、收掉緩衝之前呼叫。
    /// </summary>
    internal void KeepForGroups(Layers.RasterLayer layer)
    {
        DropCaughtUp();
        if (!EffectGroupsOf(layer).Any()) return;
        var mask = _landed.Find(kept => kept.Layer == layer).Mask;
        if (mask == null) _landed.Add((layer, mask = new MaskSurface { Recycled = true }));
        mask.Merge(Mask);
    }

    /// <summary>
    /// 這一組套過效果的那一份還少了哪些筆跡（在 Document.SyncRoot 內）。整組的效果在背景重算，追不上手：
    /// 畫面在這些地方改看子層現在的樣子，別的地方照舊看那一份。
    /// </summary>
    public IEnumerable<MaskSurface> MissingFrom(Layers.GroupLayer group)
    {
        DropCaughtUp();
        if (group.FxCache.ProxyHas(group.FxCache.Edits)) yield break; // 看的是預覽，它是照現在的內容畫的
        // 還在畫的一路都算少：每一步都重算、算好又過期，有時看這份、有時看子層的話，會調色的效果就一明一暗地閃
        if (IsActive && !IsLingering && group.Document?.FindLayer(TargetLayerId) is { } target &&
            Effects.LayerEffectRenderer.IsDescendantOf(target, group))
            yield return Mask;
        foreach (var (layer, mask) in _landed)
            if (Effects.LayerEffectRenderer.IsDescendantOf(layer, group)) yield return mask;
    }

    private void DropCaughtUp() => _landed.RemoveAll(kept =>
    {
        if (EffectGroupsOf(kept.Layer).Any(group => !group.FxCache.UpToDate)) return false;
        kept.Mask.Clear(); // 陣列還給池子
        return true;
    });

    private static IEnumerable<Layers.GroupLayer> EffectGroupsOf(Layers.LayerNode node)
    {
        for (var group = node.Parent; group != null; group = group.Parent)
            if (group.HasActiveEffects) yield return group;
    }

    /// <summary>
    /// 新的一筆要用遮罩了，上一筆卻還是餘暉：先把它畫進那份舊的效果結果再讓出來。直接收掉的話，
    /// 上一筆會從畫面上消失、等效果算完才回來。那一塊本來就等著重算，正確的內容算好就換上。
    /// 在 Document.SyncRoot 內、<see cref="Begin"/> 之前呼叫。
    /// </summary>
    public void SettleLinger(Document doc)
    {
        if (!IsLingering) return;
        if (doc.FindLayer(TargetLayerId) is Layers.RasterLayer layer && ShouldOverlay(layer))
            layer.FxCache.Patch(_lingerMark, layer.Offset, Mask, DirtyBounds, Ink.Color, Ink.Blend);
        End();
    }

    /// <summary>
    /// 這一層現在要不要把筆劃疊上去（在 Document.SyncRoot 內）。
    /// 餘暉在「效果快取已追上」或「這層又被別人改了」時過期，順手收掉。
    /// 合成器會讓好幾條執行緒同時來問；遮罩的陣列是借來的，收兩次就會同時借給兩個人。
    /// </summary>
    public bool ShouldOverlay(Layers.RasterLayer layer)
    {
        lock (_overlayGate)
        {
            if (!IsActive || TargetLayerId != layer.Id || DirtyBounds.IsEmpty) return false;
            if (!IsLingering) return true;
            if (layer.Surface.Revision != _lingerRevision || !layer.HasActiveEffects || layer.FxCache.UpToDate)
            {
                End();
                return false;
            }
            return true;
        }
    }
}
