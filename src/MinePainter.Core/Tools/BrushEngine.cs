using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

public sealed record BrushSettings
{
    public float Radius { get; set; } = 4f;        // doc px（直徑 8）
    public float Hardness { get; set; } = 0.8f;    // 0..1
    public float Opacity { get; set; } = 1f;       // 0..1（整劃）
    public float Smoothing { get; set; } = 50f;    // 0..100 手抖穩定強度（螢幕空間，見 BrushEngine）

    /// <summary>
    /// 鉛筆模式：關掉反鋸齒，走整數像素（Bresenham）＋方形筆尖，每格不是全滿就是全空。
    /// 像素繪圖（Minecraft 材質）要的是這個 —— 一般筆刷的次像素覆蓋會在邊緣留半透明。
    /// </summary>
    public bool Aliased { get; set; }
}

/// <summary>
/// 膠囊（capsule）筆刷：每一段輸入線段解析地蓋一個「兩端圓頭的線段」覆蓋度，
/// 相鄰段以 max 合成 = 圓角接合的折線（等同 paint.net 用幾何路徑描邊的結果）。
/// 沒有 dab 間距、沒有整數吸附，邊緣是連續的次像素面積覆蓋，不會抖動也不會出現扇貝邊。
/// 產出寫進 StrokeBuffer 的遮罩；顏色與不透明度在合成/commit 時才套用。
///
/// 輸入端另做兩層平滑，解決「畫布縮小時畫的線放大看是樓梯」的問題
/// （滑鼠是整數螢幕像素，縮到 25% 時每一步就是 4 個文件像素）：
/// 1. 手抖穩定（<see cref="Stabilize"/>，可調強度）：兩段式濾波，
///    先拉繩（lazy brush：筆尖被長度 L 的繩子拉著走，繩長內的晃動不落筆），
///    再距離域指數平滑（每前進一步以 1−e^(−step/L) 的比例追上）。
///    兩段各自只有 L 的固定滯後、與速度無關；對垂直行進方向的手抖衰減遠強於單段或方框平均
///    （方框平均會共振：窗長剛好等於手抖週期才有效）。
/// 2. 路徑窗移動平均（<see cref="SmoothingWindow"/>）：控制點 = 最近一小段路徑內採樣的平均，
///    專門吃掉整數螢幕座標造成的樓梯；窗只有三個螢幕像素，快速揮筆時自然退化成不平滑。
/// 3. 向心 Catmull-Rom 曲線：筆劃沿通過控制點的平滑曲線蓋章，而不是直線折線。
///    曲線段要等下一個點進來才能定形，所以落筆比游標晚一個採樣；PointerUp 用 EndStroke 補完。
/// </summary>
public sealed class BrushEngine
{
    private readonly List<SKPoint> _points = new(8); // 平滑後的控制點（只留最後幾個）
    private readonly List<SKPoint> _raw = new(16);   // 路徑窗內的（穩定後）採樣
    private readonly List<SKPoint> _path = new(64);  // 已定形、還沒蓋章的折線頂點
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
    public SKRectI BeginStroke(SKPoint p, StrokeBuffer buffer, BrushSettings settings,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        _points.Clear();
        _raw.Clear();
        _points.Add(p);
        _raw.Add(p);
        _rope = _ema = _lastInput = p;
        _active = true;
        return Stamp(p, p, buffer, settings, clip, bounds);
    }

    /// <summary>延續一劃到新採樣點；回傳本次實際蓋章的 dirty 範圍（可能為 Empty）。</summary>
    public SKRectI ContinueStroke(SKPoint p, StrokeBuffer buffer, BrushSettings settings,
        MaskSurface? clip = null, SKRectI? bounds = null) =>
        ContinueStroke([new ToolPointerEvent(p, 1f)], buffer, settings, clip, bounds);

    /// <summary>
    /// 延續一劃，一次吃下攢在一起的採樣點（高回報率的滑鼠、或介面卡過一下）。
    /// 每一點都照樣經過平滑；超過一點時，幾乎成一直線的短段會併著蓋（見 <see cref="StampPath"/>）。
    /// </summary>
    public SKRectI ContinueStroke(ReadOnlySpan<ToolPointerEvent> points, StrokeBuffer buffer, BrushSettings settings,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        if (!_active) return SKRectI.Empty;
        foreach (var e in points)
        {
            if (_lastInput == e.DocPosition) continue;
            var stabilized = StabilizeInput(e.DocPosition);
            if (_raw[^1] == stabilized) continue;
            AddControlPoint(Smooth(stabilized), settings);
        }
        return StampPath(points.Length > 1, buffer, settings, clip, bounds);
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
    public SKRectI EndStroke(SKPoint p, StrokeBuffer buffer, BrushSettings settings,
        MaskSurface? clip = null, SKRectI? bounds = null)
    {
        if (!_active) return SKRectI.Empty;
        _active = false;

        AddControlPoint(p, settings);

        // 尾段 P[n-2] → P[n-1]：P[n] 用 P[n-1] 往前反射
        var n = _points.Count;
        if (n >= 2)
        {
            var p0 = n >= 3 ? _points[n - 3] : Reflect(_points[n - 2], _points[n - 1]);
            var p1 = _points[n - 2];
            var p2 = _points[n - 1];
            var p3 = Reflect(p2, p1);
            AppendCurve(p0, p1, p2, p3, settings);
        }
        _points.Clear();
        _raw.Clear();
        return StampPath(merge: false, buffer, settings, clip, bounds);
    }

    private void AddControlPoint(SKPoint p, BrushSettings settings)
    {
        if (_points.Count > 0 && _points[^1] == p) return;
        _points.Add(p);
        if (_points.Count > 4) _points.RemoveAt(0);

        // 有 P[n-3], P[n-2], P[n-1] 三點後才能定出 P[n-3] → P[n-2]（前一點若不存在用反射）
        var n = _points.Count;
        if (n < 3) return;
        var p1 = _points[n - 3];
        var p2 = _points[n - 2];
        var p0 = n >= 4 ? _points[n - 4] : Reflect(p1, p2);
        var p3 = _points[n - 1];
        AppendCurve(p0, p1, p2, p3, settings);
    }

    /// <summary>a 相對 b 的反射點（a − (b − a)），當作曲線端點的虛擬鄰居，讓端點切線順著線段方向。</summary>
    private static SKPoint Reflect(SKPoint a, SKPoint b) => new(a.X * 2f - b.X, a.Y * 2f - b.Y);

    private static SKRectI Union(SKRectI a, SKRectI b) =>
        a.IsEmpty ? b : b.IsEmpty ? a : SKRectI.Union(a, b);

    /// <summary>
    /// 把向心 Catmull-Rom 曲線 P1→P2 切成短直段（每段約 radius/4，最少 1px）接到 _path 後面；
    /// 前一段曲線就停在 P1，所以同一批的曲線首尾相接。
    /// </summary>
    private void AppendCurve(SKPoint p0, SKPoint p1, SKPoint p2, SKPoint p3, BrushSettings settings)
    {
        if (_path.Count == 0) _path.Add(p1);
        var chord = SKPoint.Distance(p1, p2);
        var step = Math.Max(1f, Math.Max(0.5f, settings.Radius) * 0.25f);
        var pieces = (int)Math.Clamp(MathF.Ceiling(chord / step), 1, 64);

        // 向心參數化（alpha = 0.5）：採樣不等距也不會打結或超調
        var t0 = 0f;
        var t1 = t0 + Knot(p0, p1);
        var t2 = t1 + Knot(p1, p2);
        var t3 = t2 + Knot(p2, p3);

        for (var i = 1; i < pieces; i++)
            _path.Add(CatmullRom(p0, p1, p2, p3, t0, t1, t2, t3, t1 + (t2 - t1) * i / pieces));
        _path.Add(p2);
    }

    /// <summary>
    /// 沿 _path 一段一段蓋章；相鄰短段以 max 合成，接合處不留痕。
    ///
    /// <paramref name="merge"/>：中間的頂點離直線都不到千分之一個半徑時併成一段蓋。介面卡 200 ms 之後
    /// 會一次補來上百個點，大半徑一點一章的話，補的這一下自己又卡一次。這是唯一與「一點一章」不同的地方：
    /// 筆劃輪廓最多差千分之一個半徑，而且只在一批帶著好幾個點時才發生。
    /// </summary>
    private SKRectI StampPath(bool merge, StrokeBuffer buffer, BrushSettings settings,
        MaskSurface? clip, SKRectI? bounds)
    {
        const int maxMerged = 32; // 每多併一點就要重看整段，沒有上限會變成平方
        merge &= !settings.Aliased; // 鉛筆走的是整數格，換一條直線就是換一排格子
        var dirty = SKRectI.Empty;
        for (int from = 0, to; from < _path.Count - 1; from = to)
        {
            to = from + 1;
            while (merge && to < _path.Count - 1 && to - from < maxMerged && IsStraight(from, to + 1, settings.Radius * 0.001f))
                to++;
            dirty = Union(dirty, Stamp(_path[from], _path[to], buffer, settings, clip, bounds));
        }
        _path.Clear();
        return dirty;
    }

    /// <summary>from 與 to 之間的頂點，離兩端連成的線段是不是都不超過 tolerance。</summary>
    private bool IsStraight(int from, int to, float tolerance)
    {
        var a = _path[from];
        var (abx, aby) = (_path[to].X - a.X, _path[to].Y - a.Y);
        var len2 = Math.Max(abx * abx + aby * aby, 1e-6f);
        for (var i = from + 1; i < to; i++)
        {
            var (px, py) = (_path[i].X - a.X, _path[i].Y - a.Y);
            var t = Math.Clamp((px * abx + py * aby) / len2, 0f, 1f);
            var (dx, dy) = (px - abx * t, py - aby * t);
            if (dx * dx + dy * dy > tolerance * tolerance) return false;
        }
        return true;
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

    /// <summary>蓋一段兩端圓頭的線段（鉛筆模式是方形筆尖走整數格）。</summary>
    private static SKRectI Stamp(SKPoint a, SKPoint b, StrokeBuffer buffer, BrushSettings settings,
        MaskSurface? clip, SKRectI? bounds)
    {
        var tip = new Capsule(a, b, settings.Radius, settings.Hardness);
        var rect = bounds is { } limit ? SKRectI.Intersect(tip.Bounds, limit) : tip.Bounds;
        if (rect.Width <= 0 || rect.Height <= 0) return SKRectI.Empty;
        return settings.Aliased
            ? BrushRaster.StampAliased(buffer.Mask, a, b, settings.Radius, rect, clip)
            : BrushRaster.Stamp(buffer.Mask, tip, rect, clip);
    }
}
