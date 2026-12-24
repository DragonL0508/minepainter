using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Documents;

/// <summary>
/// 「整份文件縮放」的規則：像素怎麼縮（有原始高清來源就從它重畫、沒有就重新取樣）、
/// 縮小時留不留原始那份、效果堆疊裡的像素長度參數與遮罩、文字自己的外框／陰影／光暈。
///
/// 少了這一段，放大之後外框還是原本的粗細、陰影還是原本的距離、遮罩只蓋到左上角 ——
/// 看起來就不是同一張圖了。
/// 調整影像大小（<see cref="ImageCommands"/>）與快速模式的輸出／開檔轉模式
/// （<see cref="OutputRender"/>）共用這裡，兩條路才會給出同樣的結果。
/// </summary>
internal static class ScaleRules
{
    /// <summary>
    /// 縮小時保留「原始高清那份」的單層面積上限（像素數）。4K 一層是 830 萬，8K 是 3300 萬；
    /// 超過就不留 —— 那種尺寸的原圖留在記憶體裡代價太高，輸出時只好走放大。
    /// </summary>
    internal const long MaxSourcePixels = 40_000_000;

    /// <summary>
    /// 整份文件一次縮放能新留下的原始來源總量（像素數，約 512 MB）。
    /// 20 層 4K 轉成快速模式若每層都留，記憶體比轉之前還高；超過預算的層就不留，輸出走放大。
    /// </summary>
    internal const long SourceBudgetPixels = 128_000_000;

    /// <summary>從原始來源重畫時，畫布外至少要留多少（效果可能吃到畫布外的內容）。</summary>
    private const int MinOutsideMargin = 256;

    /// <summary>一次縮放共用的狀態：還剩多少「留原始來源」的預算。</summary>
    internal sealed class Budget
    {
        public long Remaining = SourceBudgetPixels;

        public bool TryTake(long pixels)
        {
            if (pixels > MaxSourcePixels || pixels > Remaining) return false;
            Remaining -= pixels;
            return true;
        }
    }

    /// <summary>
    /// 一個節點（不含子節點）連同像素、物件、遮色片、效果縮放到新比例，像素歸到新文件的原點。
    /// 對還沒掛上文件的草稿（<see cref="ContentDraft"/>）做，而且不可握著 SyncRoot：重取樣走
    /// <see cref="TileStamp"/>，等的是背景執行緒。
    /// </summary>
    /// <param name="canvas">新畫布範圍；從原圖重畫時畫布外只留效果吃得到的一圈。</param>
    /// <param name="clampEffects">見 <see cref="ScaleEffect"/> 的 clampToSlider。</param>
    /// <param name="shareSource">true＝沿用同一張原圖（只借用）；false＝複製一份，原本的文件釋放了也沒關係。</param>
    internal static void ScaleNode(LayerNode node, float sx, float sy, ResampleMode resample, SKRectI canvas,
        Budget budget, bool clampEffects = true, bool shareSource = true)
    {
        var offset = node.EffectOffset; // 下面會把位移併進像素
        if (node is RasterLayer layer)
        {
            ScalePixels(layer, sx, sy, resample, canvas, budget, shareSource); // 要看縮放前的效果有多寬，得先做
            var matrix = SKMatrix.CreateScale(sx, sy);
            foreach (var element in layer.Elements.ToList())
                layer.ReplaceElement(ScaleElement(element, matrix, sx, sy));
        }
        node.Mask = node.Mask?.Scale(sx, sy);
        // 遮罩錨點是「圖層座標 → 遮罩座標」的差：位移併進像素之後要先扣掉，遮罩才留在原本的內容上
        if (node.HasEffects)
            node.SetEffects([.. node.Effects.Select(fx => ScaleEffect(
                fx.MaskAnchor is { } a ? fx with { MaskAnchor = new SKPointI(a.X - offset.X, a.Y - offset.Y) } : fx,
                sx, sy, clampEffects))]);
        node.FxCache.ClearTiles(); // 舊尺寸算的，重算前不要拿來頂
        node.FxCache.Rendered = false;
    }

    // ---- 像素 ----

    /// <summary>
    /// 把一層的像素縮放到新比例，並決定新的「原始高清來源」：
    /// 　• 這層還留著有效的原始來源 → 直接從原圖以新比例重畫（不會愈縮愈糊、放大也清晰）
    /// 　• 沒有 → 重新取樣；縮小時把縮放前的那張圖留下來當來源（放大不會有更清楚的來源）
    /// </summary>
    private static void ScalePixels(RasterLayer layer, float sx, float sy, ResampleMode resample, SKRectI canvas,
        Budget budget, bool shareSource)
    {
        LayerPixelSource? source;
        if (layer.ValidPixelSource is { } original)
        {
            source = (shareSource ? original : original.Copy())
                .Rebased(SKMatrix.CreateScale(sx, sy), layer.Offset, SKPointI.Empty);
            // 畫布外只留效果吃得到的範圍，不然一張旋轉過的 8K 原圖在 4K 輸出上整份留著會非常大
            var margin = Reach(layer, (Math.Abs(sx) + Math.Abs(sy)) / 2f);
            canvas.Inflate(margin, margin);
            layer.ReplaceSurface(new TileSurface());
            source.RenderInto(layer, canvas);
        }
        else source = Resample(layer, sx, sy, resample, budget);

        layer.Offset = SKPointI.Empty;
        if (source == null) return;
        source.Revision = layer.Surface.Revision;
        layer.SetPixelSource(source);
    }

    /// <summary>
    /// 重新取樣圖層現在的像素（含畫布外的，位移併進去）。
    /// 回傳值得留著的原始來源：縮小而且預算還夠時，就是剛剛拿來取樣的那一張，不另外拍。
    /// </summary>
    private static LayerPixelSource? Resample(RasterLayer layer, float sx, float sy, ResampleMode resample, Budget budget)
    {
        var content = layer.Surface.ExactContentBounds();
        if (content.Width <= 0 || content.Height <= 0) return null;

        using var pixels = ImageCommands.ReadRegion(layer.Surface, content);
        pixels.SetImmutable(); // 影像直接接手那塊記憶體
        var image = SKImage.FromBitmap(pixels);
        content.Offset(layer.Offset.X, layer.Offset.Y); // 之後都是文件座標

        // 像素圖：先用 Scale2x／3x 疊到不小於目標倍率，再（必要時）縮回精確尺寸；整數倍時一格不差
        var passes = resample == ResampleMode.PixelArt ? PixelArtScale.PlanPasses(Math.Max(sx, sy)) : [];
        using var enlarged = passes.Length > 0 ? PixelArtScale.Upscale(pixels, passes) : null;
        using var enlargedImage = enlarged == null ? null : SKImage.FromBitmap(enlarged);
        var input = enlargedImage ?? image;

        var target = SKRectI.Round(new SKRect(content.Left * sx, content.Top * sy, content.Right * sx, content.Bottom * sy));
        if (target.Width < 1) target.Right = target.Left + 1;
        if (target.Height < 1) target.Bottom = target.Top + 1;
        var quality = resample switch
        {
            ResampleMode.Nearest => SKFilterQuality.None,
            ResampleMode.Bilinear => SKFilterQuality.Low,
            // 疊出來剛好是目標尺寸就直接搬，不然會被雙三次再糊一次
            ResampleMode.PixelArt when enlarged != null && enlarged.Width == target.Width && enlarged.Height == target.Height
                => SKFilterQuality.None,
            _ => SKFilterQuality.High, // 雙三次（含縮小時的 mipmap）
        };
        layer.ReplaceSurface(new TileSurface());
        TileStamp.Render(input, target, surface =>
        {
            using var paint = new SKPaint { FilterQuality = quality, IsAntialias = resample != ResampleMode.Nearest };
            surface.DrawImage(input, target, paint);
        }).LandOn(layer.Surface);

        if ((sx >= 0.999f && sy >= 0.999f) || !budget.TryTake((long)content.Width * content.Height))
        {
            image.Dispose();
            return null;
        }
        return new LayerPixelSource(image, content, SKMatrix.CreateScale(sx, sy), SKPointI.Empty,
            SKRect.Create(content.Left * sx, content.Top * sy, content.Width * sx, content.Height * sy),
            0f, new SKSize(content.Width, content.Height), 0);
    }

    /// <summary>
    /// 這層的效果最遠會吃到畫布外多少像素（縮放後）：外框寬度、模糊半徑、陰影距離加總，再留一倍餘裕。
    /// 沒效果也至少留 <see cref="MinOutsideMargin"/>。
    /// </summary>
    private static int Reach(LayerNode layer, float scale)
    {
        if (!layer.HasEffects) return MinOutsideMargin;
        double reach = 0;
        foreach (var entry in layer.Effects)
        {
            if (!entry.Enabled) continue;
            foreach (var def in entry.Effect.Parameters)
                if (def is SliderParam { Geometric: true } slider) reach += Math.Abs(slider.Get(entry.Effect));
        }
        return Math.Max(MinOutsideMargin, (int)Math.Ceiling(reach * scale * 2));
    }

    // ---- 效果堆疊 ----

    /// <summary>
    /// 效果跟著縮：像素長度的參數乘上比例，套用時的選取遮罩（doc 座標）也重新取樣到新尺寸。
    /// </summary>
    /// <param name="clampToSlider">
    /// true＝結果夾在滑桿範圍內（留在文件裡、之後還要在 UI 上調的）；
    /// false＝不夾（輸出用的暫時複本：4K 上外框該多粗就多粗，效果內部自己有上限）。
    /// </param>
    internal static LayerEffect ScaleEffect(LayerEffect entry, float sx, float sy, bool clampToSlider = true)
    {
        var k = (Math.Abs(sx) + Math.Abs(sy)) / 2f;
        var mask = entry.Mask;
        if (Math.Abs(sx - 1f) < 0.001f && Math.Abs(sy - 1f) < 0.001f) return entry;

        // 錨點是圖層座標與遮罩座標的差，兩邊都縮，它也要
        var anchor = entry.MaskAnchor is { } a
            ? new SKPointI((int)MathF.Round(a.X * sx), (int)MathF.Round(a.Y * sy))
            : (SKPointI?)null;
        return entry with
        {
            Effect = ScaleLengths(entry.Effect, k, (slider, value) =>
                clampToSlider ? Math.Clamp(value, slider.Min, slider.Max) : Math.Max(value, slider.Min)),
            Mask = mask == null ? null : ScaleMask(mask, sx, sy),
            MaskAnchor = anchor,
        };
    }

    /// <summary>
    /// 像素長度的參數乘上 <paramref name="k"/>，縮完怎麼收成滑桿吃的值由 <paramref name="fit"/> 決定。
    /// 效果預覽縮小了算也走這裡：哪些參數要跟著縮只能有一份規則。
    /// </summary>
    internal static IEffect ScaleLengths(IEffect effect, double k, Func<SliderParam, double, double> fit)
    {
        object current = effect;
        foreach (var def in effect.Parameters)
            if (def is SliderParam { Geometric: true } slider)
                current = slider.With(current, fit(slider, slider.Get(current) * k));
        return (IEffect)current;
    }

    /// <summary>doc 座標的 8-bit 遮罩重新取樣到新尺寸（高品質；邊緣會有一格內的過渡）。</summary>
    internal static unsafe MaskSurface ScaleMask(MaskSurface mask, float sx, float sy)
    {
        var result = new MaskSurface();
        var bounds = mask.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return result;

        var dstRect = SKRectI.Round(new SKRect(bounds.Left * sx, bounds.Top * sy, bounds.Right * sx, bounds.Bottom * sy));
        if (dstRect.Width < 1) dstRect.Right = dstRect.Left + 1;
        if (dstRect.Height < 1) dstRect.Bottom = dstRect.Top + 1;

        using var src = new SKBitmap(new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Alpha8, SKAlphaType.Unpremul));
        mask.CopyTo(bounds, new Span<byte>((void*)src.GetPixels(), bounds.Width * bounds.Height));

        using var dst = new SKBitmap(new SKImageInfo(dstRect.Width, dstRect.Height, SKColorType.Alpha8, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(dst))
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(src, SKRect.Create(0, 0, dstRect.Width, dstRect.Height), paint);
            canvas.Flush();
        }

        var dstSpan = dst.GetPixelSpan();
        foreach (var idx in TileIndex.CoveringRect(dstRect))
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, dstRect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            MaskTile? tile = null;
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                var row = dstSpan.Slice((y - dstRect.Top) * dstRect.Width + (inter.Left - dstRect.Left), inter.Width);
                if (tile == null)
                {
                    var any = false;
                    foreach (var a in row)
                    {
                        if (a == 0) continue;
                        any = true;
                        break;
                    }
                    if (!any) continue;
                    tile = result.GetForWrite(idx);
                }
                row.CopyTo(tile.Alpha.AsSpan((y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left), inter.Width));
            }
        }
        result.ExtendBounds(dstRect);
        result.RemoveEmptyTiles();
        return result;
    }

    // ---- 物件 ----

    /// <summary>物件（文字／形狀）縮放：外觀上的像素長度也要跟著縮。</summary>
    internal static VectorElement ScaleElement(VectorElement element, SKMatrix matrix, float sx, float sy)
    {
        var scaled = element.TransformedBy(matrix, sx, sy, 0f);
        if (scaled is not TextElement text) return scaled;

        var k = (Math.Abs(sx) + Math.Abs(sy)) / 2f;
        return text with
        {
            Stroke = ScaleStroke(text.Stroke, k),
            Shadow = text.Shadow is { } shadow
                ? shadow with
                {
                    Distance = shadow.Distance * k,
                    Blur = shadow.Blur * k,
                    Spread = shadow.Spread * k,
                }
                : null,
            Glow = text.Glow is { } glow
                ? glow with { Size = glow.Size * k, Spread = glow.Spread * k }
                : null,
        };
    }

    private static TextStroke? ScaleStroke(TextStroke? stroke, float k)
    {
        if (stroke == null) return null;
        var layers = stroke.Layers().Select(s => s with { Width = s.Width * k }).ToList();
        return TextStroke.FromLayers(layers);
    }
}
