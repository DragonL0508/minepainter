using System.Runtime.CompilerServices;
using SkiaSharp;

namespace MinePainter.Core.Vectors;

/// <summary>
/// 輪廓物件：一組封閉的貝茲輪廓＋填色。來源是「文字轉為路徑」（<see cref="TextElement.ToOutline"/>），
/// 之後用節點工具拖錨點改字形 —— 不能再改字，換來每個點都能拉（使用者 2026-12-19：做縮圖要拉字體的筆畫）。
/// 外框／陰影／光暈照舊走圖層效果。填色規則是 Winding：字型輪廓的洞靠繞行方向表達。
/// </summary>
public sealed record PathElement : VectorElement
{
    /// <summary>每條都是封閉輪廓（<see cref="PenPath.Closed"/>）。</summary>
    public PenPath[] Contours { get; init; } = [];

    public SKColor Color { get; init; } = SKColors.Black;

    // 合成器逐 tile 呼叫 Render；同一個（immutable）實例的 SKPath 只建一次
    private static readonly ConditionalWeakTable<PathElement, SKPath> PathCache = new();

    private SKPath Path => PathCache.GetValue(this, static element =>
    {
        var path = new SKPath();
        foreach (var contour in element.Contours)
        {
            using var one = contour.ToSKPath(forceClose: true);
            path.AddPath(one);
        }
        _ = path.Bounds; // 外框是惰性計算：先算好，多個合成 worker 同時畫才不會一起去寫它
        return path;
    });

    public override SKRectI Bounds
    {
        get
        {
            var b = Path.Bounds; // 含控制點，保守
            return new SKRectI((int)MathF.Floor(b.Left) - 2, (int)MathF.Floor(b.Top) - 2,
                (int)MathF.Ceiling(b.Right) + 2, (int)MathF.Ceiling(b.Bottom) + 2);
        }
    }

    public override SKRect FrameBounds => Path.TightBounds;

    public override void Render(SKCanvas canvas)
    {
        using var paint = new SKPaint { Color = Color, IsAntialias = true };
        canvas.DrawPath(Path, paint);
    }

    /// <summary>每個點（錨點與把手）過同一個映射：仿射是精確的，透視／彎曲是控制點近似。</summary>
    public PathElement Mapped(Func<SKPoint, SKPoint> map) => this with
    {
        Contours =
        [
            .. Contours.Select(c => c with
            {
                Anchors = [.. c.Anchors.Select(a => new PenAnchor(map(a.Point), map(a.HandleIn), map(a.HandleOut)))],
            }),
        ],
    };

    public override VectorElement Translated(float dx, float dy) =>
        Mapped(p => new SKPoint(p.X + dx, p.Y + dy));

    public override VectorElement TransformedBy(SKMatrix matrix, float sx, float sy, float rotationDeg) =>
        Mapped(matrix.MapPoint);

    /// <summary>
    /// SKPath → 封閉輪廓；每個點先過 <paramref name="map"/>。
    /// 二次曲線升成三次（TrueType 字型的輪廓是二次的，錨點的把手一律用三次表達）。
    /// </summary>
    public static PenPath[] ContoursFrom(SKPath path, Func<SKPoint, SKPoint> map)
    {
        var contours = new List<PenPath>();
        var current = new List<PenAnchor>();

        void Flush()
        {
            // 字型輪廓常以「畫回起點」收尾：併回第一個錨點，不留兩個疊在一起的點（拉的時候會裂開）
            if (current.Count > 1 && current[^1].Point == current[0].Point)
            {
                current[0] = current[0] with { HandleIn = current[^1].HandleIn };
                current.RemoveAt(current.Count - 1);
            }
            if (current.Count >= 2) contours.Add(new PenPath([.. current], Closed: true, Finished: true));
            current.Clear();
        }

        void Curve(SKPoint control1, SKPoint control2, SKPoint end)
        {
            if (current.Count == 0) return;
            current[^1] = current[^1] with { HandleOut = map(control1) };
            current.Add(new PenAnchor(map(end), map(control2), map(end)));
        }

        static SKPoint Toward(SKPoint from, SKPoint to) =>
            new(from.X + (to.X - from.X) * 2f / 3f, from.Y + (to.Y - from.Y) * 2f / 3f);

        using var iterator = path.CreateRawIterator();
        var p = new SKPoint[4];
        SKPathVerb verb;
        while ((verb = iterator.Next(p)) != SKPathVerb.Done)
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    Flush();
                    current.Add(PenAnchor.Corner(map(p[0])));
                    break;
                case SKPathVerb.Line:
                    current.Add(PenAnchor.Corner(map(p[1])));
                    break;
                // shortcut: 圓錐曲線當二次曲線處理（字型輪廓沒有圓錐），要吃橢圓弧時改用 SKPath.ConvertConicToQuads
                case SKPathVerb.Quad or SKPathVerb.Conic:
                    Curve(Toward(p[0], p[1]), Toward(p[2], p[1]), p[2]);
                    break;
                case SKPathVerb.Cubic:
                    Curve(p[1], p[2], p[3]);
                    break;
                case SKPathVerb.Close:
                    Flush();
                    break;
            }
        }
        Flush();
        return [.. contours];
    }
}
