using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Layers;

/// <summary>
/// 一般圖層（paint.net 式的單一圖層概念）：同時持有
/// 　• 點陣像素（稀疏 tile 儲存 + 整層平移偏移）
/// 　• 物件（文字等，永遠可再編輯，渲染於該層像素之上）
///
/// 物件屬於它所在的圖層 —— 只有該圖層為作用中圖層時才選得到、編輯得到。
/// 物件修改一律透過 Add/Remove/Replace（在 Document.SyncRoot 內），以配合 undo。
/// </summary>
public sealed class RasterLayer : LayerNode, IDisposable
{
    private List<VectorElement> _elements = new();

    /// <summary>
    /// 圖層名稱。有文字的圖層永遠是上面的字（使用者 2027-01-01 明示）：當場從文字算出來而不是另外存一份，
    /// 改字、復原、開舊檔、匯入 .psd 都不會對不上。設定的名稱照樣記著，文字不在了才看得到。
    /// </summary>
    public override string Name
    {
        get
        {
            foreach (var element in _elements)
                if (element is TextElement text) return History.VectorCommands.TextLayerNameFor(text.Text);
            return base.Name;
        }
        set => base.Name = value;
    }
    private Guid? _hiddenElementId;

    public TileSurface Surface { get; private set; }

    /// <summary>像素座標的身分：縮放、旋轉過就換一個（undo 換回來），以前拍的快照才知道位置還對不對得上。</summary>
    internal object PixelFrame { get; set; } = new();

    /// <summary>整批換掉像素，舊的那片釋放。</summary>
    internal void ReplaceSurface(TileSurface surface)
    {
        Surface.Dispose();
        Surface = surface;
        FxCache.MarkAllDirty();
        SetPixelSource(null); // 換掉整片像素＝原始那份對不上了
    }

    internal override void SwapContent(LayerNode other)
    {
        base.SwapContent(other);
        var raster = (RasterLayer)other;
        (Surface, raster.Surface) = (raster.Surface, Surface);
        (_pixelSource, raster._pixelSource) = (raster._pixelSource, _pixelSource);
        (Offset, raster.Offset) = (raster.Offset, Offset);
        (_elements, raster._elements) = (raster._elements, _elements);
        ElementCache.MarkAllDirty();
    }

    private LayerPixelSource? _pixelSource;

    /// <summary>
    /// 這層像素的「原始高清來源」；null＝沒有（就是一般圖層）。見 <see cref="LayerPixelSource"/>。
    /// 讀的人要用 <see cref="ValidPixelSource"/>，它會順便檢查有沒有被別的編輯改過。
    /// </summary>
    public LayerPixelSource? PixelSource => _pixelSource;

    /// <summary>
    /// 還有效的原始高清來源：像素從那次變形之後沒被別的編輯改過才算數。
    /// 失效的那份只從圖層拿下來、**不釋放**：undo 步驟（<see cref="History.PixelSourceSwapEntry"/>）
    /// 可能還握著同一份，redo 會把它掛回來 —— 在這裡釋放的話，掛回來的是一張已釋放的 SKImage，
    /// 下一次 Delete／存檔／匯出就是 AccessViolation（2026-11-16 兩次閃退）。沒人握著的交給 GC 收。
    /// </summary>
    public LayerPixelSource? ValidPixelSource
    {
        get
        {
            if (_pixelSource is not { } src) return null;
            if (src.Revision == Surface.Revision) return src;
            _pixelSource = null;
            return null;
        }
    }

    /// <summary>把原始高清來源從圖層拿走但不釋放（undo 要留著它、或要把它接到別的表面上時用）。</summary>
    internal LayerPixelSource? TakePixelSource()
    {
        var source = _pixelSource;
        _pixelSource = null;
        return source;
    }

    /// <summary>
    /// 換掉（或清掉）原始高清來源。舊的**不在這裡釋放**：同一張原圖常被好幾份來源共用
    /// （變形續接、<see cref="LayerPixelSource.Rebased"/>），undo 步驟也握著舊的等著放回來，
    /// 這裡釋放就是把別人還要用的圖弄死（見 <see cref="ValidPixelSource"/>）。沒人握著的交給 GC。
    /// </summary>
    public void SetPixelSource(LayerPixelSource? source) => _pixelSource = source;

    // ---- 非破壞性效果堆疊（清單／快取在 LayerNode，群組也有一份）----

    /// <summary>效果快取跟著圖層座標走，平移整層不必重算（見 LayerNode.EffectOffset）。</summary>
    public override SKPointI EffectOffset => Offset;

    /// <summary>合成時該拿哪份像素：有作用中的效果且已算過 → 效果快取；否則基底。</summary>
    public TileSurface DisplaySurface => EffectsRendered ? FxCache.Surface : Surface;

    /// <summary>
    /// 畫面上這層佔的範圍（doc 座標，tile 粒度）：內容 ∪ 效果快取（外框／陰影會超出內容）。
    /// 失效與覆疊交接用；使用者看得到的框仍用 ExactContentBounds／FrameBounds。
    /// </summary>
    public SKRectI DisplayContentBounds
    {
        get
        {
            var bounds = ContentBounds;
            if (!EffectsRendered) return bounds;
            var fx = FxCache.Surface.ContentBounds;
            if (fx.IsEmpty) return bounds;
            fx = new SKRectI(fx.Left + Offset.X, fx.Top + Offset.Y, fx.Right + Offset.X, fx.Bottom + Offset.Y);
            return bounds.IsEmpty ? fx : SKRectI.Union(bounds, fx);
        }
    }

    /// <summary>圖層內容相對文件原點的偏移。</summary>
    public SKPointI Offset { get; set; }

    /// <summary>此圖層上的物件（由下而上）。</summary>
    public IReadOnlyList<VectorElement> Elements => _elements;

    public bool HasElements => _elements.Count > 0;

    /// <summary>
    /// 文字圖層：持有文字物件的圖層。規則（使用者 2026-09-02 明示）：文字一定自己一層，
    /// 不能在上面直接繪製（要畫請先「圖層文字平面化」）；外框／陰影／光暈用圖層效果堆疊做。
    /// </summary>
    public bool IsTextLayer => _elements.Count > 0;

    /// <summary>
    /// 文字圖層不變式：有物件的圖層不能同時有像素（反之亦然）。
    /// 所有會把像素寫進圖層或把物件放進圖層的入口都得維持這條；
    /// 測試以此驗證整份文件（<see cref="Documents.Document.FindMixedLayer"/>）。
    /// </summary>
    public bool ViolatesTextLayerInvariant => _elements.Count > 0 && !Surface.ExactContentBounds().IsEmpty;

    /// <summary>物件層的 tile 快取（compositor 專用）。</summary>
    internal GroupCache ElementCache { get; } = new();

    /// <summary>
    /// 暫時不渲染的物件（畫布內編輯 overlay 顯示期間避免重影）。
    /// 在 Document.SyncRoot 內設定。
    /// </summary>
    public Guid? HiddenElementId
    {
        get => _hiddenElementId;
        set
        {
            if (_hiddenElementId == value) return;
            var affected = SKRectI.Empty;
            foreach (var id in new[] { _hiddenElementId, value })
            {
                if (id is { } g && FindElement(g) is { } el)
                    affected = affected.IsEmpty ? el.Bounds : SKRectI.Union(affected, el.Bounds);
            }
            _hiddenElementId = value;
            if (affected.IsEmpty) return;
            // 藏起來的那一刻就把快取裡那一份抹掉（不然拖曳中畫面上會有兩份，見 ClearCacheRegionLocked）
            if (value != null && HasActiveEffects)
                MinePainter.Core.Effects.LayerEffectRenderer.ClearCacheRegionLocked(this, affected);
            InvalidateElement(affected);
        }
    }

    private bool _elementsHidden;

    /// <summary>
    /// 整層的物件暫時都不渲染（含效果堆疊的來源）——手勢期間物件由一張快照代表時用。
    ///
    /// 與 <see cref="HiddenElementId"/> 同一個用途，差別只在「一個」與「整層」：
    /// 變形手勢一次動的是整層的物件，逐個藏沒有意義。在 Document.SyncRoot 內設定。
    /// </summary>
    public bool ElementsHidden
    {
        get => _elementsHidden;
        set
        {
            if (_elementsHidden == value) return;
            _elementsHidden = value;
            var affected = SKRectI.Empty;
            foreach (var el in _elements)
            {
                var b = el.Bounds;
                if (b.IsEmpty) continue;
                affected = affected.IsEmpty ? b : SKRectI.Union(affected, b);
            }
            if (affected.IsEmpty) return;
            if (value && HasActiveEffects)
                MinePainter.Core.Effects.LayerEffectRenderer.ClearCacheRegionLocked(this, affected);
            InvalidateElement(affected);
        }
    }

    /// <summary>這個物件現在該不該畫（整層藏起來、或單獨被藏起來就不畫）。</summary>
    public bool IsElementHidden(Guid id) => _elementsHidden || _hiddenElementId == id;

    public RasterLayer(TilePool? pool = null) => Surface = new TileSurface(pool);

    public override SKRectI ContentBounds
    {
        get
        {
            var bounds = Surface.ContentBounds;
            if (!bounds.IsEmpty)
            {
                bounds = new SKRectI(
                    bounds.Left + Offset.X, bounds.Top + Offset.Y,
                    bounds.Right + Offset.X, bounds.Bottom + Offset.Y);
            }

            foreach (var el in _elements)
            {
                var b = el.Bounds;
                if (b.IsEmpty) continue;
                bounds = bounds.IsEmpty ? b : SKRectI.Union(bounds, b);
            }
            return bounds;
        }
    }

    // ---- 物件 ----

    public VectorElement? FindElement(Guid id) => _elements.FirstOrDefault(e => e.Id == id);

    /// <summary>由上而下命中測試（回傳最上層命中的物件）。</summary>
    public VectorElement? HitTest(SKPoint p)
    {
        for (var i = _elements.Count - 1; i >= 0; i--)
            if (_elements[i].HitTest(p)) return _elements[i];
        return null;
    }

    public void AddElement(VectorElement element)
    {
        _elements.Add(element);
        InvalidateElement(element.Bounds);
    }

    public void RemoveElement(Guid id)
    {
        var index = _elements.FindIndex(e => e.Id == id);
        if (index < 0) return;
        var bounds = _elements[index].Bounds;
        _elements.RemoveAt(index);
        InvalidateElement(bounds);
    }

    /// <summary>以同 Id 的新實例替換（不可變編輯模型的核心操作）。</summary>
    public void ReplaceElement(VectorElement replacement) => Replace(replacement, effectsUnchanged: false);

    /// <summary>
    /// 整層搬到 <paramref name="offset"/>；<paramref name="elements"/>＝跟著走同一段整數位移、已經搬好的物件（空的＝物件留在原地）。
    /// 在圖層座標裡誰都沒動，效果快取照樣能用。當成內容變了來重算的話，4K 上一個帶外光暈的文字圖層一次要 56 ms，
    /// 拖曳時一路卡到底，復原時畫面會先糊一下。在 Document.SyncRoot 內呼叫。
    /// </summary>
    /// <param name="recomposite">搬過的地方（含效果外擴）順便通知重新合成；false＝由呼叫端通知。</param>
    internal void MoveTo(SKPointI offset, IReadOnlyCollection<VectorElement> elements, bool recomposite = false)
    {
        var before = recomposite ? DisplayContentBounds : SKRectI.Empty;
        var from = Offset;
        Offset = offset;
        if (elements.Count > 0)
        {
            foreach (var element in elements)
                if (FindElement(element.Id) != null) Replace(element, effectsUnchanged: true);
            FxCache.FollowOffset(offset.X - from.X, offset.Y - from.Y);
        }
        if (recomposite && LayerEffectCache.Union(before, DisplayContentBounds) is { IsEmpty: false } moved) InvalidateComposite(moved);
    }

    private void Replace(VectorElement replacement, bool effectsUnchanged)
    {
        var index = _elements.FindIndex(e => e.Id == replacement.Id);
        if (index < 0) throw new InvalidOperationException("找不到要替換的物件。");
        var oldBounds = _elements[index].Bounds;
        _elements[index] = replacement;
        InvalidateElement(
            oldBounds.IsEmpty ? replacement.Bounds : SKRectI.Union(oldBounds, replacement.Bounds),
            effectsUnchanged);
    }

    private void InvalidateElement(SKRectI bounds, bool effectsUnchanged = false)
    {
        if (bounds.IsEmpty) return;
        ElementCache.MarkDirty(bounds);
        if (effectsUnchanged) InvalidateComposite(bounds);
        else Invalidate(bounds);
    }

    internal override void AttachToDocument(Document? doc)
    {
        base.AttachToDocument(doc);
        ElementCache.Release(); // 離開文件的圖層可能在歷史裡待很久，重算得回來的東西不必留
    }

    public void Dispose()
    {
        Surface.Dispose();
        ElementCache.Dispose();
        FxCache.Dispose();
        _pixelSource?.Dispose();
        _pixelSource = null;
    }
}
