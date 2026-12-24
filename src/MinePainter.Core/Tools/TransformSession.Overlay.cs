using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

// 手勢中畫面直接畫的那份覆疊：開始、每一步發布、放開後交接。
public sealed partial class TransformSession
{
    /// <summary>
    /// 縮放/旋轉手勢期間 render thread 直接畫的預覽（null = 無）。
    /// 拖曳中只換 Matrix，一格 tile 都不重寫、不重合成 —— 大圖的縮放/旋轉才跟得上滑鼠。
    /// </summary>
    public sealed class GestureOverlay
    {
        /// <summary>
        /// 每一項附上它屬於哪一層（GPU 路徑要照層序把它畫在對的位置）與**它自己的矩陣**。
        ///
        /// 矩陣是逐項的，因為兩種快照的基準時間不同：像素是 session 開始時提起來的（矩陣＝
        /// 從 SourceRect 一路映射到現在），物件快照則是**這一次手勢開始時**才拍的（此刻的
        /// 樣子已經含了本 session 先前的位移／縮放）。共用同一個矩陣的話，先拖過再轉的文字
        /// 會被那段位移套第二次 —— 畫面上就是「一按下去文字瞬間跳到奇怪的位置，放開又回來」。
        /// </summary>
        public required GestureItem[] Items { get; init; }

        /// <summary>代表這一層（或這一整組）的那一項；沒有就是 null。</summary>
        public GestureItem? ItemOf(LayerNode node)
        {
            foreach (var item in Items)
                if (ReferenceEquals(item.Layer, node)) return item;
            return null;
        }

        /// <summary>群組裡（不限層數）有沒有手勢中的圖層。</summary>
        public bool IsInside(GroupLayer group)
        {
            foreach (var item in Items)
                for (var g = item.Layer.Parent; g != null; g = g.Parent)
                    if (ReferenceEquals(g, group)) return true;
            return false;
        }

        /// <summary>彎曲模式：各項的矩陣之後再套這張網格（WarpMesh.Draw）；null＝只有矩陣。</summary>
        public WarpMesh? Warp { get; init; }

        /// <summary>手勢已結束、蓋章已寫入：等合成器把 <see cref="HandoverRegion"/> 畫完才收掉（不閃）。</summary>
        public required bool HandingOver { get; init; }

        public required SKRectI HandoverRegion { get; init; }
    }

    /// <param name="Layer">圖層，或整組一起變形的群組（那就是整組套好效果的樣子，子層不必畫）。</param>
    /// <param name="Image">那一層的樣子。null＝看 <paramref name="Styled"/>。</param>
    /// <param name="Styled">套好效果的樣子，內容填滿 <paramref name="SrcBounds"/>；要在 Document.SyncRoot 內讀。</param>
    /// <param name="IsElements">物件也在裡面了：照層序畫它的人不必再畫一次。</param>
    public readonly record struct GestureItem(
        LayerNode Layer, SKImage? Image, TileSurface? Styled, SKRectI SrcBounds, SKMatrix Matrix, bool IsElements);

    private volatile GestureOverlay? _overlay;
    private bool _gestureOverlay;      // 手勢覆疊進行中
    private bool _liveOverlay;         // 覆疊由畫面端照層序頂替圖層（GPU 路徑）；false＝像素得先從圖層拿掉、覆疊畫在最上面
    private bool _handoverReady;       // 頂替中的覆疊：圖層已換成新的，等效果算好就收
    private readonly TransformElementPreviews _elementPreviews;
    private bool _overlayEverPublished;

    /// <summary>render thread 每幀讀。</summary>
    public GestureOverlay? Overlay => _overlay;

    /// <summary>
    /// 手勢覆疊進行中（縮放／旋轉拖曳中：像素已拆下來，每幀只換矩陣、文字物件每幀重算一份）。
    ///
    /// 與 <see cref="Overlay"/> 不同 —— 只有文字的圖層沒有像素，<see cref="PublishOverlay"/>
    /// 因此不會發布任何覆疊，但手勢照樣在進行中。「這一幀是不是手勢中」要問這個，
    /// 問 Overlay 會在純文字圖層上永遠答錯（畫面端的快取路徑就是這樣被漏掉的）。
    /// </summary>
    public bool GestureActive => _gestureOverlay;

    /// <summary>
    /// 縮放/旋轉手勢開始：改由 render thread 每幀以目前矩陣直接畫，手勢中一格 tile 都不寫。
    ///
    /// <paramref name="live"/>＝畫面端照層序走圖層樹（GPU 路徑），輪到這一層時畫覆疊就好，圖層本身不必動 ——
    /// 不用讓合成器與效果重算一次「少了這層」的樣子，手勢中自動備份存到的也還是完整的圖層。
    /// 否則畫面吃的是合成結果：符合覆疊條件（各層上方都沒有看得見的東西）才把像素從圖層拿掉一次，
    /// 條件不成立就維持逐步蓋章（畫面正確優先於流暢）。
    /// </summary>
    public void BeginGesturePreview(bool live = false)
    {
        if (_disposed || _gestureOverlay || _startMasks.Count > 0 || MoveTool.HasMaskInAncestry(Target.Parent)) return;
        if (_pending != null)
        {
            // 剛放開又抓起來：背景那一章不要了，覆疊與物件快照原封不動接著用，不必等它算完
            DropStamp();
            _gestureOverlay = true;
            return;
        }
        if (_handoverReady && live)
        {
            // 落地了、效果還在背景算就又抓起來：覆疊還頂著，接著用。這時還沒有新的一份可以佔
            _handoverReady = false;
            _gestureOverlay = true;
            lock (_doc.SyncRoot)
            {
                _elementPreviews.Refreeze();
                PublishOverlay(handingOver: false);
            }
            return;
        }

        if (!live)
        {
            lock (_doc.SyncRoot)
            {
                foreach (var item in _items)
                {
                    if (!Selections.FloatingSelection.CanOverlay(item.Layer)) return;
                }
            }
        }

        _gestureOverlay = true;
        _liveOverlay = live;
        _handoverReady = false;
        if (!live)
        {
            _pixelsStamped = true; // 像素被拿掉了，就算手勢回到 identity 也得還原快照
            foreach (var item in _items)
            {
                lock (_doc.SyncRoot)
                {
                    ClearPixelTiles(item.Layer);
                }
                var display = OffsetRect(item.LastStamp, OffsetDelta);
                if (!display.IsEmpty) item.Layer.Invalidate(display);
                item.LastStamp = SKRectI.Empty;
            }
        }
        lock (_doc.SyncRoot)
        {
            _elementPreviews.Capture(ShownMatrix, IsMeshMode, live);
            PublishOverlay(handingOver: false);
        }
    }

    /// <summary>
    /// 畫面上現在的樣子是哪個矩陣變出來的。彎曲模式的 <see cref="Matrix"/> 只到「還平的框」為止：
    /// 網格只是整張搬過的，補上那段位移；已經彎過的不是矩陣，回傳 null。
    /// </summary>
    private SKMatrix? ShownMatrix
    {
        get
        {
            if (_warp == null || _warpStart == null) return Matrix;
            if (_stampedWarp == null ||
                !QuadGeometry.IsIntegerTranslationOf(_stampedWarp.Points, _warpStart.Points, out var moved)) return null;
            return SKMatrix.Concat(SKMatrix.CreateTranslation(moved.X + OffsetDelta.X, moved.Y + OffsetDelta.Y), _warpBase);
        }
    }

    /// <summary>
    /// 物件快照在畫面上蓋到的範圍（原位置 ∪ 手勢矩陣映射過去的位置）——
    /// 交接時要等這塊被合成器畫好，快照才收得掉。
    /// </summary>
    private SKRectI ElementHandoverRegion()
    {
        var region = SKRectI.Empty;
        foreach (var item in _items)
        {
            if (item.ElementPreview == null) continue;
            var src = item.ElementPreviewBounds;
            var m = SKMatrix.Concat(Matrix, item.PreviewInverse);
            var mapped = SKRectI.Ceiling(m.MapRect(new SKRect(src.Left, src.Top, src.Right, src.Bottom)));
            mapped.Inflate(2, 2);
            var both = SKRectI.Union(src, mapped);
            region = region.IsEmpty ? both : SKRectI.Union(region, both);
        }
        return region;
    }

    private void PublishOverlay(bool handingOver, SKRectI elementRegion = default)
    {
        var matrix = Matrix;
        GestureItem[] items =
        [
            .. _elementPreviews.Styled.Select(s => new GestureItem(s.Node, null, s.Surface, s.Bounds,
                SKMatrix.Concat(matrix, s.Inverse), IsElements: true)),
            .. _items.Where(i => (i.Pixels ?? i.ElementPreview) != null && !_elementPreviews.IsStyled(i.Layer)).Select(Item),
        ];
        if (items.Length == 0)
        {
            _overlay = null;
            return;
        }

        var region = elementRegion;
        if (handingOver)
        {
            foreach (var item in _items)
            {
                var display = OffsetRect(item.LastStamp, OffsetDelta);
                if (display.IsEmpty) continue;
                region = region.IsEmpty ? display : SKRectI.Union(region, display);
            }
        }

        _overlayEverPublished = true;
        _overlay = new GestureOverlay
        {
            Items = items,
            Warp = _warp,
            HandingOver = handingOver,
            HandoverRegion = region,
        };

        // 只有文字的圖層沒有像素，代表它的是手勢開始時拍的那張物件快照（見 TransformElementPreviews）
        GestureItem Item(TransformItem i) => i.Pixels is { } pixels
            ? new GestureItem(i.Layer, pixels, null, i.SrcBounds, PixelMatrixOf(i), IsElements: false)
            : new GestureItem(i.Layer, i.ElementPreview, null, i.ElementPreviewBounds,
                SKMatrix.Concat(matrix, i.PreviewInverse), IsElements: true);
    }

    /// <summary>
    /// 放開之後的樣子已經換進圖層，覆疊只是頂到它的效果算好：畫面有預覽可看的話就不必再看覆疊。在 Document.SyncRoot 內讀。
    /// </summary>
    public bool HasLanded => _handoverReady;

    /// <summary>UI thread 每幀：合成器把蓋章區域畫完了，就收掉手勢覆疊的殘影。</summary>
    internal void CollectOverlay(Compositor compositor, bool liveRendering = false)
    {
        if (_overlay is not { } state || !(_handoverReady || state.HandingOver)) return;
        // 效果快取還不是最新的就先別交還：合成結果裡的效果還在舊位置（或還沒套上），
        // 這時收掉覆疊，畫面會閃一下（見 LayerEffectCache.UpToDate）。群組的效果包住整組，一樣要等
        if (NodesWithEffects().Any(n => !n.FxCache.UpToDate)) return;

        // GPU 路徑不看合成結果，圖層自己畫得出來就可以收（見 SessionOverlays.CompositeCaughtUp）
        if (_handoverReady || liveRendering || state.HandoverRegion.IsEmpty ||
            compositor.IsRegionClean(state.HandoverRegion))
        {
            _overlay = null;
            _handoverReady = false;
            _elementPreviews.Release(_overlayEverPublished ? compositor : null, keepStyled: _warp != null);
        }
    }

    /// <summary>變形中的各層與它們的祖先裡，套了效果的那些（群組的效果包住整組，內容一動它也得重算）。</summary>
    private IEnumerable<LayerNode> NodesWithEffects()
    {
        foreach (var item in _items)
            for (LayerNode? node = item.Layer; node != null; node = node.Parent)
                if (node.HasActiveEffects) yield return node;
    }
}
