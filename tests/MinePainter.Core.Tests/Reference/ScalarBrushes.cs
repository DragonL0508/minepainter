using System.Buffers;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Tests.Reference;

// 向量化之前的筆刷、去背筆、反向橡皮擦：逐像素照定義算，只當測試的標準答案。
// 內文從 2026-12 的出貨版原樣搬來；出貨版之後怎麼改都不要跟著改這裡，兩邊一起錯就測不出來了。

/// <summary>筆刷與鉛筆。</summary>
internal sealed class ScalarBrushEngine
{
    private readonly List<SKPoint> _points = new(8); // 平滑後的控制點（只留最後幾個）
    private readonly List<SKPoint> _raw = new(16);   // 路徑窗內的（穩定後）採樣
    private SKPoint _rope;   // 拉繩筆尖
    private SKPoint _ema;    // 指數平滑輸出
    private SKPoint _lastInput;
    private bool _active;

    /// <summary>
    /// 手抖穩定長度 L（doc px）：拉繩繩長 = 指數平滑距離常數。0 = 關閉。
    /// </summary>
    public float Stabilize { get; set; }

    /// <summary>
    /// 樓梯平滑的路徑窗長度（doc px）。0 = 關閉（每個採樣直接當控制點）。
    /// </summary>
    public float SmoothingWindow { get; set; }

    /// <summary>
    /// 開始一劃；回傳首個點的 dirty 範圍（doc 座標）。
    /// clip = 選取遮罩（可 null）；bounds = 畫布範圍，超出的部分不落筆。
    /// </summary>
    public SKRectI BeginStroke(SKPoint p, MaskSurface target, BrushSettings settings,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        _points.Clear();
        _raw.Clear();
        _points.Add(p);
        _raw.Add(p);
        _rope = _ema = _lastInput = p;
        _active = true;
        return StampSegment(p, p, target, settings, clip, bounds);
    }

    /// <summary>延續一劃到新採樣點；回傳本次實際蓋章的 dirty 範圍（可能為 Empty）。</summary>
    public SKRectI ContinueStroke(SKPoint p, MaskSurface target, BrushSettings settings,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        if (!_active) return SKRectI.Empty;
        if (_lastInput == p) return SKRectI.Empty;
        var stabilized = StabilizeInput(p);
        if (_raw[^1] == stabilized) return SKRectI.Empty;
        return AddControlPoint(Smooth(stabilized), target, settings, clip, bounds);
    }

    /// <summary>兩段式手抖穩定：拉繩 → 距離域指數平滑。</summary>
    private SKPoint StabilizeInput(SKPoint p)
    {
        var step = SKPoint.Distance(p, _lastInput);
        _lastInput = p;
        var len = Stabilize;
        if (len <= 0f)
        {
            _rope = _ema = p;
            return p;
        }

        var dx = p.X - _rope.X;
        var dy = p.Y - _rope.Y;
        var dist = MathF.Sqrt(dx * dx + dy * dy);
        if (dist > len)
        {
            var k = (dist - len) / dist;
            _rope = new SKPoint(_rope.X + dx * k, _rope.Y + dy * k);
        }

        var a = 1f - MathF.Exp(-step / len);
        _ema = new SKPoint(_ema.X + (_rope.X - _ema.X) * a, _ema.Y + (_rope.Y - _ema.Y) * a);
        return _ema;
    }

    /// <summary>把新採樣放進路徑窗，回傳窗內所有採樣的平均。</summary>
    private SKPoint Smooth(SKPoint p)
    {
        _raw.Add(p);
        var window = SmoothingWindow;
        if (window <= 0f)
        {
            _raw.RemoveRange(0, _raw.Count - 1);
            return p;
        }

        // 從尾端往回累積路徑長度，超出窗的舊點丟掉
        var keepFrom = _raw.Count - 1;
        var acc = 0f;
        for (var i = _raw.Count - 1; i > 0; i--)
        {
            acc += SKPoint.Distance(_raw[i], _raw[i - 1]);
            if (acc > window) break;
            keepFrom = i - 1;
        }
        if (keepFrom > 0) _raw.RemoveRange(0, keepFrom);

        float sx = 0f, sy = 0f;
        foreach (var q in _raw) { sx += q.X; sy += q.Y; }
        return new SKPoint(sx / _raw.Count, sy / _raw.Count);
    }

    /// <summary>
    /// 結束一劃：把游標最後位置補進曲線，蓋完尚未定形的尾段。回傳 dirty 範圍。
    /// </summary>
    public SKRectI EndStroke(SKPoint p, MaskSurface target, BrushSettings settings,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        if (!_active) return SKRectI.Empty;
        _active = false;

        var dirty = AddControlPoint(p, target, settings, clip, bounds);

        // 尾段 P[n-2] → P[n-1]：P[n] 用 P[n-1] 往前反射
        var n = _points.Count;
        if (n >= 2)
        {
            var p0 = n >= 3 ? _points[n - 3] : Reflect(_points[n - 2], _points[n - 1]);
            var p1 = _points[n - 2];
            var p2 = _points[n - 1];
            var p3 = Reflect(p2, p1);
            dirty = Union(dirty, StampCurve(p0, p1, p2, p3, target, settings, clip, bounds));
        }
        _points.Clear();
        _raw.Clear();
        return dirty;
    }

    private SKRectI AddControlPoint(SKPoint p, MaskSurface target, BrushSettings settings,
        MaskSurface? clip, SKRectI? bounds)
    {
        if (_points.Count > 0 && _points[^1] == p) return SKRectI.Empty;
        _points.Add(p);
        if (_points.Count > 4) _points.RemoveAt(0);

        // 有 P[n-3], P[n-2], P[n-1] 三點後才能蓋 P[n-3] → P[n-2]（前一點若不存在用反射）
        var n = _points.Count;
        if (n < 3) return SKRectI.Empty;
        var p1 = _points[n - 3];
        var p2 = _points[n - 2];
        var p0 = n >= 4 ? _points[n - 4] : Reflect(p1, p2);
        var p3 = _points[n - 1];
        return StampCurve(p0, p1, p2, p3, target, settings, clip, bounds);
    }

    /// <summary>a 相對 b 的反射點（a − (b − a)），當作曲線端點的虛擬鄰居，讓端點切線順著線段方向。</summary>
    private static SKPoint Reflect(SKPoint a, SKPoint b) => new(a.X * 2f - b.X, a.Y * 2f - b.Y);

    private static SKRectI Union(SKRectI a, SKRectI b) =>
        a.IsEmpty ? b : b.IsEmpty ? a : SKRectI.Union(a, b);

    /// <summary>
    /// 沿向心 Catmull-Rom 曲線 P1→P2 蓋章：曲線切成短直段（每段約 radius/4，最少 1px），
    /// 相鄰短段以 max 合成，接合處不留痕。
    /// </summary>
    private static SKRectI StampCurve(SKPoint p0, SKPoint p1, SKPoint p2, SKPoint p3,
        MaskSurface target, BrushSettings settings, MaskSurface? clip, SKRectI? bounds)
    {
        var chord = SKPoint.Distance(p1, p2);
        var step = Math.Max(1f, Math.Max(0.5f, settings.Radius) * 0.25f);
        var pieces = (int)Math.Clamp(MathF.Ceiling(chord / step), 1, 64);
        if (pieces == 1)
            return StampSegment(p1, p2, target, settings, clip, bounds);

        // 向心參數化（alpha = 0.5）：採樣不等距也不會打結或超調
        var t0 = 0f;
        var t1 = t0 + Knot(p0, p1);
        var t2 = t1 + Knot(p1, p2);
        var t3 = t2 + Knot(p2, p3);

        var dirty = SKRectI.Empty;
        var prev = p1;
        for (var i = 1; i <= pieces; i++)
        {
            var t = t1 + (t2 - t1) * i / pieces;
            var next = i == pieces ? p2 : CatmullRom(p0, p1, p2, p3, t0, t1, t2, t3, t);
            dirty = Union(dirty, StampSegment(prev, next, target, settings, clip, bounds));
            prev = next;
        }
        return dirty;
    }

    private static float Knot(SKPoint a, SKPoint b) =>
        Math.Max(MathF.Sqrt(SKPoint.Distance(a, b)), 1e-3f);

    /// <summary>Barry–Goldman 金字塔式求值。</summary>
    private static SKPoint CatmullRom(SKPoint p0, SKPoint p1, SKPoint p2, SKPoint p3,
        float t0, float t1, float t2, float t3, float t)
    {
        var a1 = Lerp(p0, p1, (t - t0) / (t1 - t0));
        var a2 = Lerp(p1, p2, (t - t1) / (t2 - t1));
        var a3 = Lerp(p2, p3, (t - t2) / (t3 - t2));
        var b1 = Lerp(a1, a2, (t - t0) / (t2 - t0));
        var b2 = Lerp(a2, a3, (t - t1) / (t3 - t1));
        return Lerp(b1, b2, (t - t1) / (t2 - t1));
    }

    private static SKPoint Lerp(SKPoint a, SKPoint b, float t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    /// <summary>
    /// 單一像素在半徑 r、距筆劃中心線 d 時的覆蓋度（0..1）。
    /// 外緣：1px 寬的面積覆蓋率近似（半徑 − 距離 + 0.5，與 Skia 的 AA 同型）；
    /// 硬度 h：距離 ≤ h·r 全實，之後 smoothstep 衰減到 r。
    /// </summary>
    public static float Coverage(float d, float radius, float hardness)
    {
        var edge = Math.Clamp(radius - d + 0.5f, 0f, 1f);
        if (edge <= 0f) return 0f;
        if (hardness >= 1f) return edge;

        var hardRadius = radius * hardness;
        if (d <= hardRadius) return edge;
        var falloff = Math.Max(radius - hardRadius, 0.01f);
        var t = Math.Clamp((d - hardRadius) / falloff, 0f, 1f);
        var soft = 1f - t * t * (3f - 2f * t);
        return soft * edge;
    }

    /// <summary>
    /// 鉛筆模式的蓋章：Bresenham 走整數格（45° 斜線也不會斷），每格蓋一個邊長 = 筆刷直徑的方形，
    /// 覆蓋度只有 0 或 255。回傳是否有畫到東西。<paramref name="mask"/> 先清成 0。
    /// </summary>
    private static bool StampAliased(SKPoint a, SKPoint b, float radius, SKRectI rect, byte[] mask)
    {
        var w = rect.Width;
        var h = rect.Height;
        Array.Clear(mask, 0, w * h);

        var size = Math.Max(1, (int)MathF.Round(radius * 2f));
        var half = (size - 1) / 2; // 奇數：以該格為中心；偶數：往左上多一格
        var any = false;

        var x0 = (int)MathF.Floor(a.X);
        var y0 = (int)MathF.Floor(a.Y);
        var x1 = (int)MathF.Floor(b.X);
        var y1 = (int)MathF.Floor(b.Y);
        var dx = Math.Abs(x1 - x0);
        var dy = -Math.Abs(y1 - y0);
        var sx = x0 < x1 ? 1 : -1;
        var sy = y0 < y1 ? 1 : -1;
        var err = dx + dy;

        while (true)
        {
            for (var y = y0 - half; y < y0 - half + size; y++)
            {
                var my = y - rect.Top;
                if (my < 0 || my >= h) continue;
                for (var x = x0 - half; x < x0 - half + size; x++)
                {
                    var mx = x - rect.Left;
                    if (mx < 0 || mx >= w) continue;
                    mask[my * w + mx] = 255;
                    any = true;
                }
            }

            if (x0 == x1 && y0 == y1) break;
            var e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
        return any;
    }

    private static SKRectI StampSegment(SKPoint a, SKPoint b, MaskSurface target, BrushSettings settings,
        MaskSurface? clip, SKRectI? bounds)
    {
        var radius = Math.Max(0.5f, settings.Radius);
        var hardness = Math.Clamp(settings.Hardness, 0f, 1f);

        var left = (int)MathF.Floor(Math.Min(a.X, b.X) - radius - 1f);
        var top = (int)MathF.Floor(Math.Min(a.Y, b.Y) - radius - 1f);
        var right = (int)MathF.Ceiling(Math.Max(a.X, b.X) + radius + 1f);
        var bottom = (int)MathF.Ceiling(Math.Max(a.Y, b.Y) + radius + 1f);
        var rect = new SKRectI(left, top, right, bottom);
        if (bounds is { } limit) rect = SKRectI.Intersect(rect, limit);
        if (rect.Width <= 0 || rect.Height <= 0) return SKRectI.Empty;

        var w = rect.Width;
        var h = rect.Height;
        var pool = ArrayPool<byte>.Shared;
        var mask = pool.Rent(w * h);
        try
        {
            if (settings.Aliased)
            {
                if (!StampAliased(a, b, radius, rect, mask)) return SKRectI.Empty;
                StampMax(target,
                    new ReadOnlySpan<byte>(mask, 0, w * h), w, h, new SKPointI(rect.Left, rect.Top), clip, bounds);
                return rect;
            }

            var abx = b.X - a.X;
            var aby = b.Y - a.Y;
            var len2 = abx * abx + aby * aby;
            var any = false;

            for (var y = 0; y < h; y++)
            {
                var py = rect.Top + y + 0.5f;
                var row = y * w;
                for (var x = 0; x < w; x++)
                {
                    var px = rect.Left + x + 0.5f;
                    // 點到線段的距離
                    float dx, dy;
                    if (len2 <= 1e-6f)
                    {
                        dx = px - a.X;
                        dy = py - a.Y;
                    }
                    else
                    {
                        var t = ((px - a.X) * abx + (py - a.Y) * aby) / len2;
                        t = Math.Clamp(t, 0f, 1f);
                        dx = px - (a.X + abx * t);
                        dy = py - (a.Y + aby * t);
                    }
                    var d = MathF.Sqrt(dx * dx + dy * dy);
                    var c = Coverage(d, radius, hardness);
                    var value = (byte)(c * 255f + 0.5f);
                    mask[row + x] = value;
                    any |= value != 0;
                }
            }

            if (!any) return SKRectI.Empty;
            StampMax(target, new ReadOnlySpan<byte>(mask, 0, w * h), w, h, new SKPointI(rect.Left, rect.Top), clip, bounds);
            return rect;
        }
        finally
        {
            pool.Return(mask);
        }
    }

    /// <summary>
    /// 以「取大值」把 dab 遮罩蓋上（wash 語意：同筆劃重疊不會加深）。
    /// dab 為 dabW×dabH 的 8-bit 覆蓋度，左上角放在 topLeft（doc 座標）。
    /// clip 非 null 時逐像素乘上其覆蓋度（選取遮罩裁切）。
    /// </summary>
    public static void StampMax(MaskSurface target, ReadOnlySpan<byte> dab, int dabW, int dabH, SKPointI topLeft,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        var dabRect = SKRectI.Create(topLeft.X, topLeft.Y, dabW, dabH);
        if (bounds is { } limit)
        {
            dabRect = SKRectI.Intersect(dabRect, limit);
            if (dabRect.Width <= 0 || dabRect.Height <= 0) return;
        }
        Span<byte> clipped = dabW <= 1024 ? stackalloc byte[Math.Max(1, dabW)] : new byte[dabW];

        foreach (var idx in TileIndex.CoveringRect(dabRect))
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, dabRect);
            if (inter.Width <= 0 || inter.Height <= 0) continue;

            MaskTile? clipTile = null;
            if (clip != null)
            {
                clipTile = clip.GetForRead(idx);
                if (clipTile == null) continue; // 選取外 → 全部裁掉
            }

            var tile = target.GetForWrite(idx);
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                var srcRow = dab.Slice((y - topLeft.Y) * dabW + (inter.Left - topLeft.X), inter.Width);
                var dstRow = tile.Alpha.AsSpan((y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left), inter.Width);

                if (clipTile != null)
                {
                    var clipRow = clipTile.Alpha.AsSpan((y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left), inter.Width);
                    var tmp = clipped[..inter.Width];
                    for (var i = 0; i < inter.Width; i++)
                        tmp[i] = (byte)(srcRow[i] * clipRow[i] / 255);
                    MaxBlend(tmp, dstRow);
                }
                else
                {
                    MaxBlend(srcRow, dstRow);
                }
            }
        }

        target.ExtendBounds(dabRect);
    }

    private static void MaxBlend(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (var i = 0; i < src.Length; i++)
            if (src[i] > dst[i]) dst[i] = src[i];
    }
}

/// <summary>沿著軌跡以固定間距落章的位置（去背筆與反向橡皮擦共用：間距 = 半徑/4，最少 1px）。</summary>
internal static class ScalarDabs
{
    public static IEnumerable<SKPoint> Along(IEnumerable<SKPoint> path, float radius)
    {
        var spacing = Math.Max(1f, Math.Max(0.5f, radius) * 0.25f);
        SKPoint? previous = null;
        var carry = 0f;
        foreach (var p in path)
        {
            if (previous is not { } last)
            {
                previous = p;
                yield return p;
                continue;
            }
            var dx = p.X - last.X;
            var dy = p.Y - last.Y;
            var len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3f) continue;

            var t = spacing - carry;
            while (t <= len)
            {
                yield return new SKPoint(last.X + dx * (t / len), last.Y + dy * (t / len));
                t += spacing;
            }
            carry = len - (t - spacing);
            previous = p;
        }
    }
}

/// <summary>去背筆；擦除量累積在 <see cref="Mask"/>。</summary>
internal sealed class ScalarBackgroundEraser(RasterLayer layer, BackgroundEraserSettings settings, SKColor foreground,
    MaskSurface? clip, SKRectI bounds)
{
    public MaskSurface Mask { get; } = new();

    private SKColor? _sampled;

    public void Stroke(IReadOnlyList<SKPoint> path)
    {
        _sampled = settings.Sampling == BackgroundSampling.Once ? SampleAt(layer, path[0]) : null;
        foreach (var center in ScalarDabs.Along(path, settings.Radius)) Dab(center);
    }

    /// <summary>讀 doc 座標處的圖層顏色（反 premul）；透明回傳 null。</summary>
    private static unsafe SKColor? SampleAt(RasterLayer layer, SKPoint doc)
    {
        var x = (int)MathF.Floor(doc.X) - layer.Offset.X;
        var y = (int)MathF.Floor(doc.Y) - layer.Offset.Y;
        var tile = layer.Surface.GetTileForRead(new TileIndex(x >> 8, y >> 8));
        if (tile == null) return null;
        var px = ((uint*)tile.Pixels)[((y & 255) << 8) | (x & 255)];
        return Unpremul(px);
    }

    /// <summary>premul BGRA → 直接色（alpha 0 → null）。</summary>
    private static SKColor? Unpremul(uint px)
    {
        var a = (int)(px >> 24);
        if (a == 0) return null;
        var b = (int)(px & 0xFF) * 255 / a;
        var g = (int)((px >> 8) & 0xFF) * 255 / a;
        var r = (int)((px >> 16) & 0xFF) * 255 / a;
        return new SKColor((byte)Math.Min(r, 255), (byte)Math.Min(g, 255), (byte)Math.Min(b, 255), (byte)a);
    }

    /// <summary>單個 dab：以中心熱點顏色為背景色，計算圈內每個像素的擦除量並蓋進 <see cref="Mask"/>。</summary>
    private unsafe void Dab(SKPoint center)
    {
        var bg = settings.Sampling == BackgroundSampling.Once ? _sampled : SampleAt(layer, center);
        if (bg is not { } background) return; // 熱點在透明處：沒有背景色可取，不擦

        var radius = Math.Max(0.5f, settings.Radius);
        var hardness = Math.Clamp(settings.Hardness, 0f, 1f);
        var tol = Math.Max(1f, settings.Tolerance);
        var soft = Math.Clamp(settings.Softness, 0f, 1f);
        var fadeEnd = tol * (1f + soft * 2f); // 柔邊 100% = 漸層帶延伸到 3 倍容許度

        var left = (int)MathF.Floor(center.X - radius - 1f);
        var top = (int)MathF.Floor(center.Y - radius - 1f);
        var right = (int)MathF.Ceiling(center.X + radius + 1f);
        var bottom = (int)MathF.Ceiling(center.Y + radius + 1f);
        var rect = SKRectI.Intersect(new SKRectI(left, top, right, bottom), bounds);
        if (rect.Width <= 0 || rect.Height <= 0) return;

        var w = rect.Width;
        var h = rect.Height;
        var pool = ArrayPool<byte>.Shared;
        var mask = pool.Rent(w * h);
        var weight = pool.Rent(w * h); // 色差權重（連續限制的 flood 用）
        try
        {
            var protect = settings.ProtectForeground;
            var fg = foreground;
            // 背景→前景色軸（保護前景色時的單軸 alpha 估計）
            float axR = fg.Red - background.Red, axG = fg.Green - background.Green, axB = fg.Blue - background.Blue;
            var axLen2 = axR * axR + axG * axG + axB * axB;
            var useAxis = protect && axLen2 > tol * tol; // 前景色與背景色太接近時退化成純容許度

            var reader = new PixelReader(layer.Surface);
            var off = layer.Offset;
            var any = false;

            for (var y = 0; y < h; y++)
            {
                var row = y * w;
                for (var x = 0; x < w; x++)
                {
                    var px = reader.Get(rect.Left + x - off.X, rect.Top + y - off.Y);
                    var a = (int)(px >> 24);
                    if (a == 0) { weight[row + x] = 0; continue; }

                    // 反 premul 後的 RGB
                    var b = (int)(px & 0xFF) * 255 / a;
                    var g = (int)((px >> 8) & 0xFF) * 255 / a;
                    var r = (int)((px >> 16) & 0xFF) * 255 / a;

                    float dr = r - background.Red, dg = g - background.Green, db = b - background.Blue;
                    var dist = MathF.Sqrt((dr * dr + dg * dg + db * db) / 3f); // 0..255

                    float erase;
                    if (dist <= tol) erase = 1f;
                    else if (dist < fadeEnd)
                    {
                        var t = (dist - tol) / (fadeEnd - tol);
                        erase = 1f - t * t * (3f - 2f * t);
                    }
                    else erase = 0f;

                    if (protect)
                    {
                        float fr = r - fg.Red, fgd = g - fg.Green, fb = b - fg.Blue;
                        var distF = MathF.Sqrt((fr * fr + fgd * fgd + fb * fb) / 3f);
                        // 與前景色相近（且比背景色更近）→ 保護；容許度開很大時背景本身仍要擦得掉
                        if (distF <= tol && distF < dist) erase = 0f;
                        else if (useAxis)
                        {
                            // 投影到背景→前景軸：0 = 純背景、1 = 純前景；擦除量取兩者較嚴格的
                            var proj = Math.Clamp((dr * axR + dg * axG + db * axB) / axLen2, 0f, 1f);
                            erase = Math.Min(erase, 1f - proj);
                        }
                    }
                    weight[row + x] = (byte)(erase * 255f + 0.5f);
                }
            }

            if (settings.Contiguous)
                KeepConnected(weight, w, h,
                    (int)MathF.Floor(center.X) - rect.Left, (int)MathF.Floor(center.Y) - rect.Top);

            for (var y = 0; y < h; y++)
            {
                var py = rect.Top + y + 0.5f;
                var row = y * w;
                for (var x = 0; x < w; x++)
                {
                    var wgt = weight[row + x];
                    if (wgt == 0) { mask[row + x] = 0; continue; }
                    var px = rect.Left + x + 0.5f;
                    var ddx = px - center.X;
                    var ddy = py - center.Y;
                    var c = ScalarBrushEngine.Coverage(MathF.Sqrt(ddx * ddx + ddy * ddy), radius, hardness);
                    var value = (byte)(c * wgt + 0.5f);
                    mask[row + x] = value;
                    any |= value != 0;
                }
            }

            if (any)
                ScalarBrushEngine.StampMax(Mask, new ReadOnlySpan<byte>(mask, 0, w * h), w, h,
                    new SKPointI(rect.Left, rect.Top), clip, bounds);
        }
        finally
        {
            pool.Return(mask);
            pool.Return(weight);
        }
    }

    /// <summary>只保留與 (sx, sy) 四連通相連的非零權重（dab 範圍內的小 flood）。</summary>
    public static void KeepConnected(byte[] weight, int w, int h, int sx, int sy)
    {
        if (sx < 0 || sy < 0 || sx >= w || sy >= h || weight[sy * w + sx] == 0)
        {
            Array.Clear(weight, 0, w * h);
            return;
        }
        var pool = ArrayPool<bool>.Shared;
        var seen = pool.Rent(w * h);
        var stack = ArrayPool<int>.Shared.Rent(w * h);
        try
        {
            Array.Clear(seen, 0, w * h);
            var sp = 0;
            stack[sp++] = sy * w + sx;
            seen[sy * w + sx] = true;
            while (sp > 0)
            {
                var i = stack[--sp];
                var x = i % w;
                var y = i / w;
                if (x > 0) Push(i - 1);
                if (x < w - 1) Push(i + 1);
                if (y > 0) Push(i - w);
                if (y < h - 1) Push(i + w);
            }
            for (var i = 0; i < w * h; i++)
                if (!seen[i]) weight[i] = 0;

            void Push(int j)
            {
                if (seen[j] || weight[j] == 0) return;
                seen[j] = true;
                stack[sp++] = j;
            }
        }
        finally
        {
            pool.Return(seen);
            ArrayPool<int>.Shared.Return(stack);
        }
    }

    /// <summary>圖層像素讀取器（圖層座標），快取最後命中的 tile。</summary>
    private unsafe struct PixelReader(TileSurface surface)
    {
        private int _tx = int.MinValue, _ty = int.MinValue;
        private uint* _pixels;

        public uint Get(int x, int y)
        {
            var tx = x >> 8;
            var ty = y >> 8;
            if (tx != _tx || ty != _ty)
            {
                _tx = tx; _ty = ty;
                var tile = surface.GetTileForRead(new TileIndex(tx, ty));
                _pixels = tile == null ? null : (uint*)tile.Pixels;
            }
            return _pixels == null ? 0 : _pixels[((y & 255) << 8) | (x & 255)];
        }
    }
}

/// <summary>反向橡皮擦。</summary>
internal static class ScalarRestore
{
    /// <summary>沿著 path 把 <paramref name="pixels"/> 混回 <paramref name="original"/>；兩份都是 area（文件座標）那一塊。</summary>
    public static void Stroke(uint[] pixels, uint[] original, SKRectI area, IEnumerable<SKPoint> path,
        BrushSettings settings, SelectionMask? selection, SKRectI bounds)
    {
        var radius = Math.Max(0.5f, settings.Radius);
        foreach (var center in ScalarDabs.Along(path, radius))
        {
            var rect = SKRectI.Intersect(bounds, new SKRectI(
                (int)MathF.Floor(center.X - radius - 1f), (int)MathF.Floor(center.Y - radius - 1f),
                (int)MathF.Ceiling(center.X + radius + 1f), (int)MathF.Ceiling(center.Y + radius + 1f)));
            for (var y = rect.Top; y < rect.Bottom; y++)
            for (var x = rect.Left; x < rect.Right; x++)
            {
                var dx = x + 0.5f - center.X;
                var dy = y + 0.5f - center.Y;
                var coverage = ScalarBrushEngine.Coverage(MathF.Sqrt(dx * dx + dy * dy), radius, settings.Hardness) * settings.Opacity;
                if (selection != null) coverage *= selection.CoverageAt(x, y) / 255f;
                if (coverage <= 0f) continue;
                var i = (y - area.Top) * area.Width + (x - area.Left);
                pixels[i] = Lerp(pixels[i], original[i], coverage);
            }
        }
    }

    /// <summary>premul BGRA 的逐通道內插（t = 1 完全回到基準）。</summary>
    private static uint Lerp(uint from, uint to, float t)
    {
        if (t >= 1f) return to;
        uint result = 0;
        for (var shift = 0; shift < 32; shift += 8)
        {
            var a = (int)((from >> shift) & 0xFF);
            var b = (int)((to >> shift) & 0xFF);
            var v = (uint)(a + (b - a) * t + 0.5f);
            result |= Math.Min(v, 255u) << shift;
        }
        return result;
    }
}
