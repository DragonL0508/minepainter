using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Layers;

/// <summary>
/// 圖層的「原始高清來源」：這層目前的像素其實是 <see cref="Pixels"/> 經 <see cref="Matrix"/>
/// 重取樣出來的結果。縮小落地之後再拉大，就從 <see cref="Pixels"/> 重取樣一次 ——
/// 不是從已經縮小的低解析像素再放大，所以不會愈做愈糊。
///
/// 存活到「這層像素被別的編輯改到」為止（<see cref="Revision"/> 與
/// <see cref="Tiles.TileSurface.Revision"/> 不同即作廢）：筆刷、填滿、貼上、平面化效果之後
/// 原始那份已經對不上圖層，繼續用只會把新畫的東西一起放大。
///
/// 專案檔（.mpp）存的是這份原始像素＋矩陣，開檔時再重取樣回目前的樣子。
/// </summary>
public sealed class LayerPixelSource : IDisposable
{
    /// <summary>原始高清像素。</summary>
    public SKImage Pixels { get; }

    /// <summary>Pixels 在文件座標的位置（以 <see cref="BaseOffset"/> 為圖層位移基準）。</summary>
    public SKRectI Bounds { get; }

    /// <summary>原始 → 目前呈現的累積映射（文件座標，同樣以 BaseOffset 為基準）。</summary>
    public SKMatrix Matrix { get; }

    /// <summary>建立當時的圖層 Offset；之後圖層被平移的話，差值疊到 Matrix 上。</summary>
    public SKPointI BaseOffset { get; }

    /// <summary>變形框「重設角度與比例」要回到的尺寸。</summary>
    public SKSize OriginalSize { get; }

    /// <summary>目前呈現框（文件座標，BaseOffset 基準）。</summary>
    public SKRect TargetRect { get; }

    /// <summary>目前累積的旋轉角度（度）。</summary>
    public float RotationDeg { get; }

    /// <summary>建立當時圖層表面的寫入版本；對不上就是被別的編輯改過了。</summary>
    public int Revision { get; internal set; }

    private bool _detached;

    public LayerPixelSource(SKImage pixels, SKRectI bounds, SKMatrix matrix, SKPointI baseOffset,
        SKRect targetRect, float rotationDeg, SKSize originalSize, int revision)
    {
        Pixels = pixels;
        Bounds = bounds;
        Matrix = matrix;
        BaseOffset = baseOffset;
        TargetRect = targetRect;
        RotationDeg = rotationDeg;
        OriginalSize = originalSize;
        Revision = revision;
    }

    /// <summary>原圖佔的記憶體（歷史記帳用）。</summary>
    internal long ByteCount => (long)Bounds.Width * Bounds.Height * 4;

    /// <summary>像素的擁有權已交給別人（變形 session 接手），本物件不再釋放它。</summary>
    public void Detach() => _detached = true;

    /// <summary>
    /// 同一張原圖的另一份紀錄，只借用、不負責釋放（草稿與凍結複本用，見 <see cref="History.ContentDraft"/>）。
    /// 途中擋不住別人動文件的，借之前先 <see cref="HoldPixels"/>。
    /// </summary>
    internal LayerPixelSource Borrow(int revision)
    {
        var borrowed = new LayerPixelSource(Pixels, Bounds, Matrix, BaseOffset, TargetRect, RotationDeg, OriginalSize, revision);
        borrowed.Detach();
        return borrowed;
    }

    /// <summary>這份要丟了：另一份用的是同一張原圖就把擁有權交給它；不是就什麼都不做（沒人握著的交給 GC）。</summary>
    internal void HandOver(LayerPixelSource? other)
    {
        if (_detached || other == null || !ReferenceEquals(other.Pixels, Pixels)) return;
        _detached = true;
        other._detached = false;
    }

    /// <summary>
    /// 內容在文件上經過一個仿射映射（翻轉、旋轉 90°、縮放…）之後的來源：同一張原圖，
    /// 矩陣多串一段、呈現框跟著映射。矩陣與呈現框都是文件座標，圖層位移只記在 BaseOffset，不要再扣一次。
    /// 像素的擁有權轉給新來源（本物件之後不再釋放）；本物件若只是借用，新來源也只是借用。
    /// 回傳的 Revision 未對齊，呼叫端要設。
    /// </summary>
    /// <param name="docMap">文件座標的映射（舊 doc 座標 → 新 doc 座標）。</param>
    /// <param name="layerOffset">映射前圖層的 Offset。</param>
    /// <param name="newBaseOffset">映射後圖層的 Offset。</param>
    internal LayerPixelSource Rebased(SKMatrix docMap, SKPointI layerOffset, SKPointI newBaseOffset)
    {
        var delta = new SKPointI(layerOffset.X - BaseOffset.X, layerOffset.Y - BaseOffset.Y);
        var matrix = SKMatrix.Concat(docMap, SKMatrix.Concat(SKMatrix.CreateTranslation(delta.X, delta.Y), Matrix));
        // 框＝矩形繞自己的中心轉 RotationDeg 度，長寬要拿框自己的兩條邊去映射。拿外接矩形的話，
        // 轉 90° 時長寬已經對調、角度又加 90°，等於轉了兩次：之後的變形框會是一塊跟內容對不上的方形
        var axes = SKMatrix.CreateRotationDegrees(RotationDeg);
        var width = docMap.MapVector(axes.MapVector(TargetRect.Width, 0)).Length;
        var height = docMap.MapVector(axes.MapVector(0, TargetRect.Height)).Length;
        var original = OriginalSize;

        // 鏡射會把框的角度反過來。映射本身的 90° 換成長寬對調，不加在角度上：沒轉過的圖層才會繼續是沒轉過的框
        var det = docMap.ScaleX * docMap.ScaleY - docMap.SkewX * docMap.SkewY;
        var turn = MathF.Atan2(docMap.SkewY, docMap.ScaleX) * 180f / MathF.PI;
        var quarters = (int)MathF.Round(turn / 90f);
        var rotation = (det < 0 ? -RotationDeg : RotationDeg) + turn - quarters * 90f;
        if (quarters % 2 != 0)
        {
            (width, height) = (height, width);
            original = new SKSize(original.Height, original.Width);
        }
        var center = docMap.MapPoint(TargetRect.MidX + delta.X, TargetRect.MidY + delta.Y);
        var target = SKRect.Create(center.X - width / 2f, center.Y - height / 2f, width, height);

        var owner = !_detached;
        Detach();
        var result = new LayerPixelSource(Pixels, Bounds, matrix, newBaseOffset, target, rotation, original, 0);
        if (!owner) result.Detach();
        return result;
    }

    // ---- 在來源解析度上做事（快速模式的去背） ----

    /// <summary>
    /// 原始像素座標 → 圖層座標的矩陣：原始像素先擺到 <see cref="Bounds"/>，走 <see cref="Matrix"/>，
    /// 再減掉 <see cref="BaseOffset"/>（圖層座標 = 文件座標 − 圖層位移）。
    /// </summary>
    internal SKMatrix SourceToLayer =>
        SKMatrix.CreateTranslation(-BaseOffset.X, -BaseOffset.Y)
            .PreConcat(Matrix)
            .PreConcat(SKMatrix.CreateTranslation(Bounds.Left, Bounds.Top));

    /// <summary>一個圖層像素對應幾個原始像素（1 = 沒縮；4 = 原圖是畫布的四倍）。</summary>
    internal float SourcePixelsPerLayerPixel
    {
        get
        {
            var m = SourceToLayer;
            var det = Math.Abs(m.ScaleX * m.ScaleY - m.SkewX * m.SkewY);
            return det <= 1e-12f ? 1f : 1f / MathF.Sqrt(det);
        }
    }

    /// <summary>圖層座標的範圍在原始像素上蓋到哪（原始像素座標，已裁到圖內）；空＝沒交集。</summary>
    internal SKRectI SourceRegionFor(SKRectI layerRect)
    {
        if (!SourceToLayer.TryInvert(out var inverse)) return SKRectI.Empty;
        var corners = inverse.MapPoints(
        [
            new SKPoint(layerRect.Left, layerRect.Top), new SKPoint(layerRect.Right, layerRect.Top),
            new SKPoint(layerRect.Left, layerRect.Bottom), new SKPoint(layerRect.Right, layerRect.Bottom),
        ]);
        var left = (int)MathF.Floor(corners.Min(c => c.X));
        var top = (int)MathF.Floor(corners.Min(c => c.Y));
        var right = (int)MathF.Ceiling(corners.Max(c => c.X));
        var bottom = (int)MathF.Ceiling(corners.Max(c => c.Y));
        var region = SKRectI.Intersect(new SKRectI(left, top, right, bottom), new SKRectI(0, 0, Pixels.Width, Pixels.Height));
        return region.Width <= 0 || region.Height <= 0 ? SKRectI.Empty : region;
    }

    /// <summary>讀原始像素某一塊（premul BGRA）。</summary>
    internal unsafe uint[] ReadPixels(SKRectI region)
    {
        var pixels = new uint[region.Width * region.Height];
        var info = new SKImageInfo(region.Width, region.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        fixed (uint* p = pixels)
        {
            if (!Pixels.ReadPixels(info, (IntPtr)p, region.Width * 4, region.Left, region.Top))
                throw new InvalidOperationException("讀取原始像素失敗");
        }
        return pixels;
    }

    /// <summary>
    /// 把原圖某一塊的像素整塊換掉（premul），區域外一律透明 —— 硬邊去背在來源解析度算好顏色與 alpha 之後用這個寫回。
    /// Revision 未對齊，呼叫端要設。
    /// </summary>
    internal unsafe LayerPixelSource WithRegionPixels(SKRectI region, uint[] pixels, CancellationToken ct = default)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(Pixels.Width, Pixels.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var w = bitmap.Width;
        var dst = (uint*)bitmap.GetPixels();
        for (var y = region.Top; y < region.Bottom; y++)
        {
            if ((y & 63) == 0) ct.ThrowIfCancellationRequested();
            pixels.AsSpan((y - region.Top) * region.Width, region.Width).CopyTo(new Span<uint>(dst + y * w + region.Left, region.Width));
        }
        return WithPixels(bitmap);
    }

    /// <summary>原始像素座標的遮罩 → 圖層座標（縮小時取樣平均，不會有鋸齒）。</summary>
    internal byte[] ResampleMaskToLayer(byte[] sourceMask, SKRectI region, SKRectI layerRect) =>
        ResampleMask(sourceMask, region, SourceToLayer, layerRect);

    /// <summary>圖層座標的遮罩 → 原始像素座標（放大時雙線性）。</summary>
    internal byte[] ResampleMaskToSource(byte[] layerMask, SKRectI layerRect, SKRectI region)
    {
        if (!SourceToLayer.TryInvert(out var inverse)) return new byte[region.Width * region.Height];
        return ResampleMask(layerMask, layerRect, inverse, region);
    }

    /// <summary>
    /// 用 Skia 把一張 8 位元遮罩從一個座標系畫到另一個：<paramref name="fromRect"/> 是遮罩在來源座標系的位置，
    /// <paramref name="fromToTo"/> 把來源座標映到目標座標，<paramref name="toRect"/> 是要輸出的目標範圍。
    /// 縮小走 mipmap（High），放大是雙線性。範圍外＝0。
    /// </summary>
    internal static unsafe byte[] ResampleMask(byte[] mask, SKRectI fromRect, SKMatrix fromToTo, SKRectI toRect)
    {
        var result = new byte[toRect.Width * toRect.Height];
        if (fromRect.Width <= 0 || fromRect.Height <= 0 || toRect.Width <= 0 || toRect.Height <= 0) return result;

        var info = new SKImageInfo(toRect.Width, toRect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info) ?? throw new InvalidOperationException("建立遮罩重取樣表面失敗");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-toRect.Left, -toRect.Top);
        canvas.Concat(ref fromToTo);

        var maskInfo = new SKImageInfo(fromRect.Width, fromRect.Height, SKColorType.Alpha8, SKAlphaType.Premul);
        fixed (byte* p = mask)
        {
            using var image = SKImage.FromPixels(maskInfo, (IntPtr)p, fromRect.Width);
            using var paint = new SKPaint { Color = SKColors.White, FilterQuality = SKFilterQuality.High, IsAntialias = false };
            canvas.DrawImage(image, fromRect.Left, fromRect.Top, paint);
        }
        canvas.Flush();

        using var snapshot = surface.Snapshot();
        using var pixels = new SKBitmap(info);
        if (!snapshot.ReadPixels(info, pixels.GetPixels(), info.RowBytes, 0, 0))
            throw new InvalidOperationException("讀取遮罩重取樣結果失敗");
        var src = (byte*)pixels.GetPixels();
        for (var i = 0; i < result.Length; i++) result[i] = src[i * 4 + 3];
        return result;
    }

    /// <summary>複製一份（獨立擁有像素）；Revision 未對齊。</summary>
    internal LayerPixelSource Copy()
    {
        using var bitmap = SKBitmap.FromImage(Pixels);
        return WithPixels(bitmap);
    }

    /// <summary>同樣的位置與矩陣、換一張原圖。點陣圖標成不可變，影像直接接手那塊記憶體，不再複製一次。</summary>
    private LayerPixelSource WithPixels(SKBitmap bitmap)
    {
        bitmap.SetImmutable();
        var image = SKImage.FromBitmap(bitmap) ?? throw new InvalidOperationException("複製原始像素失敗");
        return new LayerPixelSource(image, Bounds, Matrix, BaseOffset, TargetRect, RotationDeg, OriginalSize, 0);
    }

    /// <summary>
    /// 換成 <paramref name="scale"/> 倍大的同一張圖，呈現的位置與大小不變（AI 修復畫質）。Revision 未對齊，呼叫端要設。
    /// </summary>
    internal LayerPixelSource Enlarged(SKImage pixels, int scale)
    {
        var bounds = SKRectI.Create(Bounds.Left, Bounds.Top, pixels.Width, pixels.Height);
        var matrix = Matrix.PreConcat(SKMatrix.CreateScale(1f / scale, 1f / scale, Bounds.Left, Bounds.Top));
        return new LayerPixelSource(pixels, bounds, matrix, BaseOffset, TargetRect, RotationDeg, OriginalSize, 0);
    }

    /// <summary>
    /// 把圖層座標的遮罩套到原圖上，產生新的來源（原圖像素 × 遮罩；獨立擁有像素）。
    /// 原始像素每一點依矩陣算出它在圖層上的位置，雙線性取遮罩值；
    /// 落在 <paramref name="crop"/> 外的用 <paramref name="outside"/>。
    /// 去背、清除選取、裁切到選取都靠這個讓原圖跟著變。回傳的 Revision 未對齊，呼叫端要設。
    ///
    /// 遮罩絕大部分是整片的 0 或 255：一次看一小塊，整塊同值的只搬像素或直接留白，只有跨到邊界的小塊才逐點取樣。
    /// 清除選取是握著 Document.SyncRoot 呼叫的，平行只能用 <see cref="Compositing.CompositeWorkers"/>。
    /// </summary>
    internal unsafe LayerPixelSource Masked(SKRectI crop, byte[] mask, byte outside = 0)
    {
        // 還沒解碼的圖每讀一次就整張解一遍；下面是一塊一塊讀
        using var decoded = Pixels.IsLazyGenerated ? Pixels.ToRasterImage(true) : null;
        var pixels = decoded ?? Pixels;
        var w = Pixels.Width;
        var h = Pixels.Height;
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul)); // 一開始全透明

        var m = Matrix;
        // 原始像素中心（BaseOffset 基準的 doc 座標）→ 矩陣 → 現在的 doc 座標（同基準）
        // → 圖層座標（− BaseOffset）→ 遮罩座標（− crop 左上）；再 −0.5 對齊遮罩像素中心
        var ox = Bounds.Left + 0.5f;
        var oy = Bounds.Top + 0.5f;
        var tx = m.TransX - BaseOffset.X - crop.Left - 0.5f;
        var ty = m.TransY - BaseOffset.Y - crop.Top - 0.5f;
        var perspective = m.Persp0 != 0 || m.Persp1 != 0 || m.Persp2 != 1;
        SKPoint ToMask(int x, int y)
        {
            var sx = ox + x;
            var sy = oy + y;
            if (!perspective) return new SKPoint(m.ScaleX * sx + m.SkewX * sy + tx, m.SkewY * sx + m.ScaleY * sy + ty);

            // 拉過透視的圖，愈遠的一邊縮得愈小：少除這一下，洞會挖在別的地方（存檔重開、輸出大圖才看得到）
            var depth = m.Persp0 * sx + m.Persp1 * sy + m.Persp2;
            if (depth <= 0) return new SKPoint(float.NegativeInfinity, float.NegativeInfinity); // 在消失線後面，圖層上沒有這一點
            return new SKPoint(
                (m.ScaleX * sx + m.SkewX * sy + m.TransX) / depth - BaseOffset.X - crop.Left - 0.5f,
                (m.SkewY * sx + m.ScaleY * sy + m.TransY) / depth - BaseOffset.Y - crop.Top - 0.5f);
        }

        var px = (uint*)bitmap.GetPixels();
        const int Block = 64;
        Compositing.CompositeWorkers.Run((h + Block - 1) / Block, strip =>
        {
            var top = strip * Block;
            var bottom = Math.Min(top + Block, h);
            for (var left = 0; left < w; left += Block)
            {
                var right = Math.Min(left + Block, w);
                var uniform = UniformMask(mask, crop.Width, crop.Height, outside,
                    ToMask(left, top), ToMask(right - 1, top), ToMask(left, bottom - 1), ToMask(right - 1, bottom - 1));
                if (uniform == 0) continue;

                var block = new SKImageInfo(right - left, bottom - top, SKColorType.Bgra8888, SKAlphaType.Premul);
                if (!pixels.ReadPixels(block, (IntPtr)(px + (long)top * w + left), w * 4, left, top))
                    throw new InvalidOperationException("讀取原始像素失敗");
                if (uniform == 255) continue;

                for (var y = top; y < bottom; y++)
                for (var x = left; x < right; x++)
                {
                    ref var p = ref px[(long)y * w + x];
                    if (p == 0) continue;
                    var at = ToMask(x, y);
                    p = ScalePremul(p, SampleMask(mask, crop.Width, crop.Height, at.X, at.Y, outside));
                }
            }
        });
        return WithPixels(bitmap);
    }

    /// <summary>四個角（遮罩座標）圍起來的範圍取樣到的值全都一樣就回傳它，否則 null。</summary>
    private static byte? UniformMask(byte[] mask, int w, int h, byte outside, SKPoint a, SKPoint b, SKPoint c, SKPoint d)
    {
        if (float.IsInfinity(a.X + b.X + c.X + d.X)) return null; // 有一角在消失線後面：四個角圍不出範圍
        // 雙線性會看到右下那一格；浮點誤差再各讓一格
        var area = new SKRectI(
            (int)MathF.Floor(MathF.Min(MathF.Min(a.X, b.X), MathF.Min(c.X, d.X))) - 1,
            (int)MathF.Floor(MathF.Min(MathF.Min(a.Y, b.Y), MathF.Min(c.Y, d.Y))) - 1,
            (int)MathF.Floor(MathF.Max(MathF.Max(a.X, b.X), MathF.Max(c.X, d.X))) + 3,
            (int)MathF.Floor(MathF.Max(MathF.Max(a.Y, b.Y), MathF.Max(c.Y, d.Y))) + 3);
        var inside = SKRectI.Intersect(area, new SKRectI(0, 0, w, h));
        if (inside.Width <= 0 || inside.Height <= 0) return outside;
        var value = inside == area ? mask[inside.Top * w + inside.Left] : outside;
        for (var y = inside.Top; y < inside.Bottom; y++)
            if (mask.AsSpan(y * w + inside.Left, inside.Width).IndexOfAnyExcept(value) >= 0) return null;
        return value;
    }

    /// <summary>雙線性取遮罩；範圍外視為 outside。</summary>
    private static byte SampleMask(byte[] mask, int w, int h, float x, float y, byte outside)
    {
        if (x <= -1 || y <= -1 || x >= w || y >= h) return outside;
        var x0 = (int)MathF.Floor(x);
        var y0 = (int)MathF.Floor(y);
        var fx = x - x0;
        var fy = y - y0;
        float At(int xi, int yi) => xi < 0 || yi < 0 || xi >= w || yi >= h ? outside : mask[yi * w + xi];
        var top = At(x0, y0) * (1 - fx) + At(x0 + 1, y0) * fx;
        var bottom = At(x0, y0 + 1) * (1 - fx) + At(x0 + 1, y0 + 1) * fx;
        return (byte)Math.Clamp(MathF.Round(top * (1 - fy) + bottom * fy), 0, 255);
    }

    /// <summary>premul 像素四通道乘上 m/255。</summary>
    public static uint ScalePremul(uint p, byte m)
    {
        if (m == 255) return p;
        if (m == 0) return 0;
        var mul = m + (m >> 7); // 0..256
        var b = (int)(p & 0xFF) * mul >> 8;
        var g = (int)((p >> 8) & 0xFF) * mul >> 8;
        var r = (int)((p >> 16) & 0xFF) * mul >> 8;
        var a = (int)(p >> 24) * mul >> 8;
        return (uint)b | ((uint)g << 8) | ((uint)r << 16) | ((uint)a << 24);
    }

    private static readonly object HoldGate = new();
    private static readonly List<SKImage> Released = [];
    private static int _holds;

    /// <summary>
    /// 鎖外要用一陣子原始像素的人（存檔、匯出）先拿這個，**再**進文件鎖抓來源：在它 Dispose 之前，
    /// 被丟掉的來源（使用者又變形了一次、刪了那層、關了分頁）先留著，等沒有人用了才真的釋放。
    /// SKImage 釋放後再讀是原生層直接當掉，攔不到；而複製一份原圖就是一百多 MB。
    /// </summary>
    internal static IDisposable HoldPixels()
    {
        lock (HoldGate) _holds++;
        return new PixelHold();
    }

    private sealed class PixelHold : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            SKImage[] images;
            lock (HoldGate)
            {
                if (--_holds > 0) return;
                images = [.. Released];
                Released.Clear();
            }
            foreach (var image in images) image.Dispose();
        }
    }

    public void Dispose()
    {
        if (_detached) return;
        _detached = true;
        lock (HoldGate)
        {
            if (_holds > 0)
            {
                Released.Add(Pixels);
                return;
            }
        }
        Pixels.Dispose();
    }

    /// <summary>
    /// 把原始高清像素依 <see cref="Matrix"/> 重取樣進圖層 —— 開檔時用它重建「縮放後的樣子」
    /// （專案檔存的是原始那份，畫面上的縮放結果在這裡算回來）。
    /// 取樣品質與變形落地時同一份（High），結果才對得上存檔前。只給還沒加進文件的圖層用（不取鎖）。
    /// </summary>
    /// <param name="limit">只算到這裡（文件座標）；省略＝整張。</param>
    public void RenderInto(RasterLayer layer, SKRectI? limit = null)
    {
        var mapped = Matrix.MapRect(new SKRect(Bounds.Left, Bounds.Top, Bounds.Right, Bounds.Bottom));
        var docStamp = SKRectI.Ceiling(mapped);
        docStamp.Inflate(2, 2); // 重取樣的邊緣餘裕（同 TransformSession.Apply）
        if (limit is { } within) docStamp = SKRectI.Intersect(docStamp, within);
        if (docStamp.Width <= 0 || docStamp.Height <= 0) return;
        var layerRect = new SKRectI(
            docStamp.Left - BaseOffset.X, docStamp.Top - BaseOffset.Y,
            docStamp.Right - BaseOffset.X, docStamp.Bottom - BaseOffset.Y);

        TileStamp.Render(Pixels, layerRect, canvas =>
        {
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            canvas.Translate(-BaseOffset.X, -BaseOffset.Y);
            var m = Matrix;
            canvas.Concat(ref m);
            canvas.DrawImage(Pixels, Bounds.Left, Bounds.Top, paint);
        }).LandOn(layer.Surface);
    }
}
