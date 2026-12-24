using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using SkiaSharp;

namespace MinePainter.Core.Layers;

/// <summary>
/// 圖層樹節點基底。所有樹結構與屬性的變更都在 UI thread、Document.SyncRoot 鎖內進行，
/// 之後透過 Invalidate 通知合成端。
///
/// 非破壞性效果堆疊掛在這一層（不是只有點陣圖層）：群組也能套效果，
/// 作用對象是「群組合成起來的樣子」，等於整組一起吃 —— 外框、陰影會包住整組而不是每層各一份。
/// </summary>
public abstract class LayerNode
{
    public Guid Id { get; internal set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool IsVisible { get; set; } = true;
    public float Opacity { get; set; } = 1f;
    public BlendMode BlendMode { get; set; } = BlendMode.Normal;
    /// <summary>RGB channel bits excluded from blending (PSD brst).</summary>
    public int RestrictedChannels { get; set; }
    public LayerMask? Mask { get; set; }

    public GroupLayer? Parent { get; internal set; }
    public Document? Document { get; internal set; }

    /// <summary>此節點的內容邊界（文件座標，tile 粒度即可）。</summary>
    public abstract SKRectI ContentBounds { get; }

    // ---- 非破壞性效果堆疊 ----

    private IReadOnlyList<LayerEffect> _effects = [];

    /// <summary>這個節點能不能套效果堆疊（調整圖層沒有自己的像素，不行）。</summary>
    public virtual bool CanHaveEffects => true;

    /// <summary>套在這個節點上的效果（由先到後）。不可變清單：換整份參考（undo 同構）。</summary>
    public IReadOnlyList<LayerEffect> Effects => _effects;

    public bool HasEffects => _effects.Count > 0;

    public bool HasActiveEffects
    {
        get
        {
            foreach (var e in _effects) if (e.Enabled) return true;
            return false;
        }
    }

    /// <summary>效果堆疊套用後的快取（compositor / LayerEffectRenderer 專用）。</summary>
    public LayerEffectCache FxCache { get; } = new();

    /// <summary>
    /// 效果快取的座標系相對文件原點的偏移：點陣圖層是它的 Offset（快取跟著圖層走，
    /// 平移不必重算），群組則直接用文件座標。
    /// </summary>
    public virtual SKPointI EffectOffset => SKPointI.Empty;

    /// <summary>效果快取此刻是否代表這個節點的畫面。</summary>
    public bool EffectsRendered => HasActiveEffects && FxCache.Rendered;

    /// <summary>
    /// 換整份效果清單（在 Document.SyncRoot 內），整個節點重算。參數跟原本一模一樣就不重算：
    /// 拉滑桿時同一個值會來好幾次，預覽收尾時還會再設一次，每次都把算到一半的作廢就永遠算不完。
    /// </summary>
    public void SetEffects(IReadOnlyList<LayerEffect> effects)
    {
        var same = _effects.SequenceEqual(effects);
        _effects = effects;
        if (!same) InvalidateEffects();
    }

    /// <summary>
    /// 與另一個同類節點對調看得到的內容（見 <see cref="History.ContentDraft"/>）。在 Document.SyncRoot 內。
    /// 效果快取對調的是裡面那張表面，不是快取物件：背景正在算的工作認的是物件，
    /// 寫回時看到整份標髒了就會丟掉重算。
    /// </summary>
    internal virtual void SwapContent(LayerNode other)
    {
        (_effects, other._effects) = (other._effects, _effects);
        (Mask, other.Mask) = (other.Mask, Mask);
        (FxCache.Surface, other.FxCache.Surface) = (other.FxCache.Surface, FxCache.Surface);
        (FxCache.Rendered, other.FxCache.Rendered) = (other.FxCache.Rendered, FxCache.Rendered);
        FxCache.MarkAllDirty();
    }

    /// <summary>效果堆疊整份重算並重新合成。</summary>
    public void InvalidateEffects()
    {
        FxCache.MarkAllDirty();
        if (!HasActiveEffects) FxCache.Rendered = false;
        var doc = Document;
        if (doc != null) InvalidateComposite(doc.Bounds);
    }

    /// <summary>
    /// 內容變了：本節點有效果堆疊時先標髒它的效果快取（合成器會先重算效果），
    /// 再沿途標髒所有祖先群組的快取並通知合成器。
    /// </summary>
    public void Invalidate(SKRectI docRect)
    {
        if (HasActiveEffects)
        {
            var off = EffectOffset;
            FxCache.MarkDirty(new SKRectI(
                docRect.Left - off.X, docRect.Top - off.Y,
                docRect.Right - off.X, docRect.Bottom - off.Y));
        }
        InvalidateComposite(docRect);
    }

    /// <summary>
    /// 只重新合成（本節點的效果快取已是最新；效果渲染器寫回後用這個，避免自己把自己標髒）。
    /// 祖先群組若有效果堆疊，它的來源就是「這一組合成起來的樣子」—— 內容變了它也得重算。
    /// </summary>
    public void InvalidateComposite(SKRectI docRect)
    {
        for (var g = Parent; g != null; g = g.Parent)
        {
            g.Cache.MarkDirty(docRect);
            if (g.HasActiveEffects) g.FxCache.MarkDirty(docRect); // 群組效果快取＝文件座標
        }
        Document?.NotifyChanged(docRect);
    }

    /// <summary>整個節點的內容都變了（像素整片換過）：效果堆疊也要重算。</summary>
    public void InvalidateAll()
    {
        var doc = Document;
        if (doc != null) Invalidate(doc.Bounds);
    }

    /// <summary>
    /// 疊上去的方式變了（不透明度、混合模式、顯示、遮色片、換位置），自己的內容沒變：效果堆疊吃的是內容，
    /// 不必重算。用 <see cref="InvalidateAll"/> 的話，拖一下不透明度整層外框就重算一次。
    /// </summary>
    public void InvalidateAppearance()
    {
        var doc = Document;
        if (doc != null) InvalidateComposite(doc.Bounds);
    }

    internal virtual void AttachToDocument(Document? doc) => Document = doc;
}
