using SkiaSharp;

namespace MinePainter.Core.Vectors;

/// <summary>
/// 鋼筆路徑的錨點：位置＋進入／離開的控制把手（絕對座標）。
/// 兩個把手都等於 Point 時是「角點」（直線相接）；否則是「平滑點」（貝茲曲線）。
/// </summary>
public sealed record PenAnchor(SKPoint Point, SKPoint HandleIn, SKPoint HandleOut)
{
    public static PenAnchor Corner(SKPoint p) => new(p, p, p);

    public bool HasHandleIn => HandleIn != Point;
    public bool HasHandleOut => HandleOut != Point;
    public bool IsSmooth => HasHandleIn || HasHandleOut;

    /// <summary>
    /// 兩支把手連動嗎（PS 的「平滑點」）：兩支都在、方向相反（1° 內）。
    /// 用幾何判斷而不另存旗標 —— Alt 折斷之後自然就不再連動，舊檔也不用轉。
    /// </summary>
    public bool IsLinked
    {
        get
        {
            if (!HasHandleIn || !HasHandleOut) return false;
            float ax = HandleIn.X - Point.X, ay = HandleIn.Y - Point.Y;
            float bx = HandleOut.X - Point.X, by = HandleOut.Y - Point.Y;
            var la = MathF.Sqrt(ax * ax + ay * ay);
            var lb = MathF.Sqrt(bx * bx + by * by);
            return (ax * bx + ay * by) / (la * lb) < -0.99985f;
        }
    }

    /// <summary>
    /// 拖一支把手：平滑點的對側跟著轉、保持自己的長度；已折斷的點、或 <paramref name="breakLink"/>（Alt）只動這一支。
    /// </summary>
    public PenAnchor WithHandle(bool outHandle, SKPoint handle, bool breakLink)
    {
        var next = outHandle ? this with { HandleOut = handle } : this with { HandleIn = handle };
        if (breakLink || !IsLinked) return next;
        var other = outHandle ? HandleIn : HandleOut;
        var dx = handle.X - Point.X;
        var dy = handle.Y - Point.Y;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4f) return next;
        var keep = SKPoint.Distance(Point, other);
        var mirrored = new SKPoint(Point.X - dx / len * keep, Point.Y - dy / len * keep);
        return outHandle ? next with { HandleIn = mirrored } : next with { HandleOut = mirrored };
    }

    public PenAnchor Translated(float dx, float dy) => new(
        new SKPoint(Point.X + dx, Point.Y + dy),
        new SKPoint(HandleIn.X + dx, HandleIn.Y + dy),
        new SKPoint(HandleOut.X + dx, HandleOut.Y + dy));

    /// <summary>以 Point 為軸、把手對稱：HandleOut = p、HandleIn = 鏡射（平滑點的標準建立方式）。</summary>
    public PenAnchor WithSymmetricOut(SKPoint p) => this with
    {
        HandleOut = p,
        HandleIn = new SKPoint(2 * Point.X - p.X, 2 * Point.Y - p.Y),
    };
}

/// <summary>
/// 鋼筆工具的工作路徑（Photoshop 的「工作路徑」）。immutable：每次改動回傳新實例，
/// render thread 直接讀 <see cref="Tools.EditorSession.PenPath"/> 不必鎖。
/// Active＝目前被選中／剛加入的錨點（畫把手用），-1 = 無。
/// Finished＝開放路徑已用 Enter／右鍵結束（之後點擊是開新路徑，不是接著畫）。
/// </summary>
public sealed record PenPath(PenAnchor[] Anchors, bool Closed = false, bool Finished = false, int Active = -1)
{
    public static readonly PenPath Empty = new([]);

    public int Count => Anchors.Length;
    public bool IsEmpty => Anchors.Length == 0;

    /// <summary>還能接著加錨點（開放、未結束）。</summary>
    public bool IsAppendable => !Closed && !Finished;

    public PenPath Append(PenAnchor anchor)
    {
        var next = new PenAnchor[Anchors.Length + 1];
        Anchors.CopyTo(next, 0);
        next[^1] = anchor;
        return this with { Anchors = next, Active = next.Length - 1 };
    }

    public PenPath Replace(int index, PenAnchor anchor)
    {
        if (index < 0 || index >= Anchors.Length) return this;
        var next = (PenAnchor[])Anchors.Clone();
        next[index] = anchor;
        return this with { Anchors = next };
    }

    /// <summary>移除最後一個錨點（Backspace）；封閉路徑先解封。</summary>
    public PenPath RemoveLast()
    {
        if (Anchors.Length == 0) return this;
        if (Closed) return this with { Closed = false, Finished = false, Active = Anchors.Length - 1 };
        var next = Anchors[..^1];
        return this with { Anchors = next, Finished = false, Active = next.Length - 1 };
    }

    /// <summary>刪掉一個錨點，前後兩點直接相接（PS 的「刪除錨點」）。剩不到三點的封閉路徑解封。</summary>
    public PenPath RemoveAt(int index)
    {
        if (index < 0 || index >= Anchors.Length) return this;
        var next = Anchors.Where((_, i) => i != index).ToArray();
        var closed = Closed && next.Length >= 3;
        return this with
        {
            Anchors = next, Closed = closed, Finished = Finished && (closed || !Closed),
            Active = Math.Min(Math.Max(index - 1, 0), next.Length - 1),
        };
    }

    /// <summary>線段數（第 i 段＝錨點 i → i+1；封閉路徑最後一段繞回 0）。</summary>
    public int SegmentCount => Anchors.Length < 2 ? 0 : Closed ? Anchors.Length : Anchors.Length - 1;

    private static SKPoint Lerp(SKPoint a, SKPoint b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static SKPoint CubicAt(SKPoint p0, SKPoint p1, SKPoint p2, SKPoint p3, float t)
    {
        var u = 1 - t;
        float a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
        return new SKPoint(a * p0.X + b * p1.X + c * p2.X + d * p3.X, a * p0.Y + b * p1.Y + c * p2.Y + d * p3.Y);
    }

    /// <summary>命中的線段與曲線參數 t；-1 = 沒有。把曲線切成折線量距離（夠準，命中測試用）。</summary>
    public int HitSegment(SKPoint p, float tolerance, out float t)
    {
        const int steps = 48;
        var best = -1;
        var bestDist = tolerance;
        t = 0;
        for (var s = 0; s < SegmentCount; s++)
        {
            var head = Anchors[s];
            var tail = Anchors[(s + 1) % Anchors.Length];
            var prev = head.Point;
            for (var k = 1; k <= steps; k++)
            {
                var cur = CubicAt(head.Point, head.HandleOut, tail.HandleIn, tail.Point, k / (float)steps);
                float vx = cur.X - prev.X, vy = cur.Y - prev.Y;
                var len2 = vx * vx + vy * vy;
                var along = len2 < 1e-8f ? 0 : Math.Clamp(((p.X - prev.X) * vx + (p.Y - prev.Y) * vy) / len2, 0, 1);
                var d = SKPoint.Distance(p, new SKPoint(prev.X + vx * along, prev.Y + vy * along));
                if (d <= bestDist)
                {
                    bestDist = d;
                    best = s;
                    t = (k - 1 + along) / steps;
                }
                prev = cur;
            }
        }
        return best;
    }

    /// <summary>在線段上插一個錨點，曲線形狀不變（de Casteljau 對分）。新錨點成為 Active。</summary>
    public PenPath InsertOnSegment(int segment, float t)
    {
        if (segment < 0 || segment >= SegmentCount) return this;
        var j = (segment + 1) % Anchors.Length;
        var head = Anchors[segment];
        var tail = Anchors[j];
        PenAnchor mid;
        if (!head.HasHandleOut && !tail.HasHandleIn)
        {
            mid = PenAnchor.Corner(Lerp(head.Point, tail.Point, t));
        }
        else
        {
            var p01 = Lerp(head.Point, head.HandleOut, t);
            var p12 = Lerp(head.HandleOut, tail.HandleIn, t);
            var p23 = Lerp(tail.HandleIn, tail.Point, t);
            var p012 = Lerp(p01, p12, t);
            var p123 = Lerp(p12, p23, t);
            mid = new PenAnchor(Lerp(p012, p123, t), p012, p123);
            head = head with { HandleOut = p01 };
            tail = tail with { HandleIn = p23 };
        }
        var next = Anchors.ToList();
        next[segment] = head;
        next[j] = tail;
        next.Insert(segment + 1, mid);
        return this with { Anchors = [.. next], Active = segment + 1 };
    }

    /// <summary>
    /// 抓著線段上 t 那一點拖 <paramref name="delta"/>：只動這一段自己的兩支把手，鄰段完全不變
    /// （使用者 2026-12-23：「改曲度會影響到兩側的曲度，不能只改一段」）。直線先長出 1/3 處的把手。
    /// 兩支把手的分配同 Inkscape：抓靠近哪一端，那一端的把手動得多。
    /// </summary>
    public PenPath BendSegment(int segment, float t, SKPoint delta)
    {
        if (segment < 0 || segment >= SegmentCount) return this;
        var j = (segment + 1) % Anchors.Length;
        var head = Anchors[segment];
        var tail = Anchors[j];
        var p1 = head.HasHandleOut || tail.HasHandleIn ? head.HandleOut : Lerp(head.Point, tail.Point, 1 / 3f);
        var p2 = head.HasHandleOut || tail.HasHandleIn ? tail.HandleIn : Lerp(head.Point, tail.Point, 2 / 3f);
        t = Math.Clamp(t, 0.1f, 0.9f); // 貼著端點時係數會爆掉
        var w = t <= 1 / 6f ? 0
            : t <= 0.5f ? MathF.Pow((6 * t - 1) / 2, 3) / 2
            : t <= 5 / 6f ? (1 - MathF.Pow((6 * (1 - t) - 1) / 2, 3)) / 2 + 0.5f
            : 1;
        var k1 = (1 - w) / (3 * t * (1 - t) * (1 - t));
        var k2 = w / (3 * t * t * (1 - t));
        var next = (PenAnchor[])Anchors.Clone();
        next[segment] = head with { HandleOut = new SKPoint(p1.X + delta.X * k1, p1.Y + delta.Y * k1) };
        next[j] = tail with { HandleIn = new SKPoint(p2.X + delta.X * k2, p2.Y + delta.Y * k2) };
        return this with { Anchors = next };
    }

    /// <summary>
    /// 看得到、抓得到的把手：選中錨點的兩支，加上前一點的 out、後一點的 in
    /// （＝選中錨點兩側線段的全部把手，同 PS）。
    /// </summary>
    public List<(int Anchor, bool Out)> VisibleHandles()
    {
        var list = new List<(int, bool)>();
        if (Active < 0 || Active >= Anchors.Length) return list;
        if (Anchors[Active].HasHandleIn) list.Add((Active, false));
        if (Anchors[Active].HasHandleOut) list.Add((Active, true));
        var prev = Active > 0 ? Active - 1 : Closed ? Anchors.Length - 1 : -1;
        var next = Active < Anchors.Length - 1 ? Active + 1 : Closed ? 0 : -1;
        if (prev >= 0 && prev != Active && Anchors[prev].HasHandleOut) list.Add((prev, true));
        if (next >= 0 && next != Active && Anchors[next].HasHandleIn) list.Add((next, false));
        return list;
    }

    public PenPath WithClosed() => this with { Closed = true, Finished = true, Active = 0 };

    public PenPath WithFinished() => this with { Finished = true };

    public PenPath WithActive(int index) => this with { Active = index };

    /// <summary>命中的錨點索引（容差內最近的）；-1 = 無。</summary>
    public int HitAnchor(SKPoint p, float tolerance)
    {
        var best = -1;
        var bestDist = float.MaxValue;
        for (var i = 0; i < Anchors.Length; i++)
        {
            var a = Anchors[i].Point;
            var d = Math.Max(Math.Abs(p.X - a.X), Math.Abs(p.Y - a.Y));
            if (d <= tolerance && d < bestDist)
            {
                best = i;
                bestDist = d;
            }
        }
        return best;
    }

    /// <summary>
    /// 幾何路徑。開放路徑 <paramref name="forceClose"/> 時以直線封回起點
    /// （轉選取／填滿時的語意，與 PS 相同）。
    /// </summary>
    public SKPath ToSKPath(bool forceClose = false)
    {
        var path = new SKPath();
        if (Anchors.Length == 0) return path;
        path.MoveTo(Anchors[0].Point);
        for (var i = 1; i < Anchors.Length; i++)
            AddSegment(path, Anchors[i - 1], Anchors[i]);
        if (Closed && Anchors.Length > 1)
        {
            AddSegment(path, Anchors[^1], Anchors[0]);
            path.Close();
        }
        else if (forceClose && Anchors.Length > 2)
        {
            path.Close();
        }
        return path;
    }

    private static void AddSegment(SKPath path, PenAnchor from, PenAnchor to)
    {
        if (!from.HasHandleOut && !to.HasHandleIn)
            path.LineTo(to.Point);
        else
            path.CubicTo(from.HandleOut, to.HandleIn, to.Point);
    }

    /// <summary>路徑（含把手）的外框；空路徑為 Empty。</summary>
    public SKRect Bounds
    {
        get
        {
            if (Anchors.Length == 0) return SKRect.Empty;
            float l = float.MaxValue, t = float.MaxValue, r = float.MinValue, b = float.MinValue;
            foreach (var a in Anchors)
            {
                foreach (var p in new[] { a.Point, a.HandleIn, a.HandleOut })
                {
                    l = Math.Min(l, p.X); t = Math.Min(t, p.Y);
                    r = Math.Max(r, p.X); b = Math.Max(b, p.Y);
                }
            }
            return new SKRect(l, t, r, b);
        }
    }
}
