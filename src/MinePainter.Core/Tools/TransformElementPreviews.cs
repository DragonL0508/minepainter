using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 手勢期間代替原件的快照：負責擷取、隱藏原件、還原及延後退役。兩種 ——
/// 套好效果的整層、整組（<see cref="Styled"/>）直接佔住效果快取的 tile，照層序走圖層樹的畫面才會用；
/// 沒有像素的圖層，把物件現畫成一張圖（<see cref="TransformItem.ElementPreview"/>）。
/// </summary>
internal sealed class TransformElementPreviews(Document doc, List<TransformItem> items)
{
    private readonly Document _doc = doc;
    private readonly List<TransformItem> _items = items;
    private readonly Dictionary<LayerNode, StyledPreview> _styled = [];
    private bool _frozen;
    private SKMatrix? _inverse; // 見 StyledPreview.Inverse；null＝現在不能佔新的

    /// <summary>一層或一整組套好效果的樣子。</summary>
    /// <param name="Bounds">它在文件裡的範圍。</param>
    /// <param name="Inverse">佔住那一刻的手勢矩陣反過來：已經含在裡面的那段位移、縮放，畫的時候要扣掉。</param>
    /// <param name="Effects">當時的效果清單。</param>
    internal sealed record StyledPreview(LayerNode Node, TileSurface Surface, SKRectI Bounds, SKMatrix Inverse,
        IReadOnlyList<LayerEffect> Effects);

    internal IReadOnlyCollection<StyledPreview> Styled => _styled.Values;

    /// <summary>手勢中由快照代表的那幾層：不動原件，動一下就整串圖層效果重算一次。</summary>
    internal bool StandsFor(TransformItem item) => _frozen && (item.ElementPreview != null || IsStyled(item.Layer));

    /// <summary>這一層或包著它的群組，有套好效果的快照。</summary>
    internal bool IsStyled(LayerNode? node)
    {
        for (; node != null; node = node.Parent)
            if (_styled.ContainsKey(node)) return true;
        return false;
    }

    /// <summary>
    /// 手勢開始時把每一層拍成快照，手勢期間只變換快照。
    ///
    /// 文字的外框／陰影／光暈是**圖層效果堆疊**（不是文字物件自己的參數），而效果是 CPU 逐像素
    /// 算出來的：4K 文件上一個帶外光暈的字，整串算一次實測 120 ms（外框 37 ms、沒效果 0 ms）。
    /// 手勢中每動一下就 ReplaceElement 一次 ＝ 每幀重算一次整串效果，畫面當然跟不上；而且重算
    /// 是背景逐格寫回的，畫面上還會出現「一部分新角度、一部分舊角度」的撕裂。
    /// 使用者回報「移動工具轉文字會卡、文字工具不會」就是這個 —— 文字工具走的正是快照那條路
    /// （<see cref="EditorSession.BeginElementOverlayLocked"/>），這裡把同一套補給變形手勢。
    ///
    /// 拍完之後手勢期間不再動原件（<see cref="StandsFor"/>），放開時由蓋章／還原原件時一次落地。
    /// 物件拍不成（範圍太大…）就都放棄，照舊每幀重算 —— 慢，但不會畫錯。
    /// 在 Document.SyncRoot 內呼叫，而且要在同一把鎖裡發布新的覆疊。
    /// </summary>
    /// <param name="shown">畫面上現在的樣子是哪個手勢矩陣變出來的；null＝已經彎過，不是矩陣，換算不回去。</param>
    /// <param name="live">
    /// 畫面端照層序拿快照頂替那一層：不必把原件藏起來，藏了反而要把整串效果重算成「沒有字」的樣子，放開再算回來。
    /// 否則要藏，合成結果裡才不會有兩份。
    /// </param>
    internal void Capture(SKMatrix? shown, bool isMeshMode, bool live)
    {
        _frozen = true;
        _inverse = shown is { } matrix && matrix.TryInvert(out var inverse) ? inverse : null;
        foreach (var item in _items) item.ElementPreview = null; // 重設過才會還在：畫面手上可能還有，不能當場釋放
        // 彎過的接著用還平的時候佔住的那一份，不然一次比一次糊；中間換過效果就不能用了
        DropStyled(styled => _inverse != null || !styled.Effects.SequenceEqual(styled.Node.Effects));
        if (live) ShareStyled(late: false);

        // 網格／四角模式的位移是套在網格上的，物件走的是另一條路（TransformedElement），
        // 沒有套好效果的快照就不接手 —— 照舊每幀重算，慢但不會畫錯。
        if (isMeshMode || _inverse is not { } current) return;
        var plain = _items.Where(i => i.Pixels == null && i.Layer.HasElements && !IsStyled(i.Layer)).ToList();
        foreach (var item in plain)
        {
            if (TryCaptureElementPreview(item, live)) continue;
            foreach (var captured in plain) DropElementPreview(captured, null); // 免得半快照半即時
            return;
        }
        foreach (var item in plain)
        {
            item.PreviewInverse = current;
            item.Layer.ElementsHidden = item.ElementsWereHidden = !live;
        }
    }

    /// <summary>手勢開始時效果還在算的，算好了就補上（等它算完才開始的話，按下去會先頓一下）。</summary>
    internal void CatchUp()
    {
        if (_inverse == null || !_items.Exists(IsMissing)) return;
        lock (_doc.SyncRoot) ShareStyled(late: true);

        // 最外面那層效果包住整個畫面：有它就夠了
        bool IsMissing(TransformItem item)
        {
            LayerNode? outer = NeedsStyled(item) ? item.Layer : null;
            for (var group = item.Layer.Parent; group != null; group = group.Parent)
                if (group.HasActiveEffects) outer = group;
            return outer != null && !_styled.ContainsKey(outer);
        }
    }

    /// <summary>
    /// 只調過色的像素圖層不必佔：原圖補上調色就是它的樣子（畫面端補的）。佔住的那份只有現在這麼大，
    /// 縮小過的一拉大就糊掉，白白用不到清楚的原圖。
    /// </summary>
    private static bool NeedsStyled(TransformItem item) => item.Layer.Effects.Any(e => e.Enabled &&
        (item.Pixels == null || e is not { Mask: null, Effect: AdjustmentEffect { Adjustment.RequiresPixelPath: false } }));

    /// <summary>
    /// 它自己的效果只算到畫布邊，伸出去的那一截沒有。整組的樣子是拿它疊出來的，一樣缺那一塊，縮小、轉進來就露餡。
    /// </summary>
    private static bool IsCut(TransformItem item) =>
        item.Layer is { EffectsRendered: true, FxCache: { LastClipped: true } cache } && !cache.LastRegion.Contains(ContentOf(item));

    /// <summary>這一層的內容在圖層座標的範圍。像素級的，不像 tile 粒度的那種會多出一圈。</summary>
    private static SKRectI ContentOf(TransformItem item)
    {
        var pixels = item.LastStamp;
        pixels.Offset(-item.BaseOffset.X, -item.BaseOffset.Y);
        var elements = ElementBounds(item.Layer);
        elements.Offset(-item.Layer.Offset.X, -item.Layer.Offset.Y);
        return LayerEffectCache.Union(pixels, elements);
    }

    /// <summary>佔住套好效果的整層、整組，不必等也不必複製。</summary>
    /// <param name="late">手勢已經走了幾步：這中間改過物件的（沒有快照代表它），不是開始時的樣子了。</param>
    private void ShareStyled(bool late)
    {
        if (_inverse is not { } inverse) return;
        var same = _items.Where(i => !late || i.StartElements.Length == 0 || StandsFor(i)).ToList();
        foreach (var item in same)
        {
            var layer = item.Layer;
            if (NeedsStyled(item) && !_styled.ContainsKey(layer))
                Keep(layer, layer.FxCache.Share(ContentOf(item), LayerEffectRenderer.TotalMargin(layer)), layer.EffectOffset);
        }
        if (same.Count < _items.Count) return;
        foreach (var group in GroupMotion.Whole([.. _items.Select(i => i.Layer)]))
            if (!_styled.ContainsKey(group) && !_items.Exists(i => IsCut(i) && LayerEffectRenderer.IsDescendantOf(i.Layer, group)))
                Keep(group, group.FxCache.Share(SKRectI.Empty), group.FxCache.Shift);

        void Keep(LayerNode node, TileSurface? surface, SKPointI at)
        {
            if (surface == null) return;
            var bounds = surface.ContentBounds;
            bounds.Offset(at);
            _styled[node] = new StyledPreview(node, surface, bounds, inverse, node.Effects);
        }
    }

    private bool TryCaptureElementPreview(TransformItem item, bool live)
    {
        var layer = item.Layer;
        // 快照要是最新的：效果還在背景算的話先等它（與 EditorSession.BeginLayerDrag 同一套判斷）。
        // 照層序走的不等，算好了再補（見 CatchUp），這裡只先調好顏色。算好了卻沒佔住的，是有一截伸出畫布沒算到的：
        // 照樣拿它，少那一截總比手一動外框、傾斜全不見好
        var withEffects = layer.HasActiveEffects && (!live || layer.FxCache.IsRight);
        if (withEffects && (layer.FxCache.HasPending || !layer.EffectsRendered))
            LayerEffectRenderer.RenderLayerNow(_doc, layer);
        withEffects &= layer.EffectsRendered;

        var region = withEffects ? layer.DisplayContentBounds : ElementBounds(layer);
        if (region.Width <= 0 || region.Height <= 0) return false;
        if (region.Width > 16384 || region.Height > 16384) return false;

        var info = new SKImageInfo(region.Width, region.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface == null) return false;
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-region.Left, -region.Top);
        if (withEffects) Selections.FloatingSelection.DrawSurface(layer.DisplaySurface, layer.EffectOffset, canvas, region);
        else
        {
            using var colors = LayerColors.FilterOf(layer.Effects);
            using var paint = new SKPaint { ColorFilter = colors };
            canvas.SaveLayer(paint);
            foreach (var el in layer.Elements) el.Render(canvas);
            canvas.Restore();
        }
        canvas.Flush();

        item.ElementPreview = surface.Snapshot();
        item.ElementPreviewBounds = region;
        return true;
    }

    /// <summary>整層物件的 doc 外框（含效果外擴的保守範圍）。</summary>
    private static SKRectI ElementBounds(RasterLayer layer)
    {
        var bounds = SKRectI.Empty;
        foreach (var el in layer.Elements) bounds = LayerEffectCache.Union(bounds, el.Bounds);
        return bounds;
    }

    /// <summary>
    /// 把原件放回來（手勢一結束就做，快照本身還留著頂到合成器追上）。
    ///
    /// 順序很重要：交接是「等合成器把那塊畫好才收快照」，而合成器要畫得對，原件就得先解除隱藏
    /// —— 反過來的話，合成器畫出來的是「沒有文字」的那份，收掉快照的瞬間文字會閃不見。
    /// </summary>
    internal void Unfreeze()
    {
        _frozen = false;
        _inverse = null;
        lock (_doc.SyncRoot)
        {
            foreach (var item in _items)
            {
                if (item.ElementsWereHidden) item.Layer.ElementsHidden = false;
                item.ElementsWereHidden = false;
            }
        }
    }

    /// <summary>放開過的快照還頂在畫面上就又抓起來：接著由它代表原件。在 Document.SyncRoot 內呼叫，理由同 <see cref="Capture"/>。</summary>
    internal void Refreeze()
    {
        _frozen = true;
        DropStyled(styled => !styled.Effects.SequenceEqual(styled.Node.Effects));
    }

    /// <summary>收掉快照（畫面已追上，或 session 結束）。</summary>
    /// <param name="compositor">覆疊發布過的話 render thread 可能還在畫那些影像，交給退役佇列延後釋放；null＝沒人看過。</param>
    /// <param name="keepStyled">彎曲模式下一次手勢還要用（見 <see cref="Capture"/>）。</param>
    internal void Release(Compositor? compositor, bool keepStyled = false)
    {
        Unfreeze();
        if (!keepStyled) DropStyled(_ => true);
        foreach (var item in _items) DropElementPreview(item, compositor);
    }

    private void DropStyled(Func<StyledPreview, bool> match)
    {
        lock (_doc.SyncRoot) // 畫面在鎖裡挑貼圖，不能在它看到一半時放掉
        {
            foreach (var styled in _styled.Values.Where(match).ToList())
            {
                _styled.Remove(styled.Node);
                styled.Surface.Dispose();
            }
        }
    }

    private static void DropElementPreview(TransformItem item, Compositor? compositor)
    {
        if (item.ElementPreview is not { } image) return;
        item.ElementPreview = null;
        if (compositor != null) compositor.Retire(image);
        else image.Dispose();
    }
}
