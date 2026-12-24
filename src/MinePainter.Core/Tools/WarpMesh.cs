using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 彎曲變形（Photoshop「彎曲」）的網格：一張 4×4 控制點的雙三次貝茲曲面，
/// 把 <see cref="Frame"/>（平的矩形）映射到曲面上。控制點列主序：索引 = row*4 + col，
/// col 沿水平（u）、row 沿垂直（v）；四角 = 0,3,12,15，其餘 8 個邊點是切線把手、4 個內點控制內部。
/// immutable：每次改動換新實例（render thread 直接讀）。
/// </summary>
public sealed record WarpMesh(SKPoint[] Points, SKRect Frame)
{
    public const int Subdivisions = 32;

    /// <summary>平的網格（＝identity）：控制點均勻落在矩形上。</summary>
    public static WarpMesh Flat(SKRect frame)
    {
        var pts = new SKPoint[16];
        for (var r = 0; r < 4; r++)
        for (var c = 0; c < 4; c++)
            pts[r * 4 + c] = new SKPoint(frame.Left + frame.Width * c / 3f, frame.Top + frame.Height * r / 3f);
        return new WarpMesh(pts, frame);
    }

    public static bool IsCorner(int index) => index is 0 or 3 or 12 or 15;

    /// <summary>四角相鄰的兩個切線把手索引。</summary>
    public static (int A, int B) CornerHandles(int corner) => corner switch
    {
        0 => (1, 4),
        3 => (2, 7),
        12 => (13, 8),
        _ => (14, 11),
    };

    public SKRect Bounds => QuadGeometry.Bounds(Points);

    public bool IsFlat
    {
        get
        {
            var flat = Flat(Frame);
            return QuadGeometry.NearlyEqual(Points, flat.Points, 0.01f);
        }
    }

    /// <summary>
    /// 拖控制點：角點帶著它的兩個切線把手一起走（PS 行為），其他點各自獨立。
    /// 一律從起始網格換算（不累積）。
    /// </summary>
    public static WarpMesh Drag(WarpMesh start, int index, SKPoint delta)
    {
        var next = (SKPoint[])start.Points.Clone();
        void Move(int i) => next[i] = new SKPoint(start.Points[i].X + delta.X, start.Points[i].Y + delta.Y);
        Move(index);
        if (IsCorner(index))
        {
            var (a, b) = CornerHandles(index);
            Move(a);
            Move(b);
        }
        return start with { Points = next };
    }

    /// <summary>
    /// 曲面上最靠近 <paramref name="p"/> 的 (u,v)；p 不在曲面範圍內回 null。
    /// 取樣找最近點（49×49），只在按下那一刻算一次。
    /// </summary>
    public (float U, float V)? Locate(SKPoint p)
    {
        using var outline = new SKPath();
        const int edge = 16;
        outline.MoveTo(Evaluate(0, 0));
        for (var i = 1; i <= edge; i++) outline.LineTo(Evaluate(i / (float)edge, 0));
        for (var i = 1; i <= edge; i++) outline.LineTo(Evaluate(1, i / (float)edge));
        for (var i = edge - 1; i >= 0; i--) outline.LineTo(Evaluate(i / (float)edge, 1));
        for (var i = edge - 1; i > 0; i--) outline.LineTo(Evaluate(0, i / (float)edge));
        outline.Close();
        if (!outline.Contains(p.X, p.Y)) return null;

        const int n = 48;
        var best = (U: 0.5f, V: 0.5f);
        var bestDistance = float.MaxValue;
        for (var j = 0; j <= n; j++)
        for (var i = 0; i <= n; i++)
        {
            var q = Evaluate(i / (float)n, j / (float)n);
            var d = (q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y);
            if (d >= bestDistance) continue;
            bestDistance = d;
            best = (i / (float)n, j / (float)n);
        }
        return best;
    }

    /// <summary>
    /// 直接抓著曲面上 (u,v) 那一點拖（Photoshop 彎曲在圖上直接拖的行為）：位移依各控制點對那一點的
    /// 影響力分下去，分完之後那一點恰好移動 delta。四角不動 —— 抓的是內容，外框的角留在原地才好控制。
    /// </summary>
    public static WarpMesh Pull(WarpMesh start, float u, float v, SKPoint delta)
    {
        Span<float> bu = stackalloc float[4];
        Span<float> bv = stackalloc float[4];
        Bernstein(u, bu);
        Bernstein(v, bv);
        var sum = 0f;
        for (var i = 0; i < 16; i++)
        {
            if (IsCorner(i)) continue;
            var w = bu[i % 4] * bv[i / 4];
            sum += w * w;
        }
        if (sum < 1e-6f) return start; // 正好抓在角上：那是角點把手的事

        var next = (SKPoint[])start.Points.Clone();
        for (var i = 0; i < 16; i++)
        {
            if (IsCorner(i)) continue;
            var k = bu[i % 4] * bv[i / 4] / sum;
            next[i] = new SKPoint(next[i].X + delta.X * k, next[i].Y + delta.Y * k);
        }
        return start with { Points = next };
    }

    public WarpMesh Translated(float dx, float dy) => this with { Points = QuadGeometry.Translated(Points, dx, dy) };

    /// <summary>輸入與輸出一起平移（文字物件整個搬家：來源框也跟著走）。</summary>
    public WarpMesh TranslatedWithFrame(float dx, float dy) => new(
        QuadGeometry.Translated(Points, dx, dy),
        new SKRect(Frame.Left + dx, Frame.Top + dy, Frame.Right + dx, Frame.Bottom + dy));

    /// <summary>輸出經矩陣映射（仿射時精確；透視時只是控制點近似）。</summary>
    public WarpMesh Transformed(SKMatrix m)
    {
        var pts = new SKPoint[16];
        for (var i = 0; i < 16; i++) pts[i] = m.MapPoint(Points[i]);
        return this with { Points = pts };
    }

    /// <summary>把來源框裡（或外，貝茲外插）的一個點映到曲面上。</summary>
    public SKPoint MapPoint(SKPoint p) => Evaluate(
        Frame.Width > 0.001f ? (p.X - Frame.Left) / Frame.Width : 0f,
        Frame.Height > 0.001f ? (p.Y - Frame.Top) / Frame.Height : 0f);

    /// <summary>矩形經曲面映射後的外接矩形（沿邊界取樣）。</summary>
    public SKRect MapBounds(SKRect r, int samples = 12)
    {
        float l = float.MaxValue, t = float.MaxValue, rr = float.MinValue, b = float.MinValue;
        void Add(SKPoint p)
        {
            l = Math.Min(l, p.X); t = Math.Min(t, p.Y);
            rr = Math.Max(rr, p.X); b = Math.Max(b, p.Y);
        }
        for (var i = 0; i <= samples; i++)
        {
            var k = i / (float)samples;
            Add(MapPoint(new SKPoint(r.Left + r.Width * k, r.Top)));
            Add(MapPoint(new SKPoint(r.Left + r.Width * k, r.Bottom)));
            Add(MapPoint(new SKPoint(r.Left, r.Top + r.Height * k)));
            Add(MapPoint(new SKPoint(r.Right, r.Top + r.Height * k)));
        }
        return new SKRect(l, t, rr, b);
    }

    /// <summary>另一張網格接在這張之後（近似：把控制點送過去）。</summary>
    public WarpMesh Then(WarpMesh outer)
    {
        var pts = new SKPoint[16];
        for (var i = 0; i < 16; i++) pts[i] = outer.MapPoint(Points[i]);
        return this with { Points = pts };
    }

    public WarpMesh Rotated(SKPoint center, float deg) => this with { Points = QuadGeometry.Rotated(Points, center, deg) };

    /// <summary>控制點命中（角優先）；-1 = 無。</summary>
    public int HitPoint(SKPoint p, float tolerance)
    {
        foreach (var i in new[] { 0, 3, 12, 15 })
        {
            if (Math.Abs(p.X - Points[i].X) <= tolerance && Math.Abs(p.Y - Points[i].Y) <= tolerance) return i;
        }
        for (var i = 0; i < 16; i++)
        {
            if (IsCorner(i)) continue;
            if (Math.Abs(p.X - Points[i].X) <= tolerance && Math.Abs(p.Y - Points[i].Y) <= tolerance) return i;
        }
        return -1;
    }

    /// <summary>曲面上 (u,v)∈[0,1]² 的點。</summary>
    public SKPoint Evaluate(float u, float v)
    {
        Span<float> bu = stackalloc float[4];
        Span<float> bv = stackalloc float[4];
        Bernstein(u, bu);
        Bernstein(v, bv);
        float x = 0, y = 0;
        for (var r = 0; r < 4; r++)
        for (var c = 0; c < 4; c++)
        {
            var w = bu[c] * bv[r];
            var p = Points[r * 4 + c];
            x += w * p.X;
            y += w * p.Y;
        }
        return new SKPoint(x, y);
    }

    private static void Bernstein(float t, Span<float> b)
    {
        var s = 1 - t;
        b[0] = s * s * s;
        b[1] = 3 * t * s * s;
        b[2] = 3 * t * t * s;
        b[3] = t * t * t;
    }

    /// <summary>畫在畫布上的 3×3 網格線（曲面上 u,v = 0,1/3,2/3,1 的曲線）。</summary>
    public SKPath GridPath(int segments = 16)
    {
        var path = new SKPath();
        for (var k = 0; k <= 3; k++)
        {
            var t = k / 3f;
            path.MoveTo(Evaluate(0, t));
            for (var i = 1; i <= segments; i++) path.LineTo(Evaluate(i / (float)segments, t));
            path.MoveTo(Evaluate(t, 0));
            for (var i = 1; i <= segments; i++) path.LineTo(Evaluate(t, i / (float)segments));
        }
        return path;
    }

    /// <summary>
    /// 把一張原始像素（位於 <paramref name="srcBounds"/>，經 <paramref name="pixelMatrix"/> 落在 Frame 內）
    /// 沿曲面畫出來：曲面細分成三角形網格，貼圖座標對回原始像素（Decal：影像外透明，
    /// 群組裡比框小的圖層不會被邊緣像素拉成一片）。canvas 已在 doc 座標。
    /// </summary>
    public void Draw(SKCanvas canvas, SKImage image, SKRectI srcBounds, SKMatrix pixelMatrix, SKFilterQuality quality,
        SKRect? cover = null)
    {
        using var shader = image.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
        Draw(canvas, shader, srcBounds, pixelMatrix, quality, cover);
    }

    /// <summary>同上，影像已經包成 Decal 的 shader：它自己佔住一份影像，畫到一半原來的那張被放掉也沒關係。</summary>
    public void Draw(SKCanvas canvas, SKShader image, SKRectI srcBounds, SKMatrix pixelMatrix, SKFilterQuality quality,
        SKRect? cover = null)
    {
        if (!pixelMatrix.TryInvert(out var inverse)) return;
        // 網格預設只鋪 Frame；cover 給了就外插到把它蓋住（文字改字後長出框外也要畫得到）
        float u0 = 0, u1 = 1, v0 = 0, v1 = 1;
        if (cover is { } cv && Frame.Width > 0.001f && Frame.Height > 0.001f)
        {
            u0 = Math.Min(0, (cv.Left - Frame.Left) / Frame.Width);
            u1 = Math.Max(1, (cv.Right - Frame.Left) / Frame.Width);
            v0 = Math.Min(0, (cv.Top - Frame.Top) / Frame.Height);
            v1 = Math.Max(1, (cv.Bottom - Frame.Top) / Frame.Height);
        }
        const int n = Subdivisions;
        var count = (n + 1) * (n + 1);
        var positions = new SKPoint[count];
        var texs = new SKPoint[count];
        for (var j = 0; j <= n; j++)
        for (var i = 0; i <= n; i++)
        {
            var u = u0 + (u1 - u0) * i / n;
            var v = v0 + (v1 - v0) * j / n;
            var idx = j * (n + 1) + i;
            positions[idx] = Evaluate(u, v);
            var flat = new SKPoint(Frame.Left + Frame.Width * u, Frame.Top + Frame.Height * v);
            var src = inverse.MapPoint(flat);
            texs[idx] = new SKPoint(src.X - srcBounds.Left, src.Y - srcBounds.Top);
        }

        var indices = new ushort[n * n * 6];
        var k = 0;
        for (var j = 0; j < n; j++)
        for (var i = 0; i < n; i++)
        {
            var a = (ushort)(j * (n + 1) + i);
            var b = (ushort)(a + 1);
            var c = (ushort)(a + n + 1);
            var d = (ushort)(c + 1);
            indices[k++] = a; indices[k++] = b; indices[k++] = c;
            indices[k++] = b; indices[k++] = d; indices[k++] = c;
        }

        using var vertices = SKVertices.CreateCopy(SKVertexMode.Triangles, positions, texs, null, indices);
        using var paint = new SKPaint { Shader = image, FilterQuality = quality, IsAntialias = false };
        canvas.DrawVertices(vertices, SKBlendMode.Modulate, paint);
    }
}
