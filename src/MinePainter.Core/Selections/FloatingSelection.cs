using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Selections;

/// <summary>
/// 浮動選取內容：從某圖層「提起」的一塊像素，可自由移動與縮放，
/// 直到提交（切換工具／取消選取／換圖層）才烙回該圖層。
///
/// 提起的瞬間原處像素就被清掉，所以拖曳時看得到底下的圖層 —— paint.net 的行為。
/// 生命週期由 EditorSession 管理；只在 UI thread 操作。
/// </summary>
public sealed class FloatingSelection : IDisposable
{
    /// <summary>提起來源的圖層（物件屬於圖層，浮動內容也是）。</summary>
    public Guid LayerId { get; }

    /// <summary>提起的像素（左上角對齊 SourceBounds）。</summary>
    public SKImage Pixels { get; }

    /// <summary><see cref="Pixels"/> 背後那塊不可變的像素；別人要留著用就從它再開一張影像（見 <see cref="SharedPixels"/>）。</summary>
    private SKBitmap? _bitmap;

    /// <summary>
    /// 像素本身的尺寸（續接時與 SourceBounds 不同）。建構時快取：render/合成執行緒可能在
    /// 本物件已釋放後還走到 DrawInto —— 讀已釋放的 SKImage 屬性會直接 AV，
    /// 傳給 DrawImage 則被 Skia 靜默略過（原本就是這樣活下來的）。
    /// </summary>
    public SKSizeI PixelSize { get; }

    /// <summary>原始位置（doc 座標）。</summary>
    public SKRectI SourceBounds { get; }

    /// <summary>目前的目標矩形（doc 座標）；移動與縮放都改這個。</summary>
    public SKRect TargetRect { get; set; }

    /// <summary>提起前的圖層快照，供提交時產生單一 undo 步驟。</summary>
    internal TileSnapshot BeforeSnapshot { get; }

    /// <summary>提起時的選取範圍（提交時要還原回去，也是選取框跟著走的基準）。</summary>
    public SelectionMask SourceSelection { get; }

    /// <summary>
    /// 貼上的內容（來自剪貼簿）而非從圖層提起：原處沒有被挖走像素，
    /// 沒移動過也要落地（Lift 的「沒動過＝取消」捷徑不適用），取消＝直接丟棄。
    /// </summary>
    public bool IsPasted { get; private init; }

    /// <summary>
    /// 整個圖層內容的提起（拖圖層內容框的角，GIMP「縮放圖層」的對應）：
    /// 來源不是使用者建立的選取，落地／取消時都不得把矩形遮罩留成 session 的選取。
    /// </summary>
    public bool IsWholeContent { get; private init; }

    /// <summary>
    /// Alt 拖曳複製出來的：與貼上一樣「原處沒有被挖走像素」（<see cref="IsPasted"/> 同時為 true），
    /// 只是歷史標籤不同。
    /// </summary>
    public bool IsCopy { get; private init; }

    /// <summary>
    /// 提起之前圖層留著的原始高清來源。取消、或落地後復原，像素都會回到原樣，它也得跟著回來 ——
    /// 以前只是框選一塊點一下再按 Esc，來源就沒了，之後放大或輸出原始解析度都是糊的。貼上不動圖層，不必記。
    /// </summary>
    internal LayerPixelSource? SourceBefore { get; private init; }

    /// <summary>
    /// 快速模式貼上：<see cref="Pixels"/> 是縮到代理比例的那份，這裡是剪貼簿的原始高清像素
    /// （左上角同樣對齊 SourceBounds、整張填滿 SourceBounds）。落地時留成圖層的原始高清來源。
    /// 擁有權在本物件；null＝沒有。
    /// </summary>
    public SKImage? HiResPixels { get; private init; }

    /// <summary>提交時的 history 標籤。</summary>
    public string CommitLabel =>
        IsCopy ? "複製選取內容" : IsPasted ? "貼上" : IsWholeContent ? "縮放圖層內容" : "移動選取內容";

    private bool _disposed;
    private bool _pixelsDetached;

    /// <param name="pixels">不可變的點陣圖（<see cref="SharedPixels"/>），擁有權在本物件。</param>
    private FloatingSelection(Guid layerId, SKBitmap pixels, SKRectI sourceBounds,
        TileSnapshot before, SelectionMask sourceSelection)
    {
        LayerId = layerId;
        _bitmap = pixels;
        Pixels = SKImage.FromBitmap(pixels);
        PixelSize = new SKSizeI(pixels.Width, pixels.Height);
        SourceBounds = sourceBounds;
        TargetRect = new SKRect(sourceBounds.Left, sourceBounds.Top, sourceBounds.Right, sourceBounds.Bottom);
        BeforeSnapshot = before;
        SourceSelection = sourceSelection;
    }

    /// <summary>
    /// SourceBounds → TargetRect 的變換，選取框與像素共用。拖曳期間螞蟻線就是 <see cref="SourceSelection"/> 套上它，
    /// 遮罩不重算 —— 多次縮放才不會越來越糊，也不吃效能。
    /// </summary>
    public SKMatrix TransformMatrix
    {
        get
        {
            if (SourceBounds.Width <= 0 || SourceBounds.Height <= 0) return SKMatrix.Identity;
            var sx = TargetRect.Width / SourceBounds.Width;
            var sy = TargetRect.Height / SourceBounds.Height;
            return SKMatrix.CreateScaleTranslation(sx, sy,
                TargetRect.Left - SourceBounds.Left * sx,
                TargetRect.Top - SourceBounds.Top * sy);
        }
    }

    /// <summary>
    /// 取出圖層在選取範圍內的樣子（原圖層不動）。無內容時回傳 null。
    /// Alt 拖曳複製與 <see cref="Lift"/> 共用這段。須在 Document.SyncRoot 內呼叫。
    /// </summary>
    public static SKBitmap? RenderSelected(RasterLayer layer, SelectionMask selection)
    {
        var docBounds = selection.Bounds;
        if (docBounds.Width <= 0 || docBounds.Height <= 0) return null;
        return MaskedCopy.Render(layer.Surface, layer.Offset, docBounds, selection.Mask, locked: true);
    }

    /// <summary>
    /// Alt 拖曳：把已經取好的一份複製像素包成浮動內容，掛在新圖層上。
    /// 原圖層沒有被挖洞，所以行為與貼上一致（沒動過也要落地、取消＝丟掉）。
    /// </summary>
    public static FloatingSelection CreateCopy(RasterLayer layer, SKBitmap pixels,
        SKRectI bounds, SelectionMask selection) =>
        new(layer.Id, pixels, bounds, layer.Surface.Snapshot(), selection) { IsPasted = true, IsCopy = true };

    /// <summary>
    /// 從圖層提起選取範圍內的像素（原處清空）。無內容時回傳 null。
    /// 須在 Document.SyncRoot 內呼叫。
    /// <paramref name="wholeContent"/>：這是「整個圖層內容」的提起而非選取（見 <see cref="IsWholeContent"/>）。
    /// </summary>
    public static FloatingSelection? Lift(RasterLayer layer, SelectionMask selection, bool wholeContent = false,
        SKBitmap? originalPixels = null)
    {
        var docBounds = selection.Bounds;
        if (docBounds.Width <= 0 || docBounds.Height <= 0) return null;

        // 續接：呼叫端手上有「落地前的原始像素」（上一輪縮放落地、中間沒動別的）——
        // 洞照挖、框照選取範圍，只有像素換成原始那份（DrawInto 是整張圖填進 TargetRect，
        // 尺寸不必與 SourceBounds 相同），之後怎麼縮放都從原始重取樣。
        var lifted = originalPixels ?? RenderSelected(layer, selection);
        if (lifted == null) return null;

        // 從原圖層挖掉這塊（DstOut）
        var source = layer.ValidPixelSource; // 挖完就對不上了，先記下來
        var before = layer.Surface.Snapshot();
        // 只挖 docBounds 內：那就是上面取出來的範圍，挖多了等於弄丟像素
        MaskPainter.Paint(layer, selection.Mask, docBounds, SKColors.White, SKBlendMode.DstOut);

        return new FloatingSelection(layer.Id, lifted, docBounds, before, selection)
        {
            IsWholeContent = wholeContent,
            SourceBefore = source,
        };
    }

    /// <summary>
    /// 把外部影像（剪貼簿）包成浮動內容：不動圖層像素，快照只是提交時算 undo 的基準。
    /// 接手 <paramref name="pixels"/> 的擁有權。須在 Document.SyncRoot 內呼叫。
    /// </summary>
    public static FloatingSelection CreatePasted(RasterLayer layer, SKBitmap pixels,
        SKRectI bounds, SelectionMask selection, SKImage? hiResPixels = null) =>
        new(layer.Id, pixels, bounds, layer.Surface.Snapshot(), selection) { IsPasted = true, HiResPixels = hiResPixels };

    /// <summary>交出原始高清像素的擁有權（落地時掛到圖層上）。</summary>
    internal SKImage? DetachHiResPixels()
    {
        var pixels = HiResPixels;
        _hiResDetached = true;
        return pixels;
    }

    private bool _hiResDetached;

    /// <summary>目前尺寸與像素本身的尺寸不同（要重取樣）。續接時像素是原始那份，所以比的是像素而非 SourceBounds。</summary>
    public bool IsScaled
    {
        get
        {
            var rect = TargetRect;
            return rect.Width != PixelSize.Width || rect.Height != PixelSize.Height;
        }
    }

    /// <summary>
    /// 把浮動內容以目前 TargetRect 畫到 canvas。須在 SyncRoot 內呼叫。
    ///
    /// <paramref name="preview"/>＝畫面預覽（會一直重畫）：縮放取樣降一級換速度，
    /// 落地時再用高品質重取樣一次 —— 實測 256×256 一格的重取樣成本
    /// High+AA 約 1.5ms、Low 約 0.15ms，純平移（None）約 0.02ms。
    /// 純平移時兩者都用 None：沒有縮放就沒有重取樣的必要，還能避免子像素糊化。
    /// </summary>
    public void DrawInto(SKCanvas canvas, bool preview = false)
    {
        // TargetRect 只讀一次：render thread 也會走這裡，UI thread 可能同時在改
        Draw(canvas, Pixels, PixelSize, TargetRect, preview);
    }

    /// <summary>同 <see cref="DrawInto"/>，但位置由呼叫端給：背景先算落地結果時，浮動內容可能正被拖著走。</summary>
    internal static void Draw(SKCanvas canvas, SKImage pixels, SKSizeI size, SKRect rect, bool preview)
    {
        var scaled = rect.Width != size.Width || rect.Height != size.Height;
        using var paint = new SKPaint
        {
            FilterQuality = !scaled ? SKFilterQuality.None
                : preview ? SKFilterQuality.Low
                : SKFilterQuality.High,
            IsAntialias = scaled,
        };
        canvas.DrawImage(pixels, rect, paint);
    }

    /// <summary>
    /// 浮動內容能不能改由 render thread 直接覆疊上去，而不必讓合成器逐格重畫。
    ///
    /// 判準是「兩條路徑的結果完全相同」：SrcOver 有結合律，只要浮動內容所在的圖層
    /// 之後不再有任何東西被合成上去（它是最上面那個看得見的東西），
    /// 而且它與所有祖先群組都是 100% 不透明的正常混合，那麼
    /// 　　完整合成 ＝（不含浮動內容的合成）⊕ 浮動內容
    /// 覆疊路徑因此是精確的，不是近似。
    ///
    /// 不成立時（上面還有別的圖層、或該層有不透明度/混合模式）就退回合成器路徑 ——
    /// 浮動內容必須夾在正確的層序裡，畫面正確優先於流暢。
    /// 須在 Document.SyncRoot 內呼叫。
    /// </summary>
    internal static bool CanOverlay(LayerNode layer)
    {
        for (var node = layer; node.Parent != null; node = node.Parent)
        {
            if (!node.IsVisible || node.Opacity < 1f || node.BlendMode != BlendMode.Normal)
                return false;

            // 同層中排在它之後的（＝畫在它上面的）都必須看不見
            var siblings = node.Parent.Children;
            for (var i = node.Parent.IndexOf(node) + 1; i < siblings.Count; i++)
            {
                if (siblings[i].IsVisible && siblings[i].Opacity > 0) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 交出畫面上那張影像（<see cref="Dispose"/> 之後不再釋放它）：落地／取消後的殘影（EditorSession 的 OverlayGhost），
    /// 或是交給退役佇列。已經交出去了就回 null。
    /// </summary>
    internal SKImage? DetachPixels()
    {
        if (_pixelsDetached) return null;
        _pixelsDetached = true;
        return Pixels;
    }

    /// <summary>同一塊像素的另一張影像，不複製、各自釋放（落地後留成原始高清來源、背景算落地結果）。</summary>
    internal SKImage SharePixels() => SKImage.FromBitmap(_bitmap);

    /// <summary>交出像素本身（落地後的續接點用）；畫面上那張影像照樣有效，各自釋放。</summary>
    internal SKBitmap DetachBitmap()
    {
        var bitmap = _bitmap!;
        _bitmap = null;
        return bitmap;
    }

    /// <summary>沒有縮放、四邊又都在整數格上：像素照抄就好，也不會滲到隔壁那一圈。</summary>
    internal static bool IsPixelExact(SKRect rect, SKSizeI size) =>
        rect.Width == size.Width && rect.Height == size.Height && (SKRect)SKRectI.Round(rect) == rect;

    /// <summary>目前位置佔用的 doc 範圍。</summary>
    public SKRectI TargetBounds => BoundsAt(TargetRect, PixelSize);

    /// <summary>大小 <paramref name="size"/> 的像素畫在 <paramref name="rect"/> 會動到的 doc 範圍（要重取樣才留邊緣餘裕）。</summary>
    internal static SKRectI BoundsAt(SKRect rect, SKSizeI size)
    {
        var bounds = SKRectI.Round(rect);
        if (!IsPixelExact(rect, size)) bounds.Inflate(2, 2);
        return bounds;
    }

    /// <summary>受影響的 doc 範圍（原位置 ∪ 目前位置）。</summary>
    public SKRectI AffectedBounds => SKRectI.Union(SourceBounds, TargetBounds);

    /// <summary>把一張表面（位移 <paramref name="offset"/>）落在 <paramref name="docRect"/> 內的 tile 畫到 canvas（doc 座標）。</summary>
    internal static void DrawSurface(TileSurface source, SKPointI offset, SKCanvas canvas, SKRectI docRect)
    {
        var rect = new SKRectI(
            docRect.Left - offset.X, docRect.Top - offset.Y,
            docRect.Right - offset.X, docRect.Bottom - offset.Y);
        foreach (var idx in TileIndex.CoveringRect(rect))
        {
            var tile = source.GetTileForRead(idx);
            if (tile == null) continue;
            using var pixmap = tile.AsPixmap();
            using var img = SKImage.FromPixels(pixmap);
            var tileRect = idx.ToPixelRect();
            canvas.DrawImage(img, tileRect.Left + offset.X, tileRect.Top + offset.Y);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bitmap?.Dispose();
        if (!_pixelsDetached) Pixels.Dispose();
        if (!_hiResDetached) HiResPixels?.Dispose();
        BeforeSnapshot.Dispose();
    }
}
