using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MinePainter.Core.Compositing;
using static System.Runtime.Intrinsics.Vector256;

namespace MinePainter.Core.Tools;

/// <summary>疊上去的位置：下面的座標 = Scale × 上面的座標 + (X, Y)。</summary>
internal readonly record struct AlignFit(double Scale, double X, double Y);

/// <summary>
/// 自動對位的演算法：上面那張（通常去過背）要縮放多少、搬到哪裡，內容才會跟下面重合。
///
/// 比的是每一格「邊緣朝哪個方向」（強度壓成 0..1）而不是顏色：下面那張調過亮度對比、壓過 JPEG 都還認得，
/// 被字塊蓋住的地方頂多沒有得分，不會把答案拉走。透明與半透明（去背的邊、髮絲）的格子不參與。
///
/// 1. 粗搜：一串等比縮放，每一個用 FFT 一次算完所有位移的帶遮罩正規化相關。
/// 2. 收斂：格距一路減半，每一層解幾次加權最小平方（縮放、位移、亮度增益與偏移），對不上的格子逐趟降權。
/// 3. 每一層都重新打分數，採用「還及格的最細那一層」。一層都不及格＝下面沒有這張圖。
/// </summary>
internal static class AutoAlignSolver
{
    /// <summary>粗搜的格網上限；再大只有很小的主體才用得到，時間卻是四倍。</summary>
    private const int MaxGrid = 512;

    /// <summary>候選的位置與它收斂到哪裡了。</summary>
    private sealed class Match
    {
        public double Scale, X, Y;

        /// <summary>下一輪的格距與最細的格距（上面那張的座標）。</summary>
        public double Pitch, Finest;

        /// <summary>分數 ÷ 及格分數。</summary>
        public double Merit;

        /// <summary>下面 ≈ Gain × 上面 + Offset；殘差超過 Limit 的格子不算數。一層傳一層，不必每次從頭估。</summary>
        public float Gain = 1, Offset, Limit = float.MaxValue;

        public AlignFit? Trusted;
    }

    /// <summary>每一格的邊緣：方向 × 份量、份量（0..1）、能量（份量 × 強度平方）。</summary>
    private sealed class Edges(int length)
    {
        public readonly float[] X = new float[length];
        public readonly float[] Y = new float[length];
        public readonly float[] Weight = new float[length];
        public readonly float[] Energy = new float[length];

        public void Clear(int count)
        {
            foreach (var plane in new[] { X, Y, Weight, Energy }) Array.Clear(plane, 0, count);
        }
    }

    /// <param name="guess">已經有根據的答案：只驗證、微調它，不搜。</param>
    /// <returns>找不到可信的位置就回 null。</returns>
    public static AlignFit? Solve(AlignImage top, AlignImage below, AlignFit? guess = null)
    {
        List<Match> matches = guess is { } fit ? [Start(top, below, fit, top.Long / 192)] : Search(top, below);
        foreach (var keep in new[] { 4, 1 })
        {
            Parallel.ForEach(matches, BackgroundCores.Options(), m => Refine(m, top, below));
            // 採信過的優先：還在大步移動的那個分數可能更高，選了它最後卻什麼都拿不出來
            matches = matches.OrderByDescending(m => m.Trusted != null).ThenByDescending(m => m.Merit).Take(keep).ToList();
        }
        if (matches.Count == 0) return null;
        while (Refine(matches[0], top, below)) { }
        return matches[0].Trusted;
    }

    /// <summary>
    /// 及格分數。相疊的格子愈少，不相干的圖碰巧像的機會愈大，門檻就愈高。
    /// 兩個數字是量出來的：五百多對互不相干的圖裡最像的一對，只有及格分數的 0.86。
    /// 改了分數的算法、比對的東西或粗搜的範圍，都要重量一次。
    /// </summary>
    private static double Needed(double cells) => 0.23 + 11.5 / Math.Sqrt(Math.Max(cells, 1));

    /// <summary>裝得下 length 格，而且去掉左右各一格之後是 8 的倍數（邊緣那圈沒有完整的鄰居，本來就不算）。</summary>
    private static int Cells(double length) => 8 * Math.Max(1, (int)Math.Ceiling((length - 2) / 8)) + 2;

    // ---- 粗搜 ----

    private static List<Match> Search(AlignImage top, AlignImage below)
    {
        // 以「兩張的長邊一樣長」為 1：主體通常只佔整張照片的一部分，所以往小的那邊找得多
        var even = below.Long / top.Long;
        var scales = new List<double>();
        for (var ratio = 0.03; ratio <= 2;)
        {
            scales.Add(ratio * even);
            // 縮放差一步，邊緣最多錯開兩格左右，相關的峰還在
            var cells = Math.Min(ratio, 1) * below.Long / GridFor(top, below, ratio * even).Pitch;
            ratio *= 1 + Math.Clamp(4 / cells, 0.04, 0.1);
        }

        var found = new List<Match>();
        Parallel.For(0, scales.Count, BackgroundCores.Options(),
            () => (Top: new Edges(MaxGrid * MaxGrid), Below: new Edges(MaxGrid * MaxGrid)),
            (i, _, bench) =>
            {
                var peaks = SearchScale(top, below, scales[i], bench.Top, bench.Below);
                lock (found) found.AddRange(peaks);
                return bench;
            },
            _ => { });

        // 相鄰的幾個縮放會找到同一個地方，一個地方只留分數最高的
        var kept = new List<Match>();
        foreach (var match in found.OrderByDescending(m => m.Merit))
        {
            if (kept.Count == 24) break;
            if (!kept.Any(k => SamePlace(k, match, top))) kept.Add(match);
        }
        return kept;
    }

    private static bool SamePlace(Match a, Match b, AlignImage top)
    {
        var area = top.Finest;
        var x = area.Left + area.Width * area.Pitch / 2;
        var y = area.Top + area.Height * area.Pitch / 2;
        var reach = 0.1 * top.Long * Math.Max(a.Scale, b.Scale);
        return Math.Abs(Math.Log(a.Scale / b.Scale)) < 0.12 &&
               Math.Abs(a.Scale * x + a.X - b.Scale * x - b.X) < reach &&
               Math.Abs(a.Scale * y + a.Y - b.Scale * y - b.Y) < reach;
    }

    /// <summary>
    /// 粗搜這個縮放要用多大的格網、多粗的格距（下面那張的座標）。
    /// 兩張錯開到只剩一角相疊也要裝得下，不然 FFT 的環狀相關會繞回來混在一起。
    /// </summary>
    private static (int Size, double Pitch) GridFor(AlignImage top, AlignImage below, double scale)
    {
        AlignPlane t = top.Finest, b = below.Finest;
        double tw = t.Width * t.Pitch * scale, th = t.Height * t.Pitch * scale;
        double bw = b.Width * b.Pitch, bh = b.Height * b.Pitch;
        var span = Math.Max(bw + tw, bh + th);
        var smaller = Math.Sqrt(Math.Min(tw * th, bw * bh));
        var finest = Math.Max(b.Pitch, t.Pitch * scale); // 比原圖還細沒有意義
        var size = 128;
        while (size < MaxGrid && span / (size - 12) > finest && smaller * (size - 12) / span < 40) size *= 2;
        return (size, Math.Max(span / (size - 12), finest));
    }

    private static List<Match> SearchScale(AlignImage top, AlignImage below, double scale, Edges topEdges, Edges belowEdges)
    {
        var (size, pitch) = GridFor(top, below, scale);
        AlignPlane t = top.Finest, b = below.Finest;
        var small = top.Resample(t.Left, t.Top, pitch / scale,
            Cells(t.Width * t.Pitch * scale / pitch), Cells(t.Height * t.Pitch * scale / pitch));
        var large = below.Resample(b.Left, b.Top, pitch,
            Cells(b.Width * b.Pitch / pitch), Cells(b.Height * b.Pitch / pitch));
        topEdges.Clear(size * size);
        belowEdges.Clear(size * size);
        var (energy, area) = Describe(small, topEdges, size);
        Describe(large, belowEdges, size);

        var matches = new List<Match>();
        if (energy <= 0) return matches; // 平塗：沒有東西可以比
        Correlate(topEdges, belowEdges, size, small.Width, large.Width);

        // 只碰到一小角的相疊分數不可靠：分母固定墊上一份「整張都疊到」的能量
        var floor = (float)(0.6 * energy * 2 * size * size);
        var peaks = new float[size];
        RowPeaks(topEdges, size, floor, peaks);
        double Score(int i) => topEdges.X[i] / (topEdges.Y[i] + floor);
        for (var rank = 0; rank < 3; rank++)
        {
            var row = Array.IndexOf(peaks, peaks.Max());
            if (peaks[row] <= 0) break;
            var column = 0;
            for (var x = 1; x < size; x++)
                if (Score(row * size + x) > Score(row * size + column)) column = x;

            var right = (column < large.Width ? column : column - size) * pitch;
            var down = (row < large.Height ? row : row - size) * pitch;
            var match = Start(top, below,
                new AlignFit(scale, b.Left + right - scale * t.Left, b.Top + down - scale * t.Top), pitch / scale);
            match.Merit = 2.6 * peaks[row] / Needed(area);
            matches.Add(match);

            var near = Math.Max(4, small.Height / 8); // 同一座峰的旁邊幾列不算第二名
            for (var y = row - near; y <= row + near; y++) peaks[(y + size) % size] = 0;
        }
        return matches;
    }

    /// <summary>
    /// 每一個位移的「一致程度」與「兩邊能量和」，寫回 <paramref name="t"/> 的 X 與 Y（都放大了 2·size² 倍）。
    /// 四張實數圖兩兩併成複數一起轉；兩個結果都只要實部，也併成同一次反轉。
    /// </summary>
    private static void Correlate(Edges t, Edges b, int size, int topColumns, int belowColumns)
    {
        AutoAlignFft.Transform(t.X, t.Y, size, topColumns, inverse: false);
        AutoAlignFft.Transform(t.Weight, t.Energy, size, topColumns, inverse: false);
        AutoAlignFft.Transform(b.X, b.Y, size, belowColumns, inverse: false);
        AutoAlignFft.Transform(b.Energy, b.Weight, size, belowColumns, inverse: false);
        MultiplyConjugate(t.X, t.Y, b.X, b.Y, size * size);
        MultiplyConjugate(t.Weight, t.Energy, b.Energy, b.Weight, size * size);
        KeepRealParts(t.X, t.Y, t.Weight, t.Energy, size);
        AutoAlignFft.Transform(t.X, t.Y, size, size, inverse: true);
    }

    /// <summary>a ← conj(a) × b。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void MultiplyConjugate(float[] ar, float[] ai, float[] br, float[] bi, int count)
    {
        fixed (float* pr = ar, pi = ai, qr = br, qi = bi)
        {
            for (var i = 0; i < count; i += 8)
            {
                Vector256<float> a = Load(pr + i), b = Load(pi + i), c = Load(qr + i), d = Load(qi + i);
                (a * c + b * d).Store(pr + i);
                (a * d - b * c).Store(pi + i);
            }
        }
    }

    /// <summary>頻域的 a、b 換成 A + iB，其中 A、B 反轉之後是 a、b 各自的實部（兩倍）。寫回 a。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void KeepRealParts(float[] ar, float[] ai, float[] br, float[] bi, int size)
    {
        fixed (float* pr = ar, pi = ai, qr = br, qi = bi)
        {
            for (var v = 0; v <= size / 2; v++)
            for (var u = 0; u < size; u++)
            {
                var k = v * size + u;
                var m = ((size - v) & (size - 1)) * size + ((size - u) & (size - 1)); // 負頻率
                if (m < k) continue; // 跟另一半一起算過了
                float ak = pr[k], aik = pi[k], bk = qr[k], bik = qi[k];
                float am = pr[m], aim = pi[m], bm = qr[m], bim = qi[m];
                pr[k] = ak + am - bik + bim;
                pi[k] = aik - aim + bk + bm;
                pr[m] = ak + am - bim + bik;
                pi[m] = aim - aik + bk + bm;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void RowPeaks(Edges correlated, int size, float floor, float[] peaks)
    {
        fixed (float* agree = correlated.X, energy = correlated.Y)
        {
            for (var y = 0; y < size; y++)
            {
                var best = Vector256<float>.Zero;
                for (var i = y * size; i < (y + 1) * size; i += 8)
                    best = Max(best, Load(agree + i) / (Load(energy + i) + Create(floor)));
                peaks[y] = 0;
                for (var i = 0; i < 8; i++) peaks[y] = Math.Max(peaks[y], best[i]);
            }
        }
    }

    // ---- 邊緣 ----

    /// <summary>算出每一格的邊緣，寫進列寬 <paramref name="stride"/> 的陣列。</summary>
    /// <returns>總能量，以及份量加起來等於幾格。</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe (double Energy, double Area) Describe(AlignPlane plane, Edges to, int stride)
    {
        int w = plane.Width, h = plane.Height;
        double area = 0, slope = 0, total = 0;
        fixed (float* luma = plane.Luma, cover = plane.Cover, ex = to.X, ey = to.Y, weight = to.Weight, energy = to.Energy)
        {
            for (var y = 1; y < h - 1; y++)
            {
                Vector256<float> rowArea = Vector256<float>.Zero, rowSlope = Vector256<float>.Zero;
                for (var x = 1; x < w - 1; x += 8)
                {
                    var p = luma + y * w + x;
                    var gx = Load(p - w + 1) - Load(p - w - 1) + (Load(p + 1) - Load(p - 1)) * 2f + Load(p + w + 1) - Load(p + w - 1);
                    var gy = Load(p + w - 1) - Load(p - w - 1) + (Load(p + w) - Load(p - w)) * 2f + Load(p + w + 1) - Load(p - w + 1);
                    // 九格裡有一格看不清楚，這個斜率就是去背的邊或圖的邊界，不是內容
                    var q = cover + y * w + x;
                    var seen = Min(Min(Least(q - w), Least(q)), Least(q + w));
                    var part = Min(Max((seen - Create(0.8f)) * 5f, Vector256<float>.Zero), Vector256<float>.One);
                    var at = y * stride + x;
                    gx.Store(ex + at);
                    gy.Store(ey + at);
                    part.Store(weight + at);
                    rowArea += part;
                    rowSlope += part * Sqrt(gx * gx + gy * gy);
                }
                area += Sum(rowArea);
                slope += Sum(rowSlope);
            }

            // 強度壓成 0..1：比平均陡的都接近 1。加的那一小段（一階亮度）讓平塗處的雜訊不被放大成邊緣
            var soft = Create((float)(0.5 * slope / Math.Max(area, 1) + 8));
            for (var y = 1; y < h - 1; y++)
            {
                var rowEnergy = Vector256<float>.Zero;
                for (var at = y * stride + 1; at < y * stride + w - 1; at += 8)
                {
                    Vector256<float> gx = Load(ex + at), gy = Load(ey + at), part = Load(weight + at);
                    var squared = gx * gx + gy * gy;
                    var scale = Vector256<float>.One / (Sqrt(squared) + soft);
                    (gx * scale * part).Store(ex + at);
                    (gy * scale * part).Store(ey + at);
                    var cell = squared * scale * scale * part;
                    cell.Store(energy + at);
                    rowEnergy += cell;
                }
                total += Sum(rowEnergy);
            }
        }
        return (total, area);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<float> Least(float* p) => Min(Min(Load(p - 1), Load(p)), Load(p + 1));

    // ---- 收斂 ----

    /// <summary>候選從 <paramref name="pitch"/> 附近的格距開始，一路減半剛好停在最細那層。</summary>
    private static Match Start(AlignImage top, AlignImage below, AlignFit fit, double pitch)
    {
        // 到其中一張沒有更多細節為止；格子太多也只是慢，位置早就準了
        var finest = Math.Max(Math.Max(top.Finest.Pitch, below.Finest.Pitch / fit.Scale), top.Long / 1024);
        var halvings = Math.Max(0, Math.Round(Math.Log2(pitch / finest)));
        return new Match { Scale = fit.Scale, X = fit.X, Y = fit.Y, Pitch = finest * Math.Pow(2, halvings), Finest = finest };
    }

    /// <summary>在一種格距上收斂、打分數，然後把格距減半。已經做完最細那層就回 false。</summary>
    private static bool Refine(Match match, AlignImage top, AlignImage below)
    {
        if (match.Pitch < match.Finest) return false;
        var area = top.Finest;
        var w = Cells(area.Width * area.Pitch / match.Pitch);
        var h = Cells(area.Height * area.Pitch / match.Pitch);
        var plane = top.Resample(area.Left, area.Top, match.Pitch, w, h);
        Edges edges = new(w * h), seen = new(w * h);
        var (energy, _) = Describe(plane, edges, w);

        // 每一小塊各自有多一致；格子再細也只分成一百多塊，一塊太小就分不出是不是碰巧
        var block = 8 * Math.Max(1, Math.Max(w, h) / 128);
        var trust = new float[((w - 3) / block + 1) * ((h - 3) / block + 1)];
        var moved = double.MaxValue;
        var agreeing = 0.0;
        match.Merit = 0;
        match.Limit *= 2; // 格子細了雜訊也多，先放寬再收
        for (var round = 0; energy > 0; round++)
        {
            var ground = below.Resample(match.Scale * plane.Left + match.X, match.Scale * plane.Top + match.Y,
                match.Scale * match.Pitch, w, h);
            Describe(ground, seen, w);
            (match.Merit, agreeing) = Compare(edges, seen, w, h, energy, trust, block);
            if (round == 12 || moved < 0.02) break;
            if (Nudge(match, plane, ground, edges.Weight, seen.Weight, trust, block, out moved)) continue;
            match.Merit = 0;
            break;
        }
        // 還在大步移動的不算數：分數再高也只是路過
        if (match.Merit >= 1 && agreeing >= 0.4 && moved < 0.25) match.Trusted = new AlignFit(match.Scale, match.X, match.Y);
        match.Pitch /= 2;
        return true;
    }

    /// <summary>打分數（完全相同而且整個疊到＝1），順便記下每一小塊自己的一致程度：被蓋住的那幾塊，接下來幾乎不理它。</summary>
    /// <returns>分數 ÷ 及格分數，以及一致的小塊佔了多少。</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe (double Merit, double Agreeing) Compare(Edges top, Edges below, int w, int h, double energy,
        float[] trust, int block)
    {
        var across = (w - 3) / block + 1;
        var agree = new double[trust.Length];
        var mine = new double[trust.Length];
        var theirs = new double[trust.Length];
        double area = 0;
        fixed (float* tx = top.X, ty = top.Y, tw = top.Weight, te = top.Energy)
        fixed (float* bx = below.X, by = below.Y, bw = below.Weight, be = below.Energy)
        {
            for (var y = 1; y < h - 1; y++)
            for (var x = 1; x < w - 1; x += 8)
            {
                var at = y * w + x;
                var cell = (y - 1) / block * across + (x - 1) / block;
                Vector256<float> own = Load(tw + at), other = Load(bw + at);
                agree[cell] += Sum(Load(tx + at) * Load(bx + at) + Load(ty + at) * Load(by + at));
                mine[cell] += Sum(Load(te + at) * other);
                theirs[cell] += Sum(Load(be + at) * own);
                area += Sum(own * other);
            }
        }

        double agreeAll = 0, energyAll = 0, mineAll = 0, mineGood = 0;
        for (var i = 0; i < trust.Length; i++)
        {
            var both = mine[i] + theirs[i];
            var share = both > 0 ? 2 * agree[i] / both : 0;
            trust[i] = (float)Math.Clamp(2 * share, 0.05, 1);
            agreeAll += agree[i];
            energyAll += both;
            mineAll += mine[i];
            if (share >= 0.5) mineGood += mine[i];
        }
        // 分母墊一點「整張都疊到」的能量：只碰到一小角的不算數；被畫布裁掉一半的還認得
        return (2.2 * agreeAll / (energyAll + 0.2 * energy) / Needed(area), mineAll > 0 ? mineGood / mineAll : 0);
    }

    /// <summary>
    /// 解一次「還差多少」：下面 ≈ 增益 × 上面（撐大一點、挪一點）＋偏移，對撐多少、挪多少一階展開就是線性的最小平方。
    /// 反覆幾趟，殘差大的格子逐趟降權（Tukey），蓋在上面的東西才不會把答案拉過去。
    /// </summary>
    /// <param name="moved">這次最多挪了幾格。</param>
    /// <returns>兩邊的明暗根本對不起來就回 false。</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool Nudge(Match match, AlignPlane top, AlignPlane below, float[] topWeight, float[] belowWeight,
        float[] trust, int block, out double moved)
    {
        int w = top.Width, h = top.Height, across = (w - 3) / block + 1;
        double cx = (w - 1) / 2.0, cy = (h - 1) / 2.0, half = Math.Max(w, h) / 2.0;
        moved = 0;

        // 未知數：增益、偏移、往外撐、右移、下移；第六欄是下面的亮度。只存上三角（21 項）
        Span<double> answer = [match.Gain, match.Offset, 0, 0, 0];
        Span<double> sums = stackalloc double[21];
        var row = stackalloc Vector256<float>[21];
        var term = stackalloc Vector256<float>[6];
        var ramp = Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
        var passes = match.Limit < float.MaxValue ? 2 : 8; // 第一次還不知道多大的殘差算離群，多走幾趟
        for (var pass = 0; pass < passes; pass++)
        {
            sums.Clear();
            double weight = 0, miss = 0;
            Vector256<float> gain = Create((float)answer[0]), offset = Create((float)answer[1]);
            Vector256<float> grow = Create((float)answer[2]), right = Create((float)answer[3]), down = Create((float)answer[4]);
            var limit = Create(match.Limit);
            fixed (float* t = top.Luma, b = below.Luma, tw = topWeight, bw = belowWeight)
            {
                for (var y = 1; y < h - 1; y++)
                {
                    new Span<Vector256<float>>(row, 21).Clear();
                    Vector256<float> rowWeight = Vector256<float>.Zero, rowMiss = Vector256<float>.Zero;
                    var fromCenter = Create((float)((y - cy) / half));
                    for (var x = 1; x < w - 1; x += 8)
                    {
                        var at = y * w + x;
                        var part = Load(tw + at) * Load(bw + at) * Create(trust[(y - 1) / block * across + (x - 1) / block]);
                        if (EqualsAll(part, Vector256<float>.Zero)) continue;
                        term[0] = Load(t + at);
                        term[1] = Vector256<float>.One;
                        term[3] = (Load(t + at + 1) - Load(t + at - 1)) * 0.5f;
                        term[4] = (Load(t + at + w) - Load(t + at - w)) * 0.5f;
                        term[2] = (Create((float)(x - cx)) + ramp) * (float)(1 / half) * term[3] + fromCenter * term[4];
                        term[5] = Load(b + at);

                        var error = term[5] - gain * term[0] - offset - grow * term[2] - right * term[3] - down * term[4];
                        // 差不到一格造成的誤差（斜率）不算離群：只看殘差大小的話，畫面大半是平塗時門檻壓得很低，
                        // 還沒對齊的邊緣會全部被當成「蓋在上面的東西」丟掉，停在差一兩個像素的地方不動
                        var reach = error / (limit + gain * Sqrt(term[3] * term[3] + term[4] * term[4]));
                        var keep = Max(Vector256<float>.One - reach * reach, Vector256<float>.Zero);
                        part *= keep * keep;
                        rowWeight += part;
                        rowMiss += part * Abs(error);
                        for (int i = 0, n = 0; i < 6; i++)
                        {
                            var scaled = part * term[i];
                            for (var j = i; j < 6; j++) row[n++] += scaled * term[j];
                        }
                    }
                    for (var n = 0; n < 21; n++) sums[n] += Sum(row[n]);
                    weight += Sum(rowWeight);
                    miss += Sum(rowMiss);
                }
            }
            if (weight < 16) return false;
            SolveNormal(sums, 1e-3 * weight, answer);
            match.Limit = (float)Math.Max(4, 5 * miss / weight);
        }
        if (answer[0] < 0.05) return false;

        match.Gain = (float)answer[0];
        match.Offset = (float)answer[1];
        var stretch = answer[2] / answer[0] / half;
        var (stepX, stepY) = (answer[3] / answer[0], answer[4] / answer[0]); // 單位：格
        moved = Math.Abs(stretch) * half + Math.Max(Math.Abs(stepX), Math.Abs(stepY));
        var damp = moved > 2 ? 2 / moved : 1; // 一階展開只在兩格左右之內說得準
        var scale = match.Scale / (1 + damp * stretch);
        var (midX, midY) = (top.Left + w * top.Pitch / 2, top.Top + h * top.Pitch / 2);
        match.X += match.Scale * midX - scale * (midX + damp * stepX * top.Pitch);
        match.Y += match.Scale * midY - scale * (midY + damp * stepY * top.Pitch);
        match.Scale = scale;
        return true;
    }

    /// <summary>解五元一次方程組。<paramref name="ridge"/> 讓退化的情形（平塗、只有一個方向的條紋）停在原地而不是亂跑。</summary>
    private static void SolveNormal(ReadOnlySpan<double> upper, double ridge, Span<double> answer)
    {
        var a = new double[6, 6];
        for (int i = 0, n = 0; i < 6; i++)
        for (var j = i; j < 6; j++)
            a[i, j] = a[j, i] = upper[n++];
        for (var i = 0; i < 5; i++) a[i, i] += ridge;

        for (var i = 0; i < 5; i++)
        for (var j = 0; j < 5; j++)
        {
            if (j == i) continue;
            var factor = a[j, i] / a[i, i];
            for (var k = i; k < 6; k++) a[j, k] -= factor * a[i, k];
        }
        for (var i = 0; i < 5; i++) answer[i] = a[i, 5] / a[i, i];
    }
}
