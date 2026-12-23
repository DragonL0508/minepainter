using SkiaSharp;

namespace MinePainter.Core.Vectors;
public enum ShapeKind
{
    Rectangle,
    Ellipse,
    Line,
    /// <summary>等腰三角形：頂點在外框上緣中央。</summary>
    Triangle,
}

public sealed record ShapeElement : VectorElement
{
    public ShapeKind Kind { get; init; } = ShapeKind.Rectangle;

    /// <summary>形狀外框；Line 以 (Left,Top)→(Right,Bottom) 為端點（可為「負尺寸」表達方向）。</summary>
    public SKRect Rect { get; init; }

    public SKColor? FillColor { get; init; }
    public SKColor StrokeColor { get; init; } = SKColors.Black;
    public float StrokeWidth { get; init; } = 4f;

    /// <summary>圓角半徑（矩形、三角形；0＝尖角）。</summary>
    public float CornerRadius { get; init; }

    public override SKRectI Bounds
    {
        get
        {
            var r = SKRect.Create(
                Math.Min(Rect.Left, Rect.Right), Math.Min(Rect.Top, Rect.Bottom),
                Math.Abs(Rect.Width), Math.Abs(Rect.Height));
            var pad = StrokeWidth / 2 + 2;
            r.Inflate(pad, pad);
            return SKRectI.Ceiling(r);
        }
    }

    public override void Render(SKCanvas canvas)
    {
        var r = SKRect.Create(
            Math.Min(Rect.Left, Rect.Right), Math.Min(Rect.Top, Rect.Bottom),
            Math.Abs(Rect.Width), Math.Abs(Rect.Height));

        if (Kind == ShapeKind.Line)
        {
            using var stroke = new SKPaint
            {
                Color = StrokeColor,
                StrokeWidth = StrokeWidth,
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeCap = SKStrokeCap.Round,
            };
            canvas.DrawLine(Rect.Left, Rect.Top, Rect.Right, Rect.Bottom, stroke);
            return;
        }

        using var path = new SKPath();
        if (Kind == ShapeKind.Ellipse) path.AddOval(r);
        else if (Kind == ShapeKind.Triangle)
            path.AddPoly([new SKPoint(r.MidX, r.Top), new SKPoint(r.Right, r.Bottom), new SKPoint(r.Left, r.Bottom)]);
        else if (CornerRadius > 0)
        {
            var radius = Math.Min(CornerRadius, Math.Min(r.Width, r.Height) / 2);
            path.AddRoundRect(r, radius, radius);
        }
        else path.AddRect(r);
        // 三角形的圓角交給 Skia 的轉角效果（太大會自己夾住）
        using var corner = Kind == ShapeKind.Triangle && CornerRadius > 0 ? SKPathEffect.CreateCorner(CornerRadius) : null;

        if (FillColor is { } fill)
        {
            using var fillPaint = new SKPaint { Color = fill, IsAntialias = true, Style = SKPaintStyle.Fill, PathEffect = corner };
            canvas.DrawPath(path, fillPaint);
        }

        if (StrokeWidth > 0)
        {
            using var strokePaint = new SKPaint
            {
                Color = StrokeColor,
                StrokeWidth = StrokeWidth,
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                PathEffect = corner,
            };
            canvas.DrawPath(path, strokePaint);
        }
    }

    public override VectorElement Translated(float dx, float dy) =>
        this with { Rect = new SKRect(Rect.Left + dx, Rect.Top + dy, Rect.Right + dx, Rect.Bottom + dy) };

    /// <summary>形狀不支援旋轉參數：取矩陣映射後的外接矩形（近似）。</summary>
    public override VectorElement TransformedBy(SKMatrix matrix, float sx, float sy, float rotationDeg) =>
        this with
        {
            Rect = matrix.MapRect(Rect),
            StrokeWidth = Math.Max(0f, StrokeWidth * (Math.Abs(sx) + Math.Abs(sy)) / 2),
        };
}
