using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 「自動對位到下方影像」的一次工作：去過背的圖貼上來之後，自動縮放、搬到跟下面那張
/// （可能縮放過、被文字蓋住一部分的）同一張圖精準重合。
///
/// 分三段走：<see cref="Begin"/>（UI thread，鎖內只取快照）→ <see cref="Run"/>（背景算；
/// 對象是圖層的話連重取樣與 undo 都在這裡做完）→ <see cref="Land"/>（UI thread，浮動內容在這裡換位置）。
/// </summary>
public sealed class AutoAlign : IDisposable
{
    /// <summary>下面一個看得見的點陣圖層。遮色片與不透明度已經把所有祖先群組的算進來。</summary>
    private sealed record Sheet(RasterLayer Layer, SKRectI Bounds, SKPointI Offset, SKBlendMode Blend, float Opacity, LayerMask[] Masks)
    {
        public TileSnapshot? Tiles { get; set; }

        /// <summary>縮放前的原圖，與它現在的擺法（原圖像素 → 文件）；沒留著的是 null。</summary>
        public (SKImage Pixels, SKMatrix ToDocument)? Original { get; set; }
    }

    private readonly EditorSession _session;
    private readonly FloatingSelection? _floating; // null＝對象是圖層
    private readonly RasterLayer _layer;
    private readonly IDisposable _hold = LayerPixelSource.HoldPixels(); // 原圖是跟圖層借的：算完之前不能被釋放

    /// <summary>上面那張的讀法。座標是它自己的像素；沒有原圖可用的圖層則是文件座標。</summary>
    private Func<AlignImage?> _open = () => null;

    /// <summary>上面那張整張多大（含透明邊）；沒有原圖可用的圖層不知道，是空的。</summary>
    private SKSizeI _size;

    /// <summary>圖層版：上面那張的座標 → 現在在文件的哪裡。</summary>
    private SKMatrix _current = SKMatrix.Identity;

    private readonly List<Sheet> _below; // 由下而上
    private SKImage? _pasted; // 浮動版：上面那張的像素
    private TileSnapshot? _tiles; // 圖層版：同上（沒有原圖可用時）
    private SKMatrix? _place;
    private bool _done;

    private AutoAlign(EditorSession session, FloatingSelection? floating, RasterLayer layer, List<Sheet> below)
    {
        _session = session;
        _floating = floating;
        _layer = layer;
        _below = below;
    }

    // ---- 準備 ----

    /// <summary>
    /// 準備一次對位：有浮動內容就對浮動內容，沒有就對作用中的點陣圖層。須在 UI thread。
    /// 做不到就回 null，<paramref name="reason"/> 是給使用者看的理由。
    /// </summary>
    public static AutoAlign? Begin(EditorSession session, out string reason)
    {
        var document = session.Document;
        var floating = session.Floating;
        lock (document.SyncRoot)
        {
            var target = floating != null ? document.FindLayer(floating.LayerId) : document.ActiveLayer;
            reason = target switch
            {
                not RasterLayer => "請先選擇要對位的點陣圖層",
                RasterLayer when floating != null => "",
                RasterLayer { IsTextLayer: true } => "文字圖層不能自動對位（先平面化文字）",
                RasterLayer { Surface.TileCount: 0 } => "這個圖層沒有內容",
                _ => "",
            };
            if (reason.Length > 0) return null;

            var layer = (RasterLayer)target!;
            var below = SheetsBelow(document.Root, layer, floating != null);
            if (!below.Any(HasDetail))
            {
                reason = "下面沒有可以對位的影像";
                return null;
            }

            var align = new AutoAlign(session, floating, layer, below);
            foreach (var sheet in below)
            {
                sheet.Tiles = sheet.Layer.Surface.Snapshot();
                sheet.Original = UprightOriginal(sheet.Layer);
            }
            if (floating != null) align.ReadFloating(floating);
            else align.ReadLayer(layer);
            return align;
        }
    }

    /// <summary>
    /// 浮動的是貼上來的圖、而且下面有影像可以對：畫布上那顆「自動對位」鈕只在這時候出現。
    /// </summary>
    public static bool CanAlignPasted(EditorSession session)
    {
        if (session.Floating is not { IsPasted: true, IsCopy: false } floating) return false;
        lock (session.Document.SyncRoot)
        {
            return session.Document.FindLayer(floating.LayerId) is { } layer &&
                   SheetsBelow(session.Document.Root, layer, includeTarget: true).Any(HasDetail);
        }
    }

    private void ReadFloating(FloatingSelection floating)
    {
        // 落地或 Esc 會立刻釋放浮動像素，背景還在讀就是存取違規、整個程式不見。
        // 所以另開一個影像指著同一份像素，由著色器在原生端替它多握一份參考
        var hold = floating.Pixels.ToShader();
        using var pixels = floating.Pixels.PeekPixels();
        var shared = SKImage.FromPixels(pixels, (_, _) => hold.Dispose());
        _pasted = shared;
        _size = floating.PixelSize;
        _open = () => AlignImage.From(shared);
    }

    private void ReadLayer(RasterLayer layer)
    {
        if (UprightOriginal(layer) is (var pixels, var toDocument))
        {
            _size = new SKSizeI(pixels.Width, pixels.Height);
            _current = toDocument;
            _open = () => AlignImage.From(pixels);
            return;
        }

        var tiles = layer.Surface.Snapshot();
        _tiles = tiles;
        var offset = layer.Offset;
        var area = layer.ContentBounds;
        _open = () =>
        {
            var factor = AlignImage.FactorFor(area.Width, area.Height);
            using var small = AlignImage.Shrink(AlignImage.Rows(tiles, offset), area, factor);
            return AlignImage.From(small, area.Left, area.Top, factor);
        };
    }

    /// <summary>這層縮放前的原圖與「原圖像素 → 文件」的矩陣；沒有、或轉過角度的回 null。</summary>
    private static (SKImage Pixels, SKMatrix ToDocument)? UprightOriginal(RasterLayer layer)
    {
        if (layer.ValidPixelSource is not { } source) return null;
        var m = SKMatrix.Concat(SKMatrix.CreateTranslation(layer.Offset.X, layer.Offset.Y), source.SourceToLayer);
        var upright = m is { ScaleX: > 0, ScaleY: > 0, SkewX: 0, SkewY: 0, Persp0: 0, Persp1: 0 };
        return upright ? (source.Pixels, m) : null;
    }

    /// <summary>
    /// <paramref name="target"/> 下面看得見的點陣圖層，由下而上。浮動內容疊在它那一層的像素上面，
    /// 所以那一層自己也算（<paramref name="includeTarget"/>）。須在 Document.SyncRoot 內。
    /// </summary>
    private static List<Sheet> SheetsBelow(GroupLayer root, LayerNode target, bool includeTarget)
    {
        var sheets = new List<Sheet>();
        Collect(root, 1, []);
        return sheets;

        // 碰到 target 就回 false，再上面的都不看
        bool Collect(GroupLayer group, float opacity, LayerMask[] masks)
        {
            foreach (var node in group.Children)
            {
                var reached = ReferenceEquals(node, target);
                if (reached && !includeTarget) return false;
                var seen = node.IsVisible ? opacity * node.Opacity : 0;
                LayerMask[] over = node.Mask is { } mask ? [.. masks, mask] : masks;
                if (node is GroupLayer inner)
                {
                    if (!Collect(inner, seen, over)) return false;
                }
                else if (node is RasterLayer { Surface.TileCount: > 0 } raster && seen > 0)
                {
                    sheets.Add(new Sheet(raster, raster.ContentBounds, raster.Offset, raster.BlendMode.ToSkia(), seen, over));
                }
                if (reached) return false;
            }
            return true;
        }
    }

    /// <summary>有兩種以上的顏色才算有影像（空白畫布不算）。須在 Document.SyncRoot 內。</summary>
    private static unsafe bool HasDetail(Sheet sheet)
    {
        uint? first = null;
        foreach (var tile in sheet.Layer.Surface.Tiles.Values)
        {
            var pixels = (uint*)tile.Pixels;
            for (var i = 0; i < Tile.Size * Tile.Size; i += 251) // 質數：不會每次都踩在同一行
            {
                if (pixels[i] == 0) continue; // 畫布右緣、下緣那幾格只填了一部分
                if (first is { } color && pixels[i] != color) return true;
                first = pixels[i];
            }
        }
        return false;
    }

    // ---- 計算 ----

    /// <summary>算出位置；對象是圖層的話連變形也做完（一步 undo）。在背景執行緒呼叫，不可握著 Document.SyncRoot。</summary>
    public void Run()
    {
        if (_open() is not { } top || Find(top) is not { } place) return;
        if (_floating != null)
        {
            _place = place;
            return;
        }
        if (!_current.TryInvert(out var back)) return;
        lock (_session.Document.SyncRoot)
        {
            if (_session.Document.FindLayer(_layer.Id) != _layer) return; // 算的時候被刪掉了
        }
        _done = _session.TransformOnce(_layer, SKMatrix.Concat(place, back), "自動對位");
    }

    /// <summary>
    /// 收尾：浮動內容換到算好的位置（仍然浮動，可以微調或 Esc）。須在 UI thread。
    /// 回傳 false＝找不到可信的位置，什麼都沒動。
    /// </summary>
    public bool Land()
    {
        if (_floating is not { } floating)
        {
            _session.RefreshSelectionHandles();
            return _done;
        }
        // 算的時候使用者可能已經讓它落地、或按了 Esc
        if (_place is not { } place || !ReferenceEquals(_session.Floating, floating)) return false;
        var before = floating.TargetBounds;
        floating.TargetRect = place.MapRect(new SKRect(0, 0, floating.PixelSize.Width, floating.PixelSize.Height));
        MoveTool.InvalidateFloating(_session, floating, before);
        return true;
    }

    /// <summary>
    /// 「上面那張的座標 → 文件」該是什麼；找不到可信的就回 null。
    /// 下面有兩份同樣的圖時，對疊在上面的那份：背後那份多半是放大模糊之後拿來墊底的。
    /// </summary>
    private SKMatrix? Find(AlignImage top)
    {
        for (var i = _below.Count - 1; i >= 0; i--)
        {
            if (_below[i].Original is not { } original ||
                FindOnOriginal(top, original.Pixels, original.ToDocument) is not { } known) continue;
            // 認得出原圖的這份不一定是最上面的：沒縮放過、縮放後又畫過的都沒留著原圖
            return FindOn(top, _below.GetRange(i + 1, _below.Count - i - 1)) ?? known;
        }
        if (FindOn(top, _below) is { } seen) return seen;

        // 縮得很小又被蓋住大半，看得見的部分認不出來：改跟又大又完整的原圖比，再照它現在的擺法擺
        foreach (var sheet in Enumerable.Reverse(_below))
        {
            if (sheet.Original is { } original && AlignImage.From(original.Pixels) is { } whole &&
                AutoAlignSolver.Solve(top, whole) is { } fit) return SKMatrix.Concat(original.ToDocument, ToMatrix(fit));
        }
        return null;
    }

    private static SKMatrix ToMatrix(AlignFit fit) =>
        SKMatrix.CreateScaleTranslation((float)fit.Scale, (float)fit.Scale, (float)fit.X, (float)fit.Y);

    /// <summary>在這些圖層疊起來的樣子上找。</summary>
    private SKMatrix? FindOn(AlignImage top, List<Sheet> sheets)
    {
        if (Compose(sheets) is not { } below || AutoAlignSolver.Solve(top, below) is not { } fit) return null;

        // 量出來跟「原尺寸、整數位置」差不到一點點就當作剛好是：那是逐位元搬移，不必重取樣
        var area = top.Finest;
        var x = fit.X + (fit.Scale - 1) * (area.Left + area.Width * area.Pitch / 2);
        var y = fit.Y + (fit.Scale - 1) * (area.Top + area.Height * area.Pitch / 2);
        var whole = Math.Abs(fit.Scale - 1) * top.Long < 0.5 &&
                    Math.Abs(x - Math.Round(x)) < 0.3 && Math.Abs(y - Math.Round(y)) < 0.3;
        return whole
            ? SKMatrix.CreateTranslation((float)Math.Round(x), (float)Math.Round(y))
            : ToMatrix(fit);
    }

    /// <summary>
    /// 下面那層還留著縮放前的原圖，而去背的輸出多半跟原圖一樣大：答案就是「照它現在的擺法擺」，
    /// 只要用影像確認真的是同一張。直接套它的矩陣一點誤差都沒有，也不怕上面蓋了什麼。
    /// </summary>
    private SKMatrix? FindOnOriginal(AlignImage top, SKImage pixels, SKMatrix toDocument)
    {
        if (_size.IsEmpty) return null;
        var scale = pixels.Width / (double)_size.Width;
        if (Math.Abs(pixels.Height / scale - _size.Height) > 1) return null; // 長寬比不同：裁過，交給一般解

        if (AlignImage.From(pixels) is not { } original ||
            AutoAlignSolver.Solve(top, original, new AlignFit(scale, 0, 0)) is not { } fit) return null;

        // 量出來跟「整張對整張」差不到四分之一格，就是整張對整張；差得多的是裁過又剛好同比例，用量出來的
        var area = top.Finest;
        double Off(double x, double y) =>
            Math.Max(Math.Abs((fit.Scale - scale) * x + fit.X), Math.Abs((fit.Scale - scale) * y + fit.Y));
        var off = Math.Max(Off(area.Left, area.Top),
            Off(area.Left + area.Width * area.Pitch, area.Top + area.Height * area.Pitch));
        var whole = off < 0.25 * Math.Max(original.Finest.Pitch, area.Pitch * scale);
        return SKMatrix.Concat(toDocument, whole
            ? SKMatrix.CreateScale((float)scale, pixels.Height / (float)_size.Height)
            : ToMatrix(fit));
    }

    /// <summary>
    /// 把這些圖層看得見的點陣內容疊成一張縮小的圖（文件座標）。文字物件、調整圖層與效果都不畫：
    /// 認得出是同一張圖就夠了，它們只是蓋住或調色。畫布外一個畫布寬以內的內容也算。
    /// </summary>
    private AlignImage? Compose(List<Sheet> sheets)
    {
        if (sheets.Count == 0) return null;
        var area = sheets.Select(s => s.Bounds).Aggregate(SKRectI.Union);
        var reach = _session.Document.Bounds;
        reach.Inflate(reach.Width, reach.Height);
        area = SKRectI.Intersect(area, reach);
        if (area.IsEmpty) return null;

        var factor = AlignImage.FactorFor(area.Width, area.Height);
        using var composed = new SKBitmap(new SKImageInfo((area.Width + factor - 1) / factor, (area.Height + factor - 1) / factor,
            SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(composed))
        {
            canvas.Clear(SKColors.Transparent);
            foreach (var sheet in sheets)
            {
                using var small = AlignImage.Shrink(AlignImage.Rows(sheet.Tiles!, sheet.Offset), area, factor);
                foreach (var mask in sheet.Masks) Fade(small, mask, area, factor);
                using var paint = new SKPaint
                {
                    BlendMode = sheet.Blend,
                    Color = SKColors.White.WithAlpha((byte)MathF.Round(sheet.Opacity * 255)),
                };
                canvas.DrawBitmap(small, 0, 0, paint);
                if (sheet.Opacity >= 1) continue;
                // 半透明、底下又沒有東西的地方補滿：比對時的覆蓋率要說的是「這裡有沒有圖」，不是看得多清楚
                using var fill = new SKPaint { BlendMode = SKBlendMode.DstOver };
                canvas.DrawBitmap(small, 0, 0, fill);
            }
        }
        return AlignImage.From(composed, area.Left, area.Top, factor);
    }

    private static unsafe void Fade(SKBitmap small, LayerMask mask, SKRectI area, int factor)
    {
        var coverage = mask.Rendered; // 先把羽化、反轉算好，不要每個像素都去問一次
        var pixels = (uint*)small.GetPixels();
        for (var y = 0; y < small.Height; y++)
        for (var x = 0; x < small.Width; x++, pixels++)
            *pixels = LayerPixelSource.ScalePremul(*pixels,
                coverage.At(area.Left + x * factor + factor / 2, area.Top + y * factor + factor / 2));
    }

    public void Dispose()
    {
        _pasted?.Dispose();
        _tiles?.Dispose();
        foreach (var sheet in _below) sheet.Tiles?.Dispose();
        _hold.Dispose();
    }
}
