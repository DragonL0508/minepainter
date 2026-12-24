using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Tests;

/// <summary>
/// 自動對位的測試素材：假照片、從它身上去背出來的主體、把照片縮放之後擺上去又加工過的下層。
/// 全部由種子決定，每次生出來一模一樣。
/// </summary>
internal static class AlignScene
{
    private static SKBitmap Blank(int width, int height) =>
        new(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));

    /// <summary>
    /// 假照片：由大到小丟一堆帶漸層的色塊（愈小愈多），再加顆粒 —— 每一個尺度都有邊緣、沒有重複的圖樣。
    /// 只有漸層加雜訊的圖縮小之後什麼都不剩，拿來測對位沒有意義。
    /// </summary>
    public static unsafe SKBitmap Photo(int width, int height, int seed)
    {
        var random = new Random(seed);
        float Next(double low, double high) => (float)(low + random.NextDouble() * (high - low));
        SKColor Tone()
        {
            var light = random.Next(20, 236);
            byte Channel() => (byte)Math.Clamp(light + random.Next(-40, 41), 0, 255);
            return new SKColor(Channel(), Channel(), Channel());
        }

        var photo = Blank(width, height);
        using (var canvas = new SKCanvas(photo))
        {
            canvas.Clear(Tone());
            for (var i = 0; i < 2500; i++)
            {
                var size = Math.Max(width, height) * 0.25f / MathF.Sqrt(i + 1) * Next(0.6, 1.4);
                var flat = size * Next(0.3, 1);
                canvas.Save();
                canvas.Translate(Next(0, width), Next(0, height));
                canvas.RotateDegrees(Next(0, 180));
                using var shader = SKShader.CreateLinearGradient(new SKPoint(-size, 0), new SKPoint(size, 0),
                    [Tone(), Tone()], SKShaderTileMode.Clamp);
                using var paint = new SKPaint { IsAntialias = true, Shader = shader };
                var box = new SKRect(-size, -flat, size, flat);
                if (i % 2 == 0) canvas.DrawOval(box, paint);
                else canvas.DrawRect(box, paint);
                canvas.Restore();
            }
        }

        var pixels = (byte*)photo.GetPixels();
        for (var i = 0; i < width * height; i++, pixels += 4)
        {
            var grain = random.Next(-5, 6);
            for (var c = 0; c < 3; c++) pixels[c] = (byte)Math.Clamp(pixels[c] + grain, 0, 255);
        }
        return photo;
    }

    /// <summary>去背出來的主體：與照片同尺寸，不規則的一塊留著、邊緣半透明一兩個像素，其餘全透明。</summary>
    /// <param name="box">主體的範圍（去背軟體裁掉透明邊之後剩的那塊）。</param>
    public static SKBitmap CutOut(SKBitmap photo, int seed, out SKRectI box)
    {
        var random = new Random(seed);
        float Part(int length, double low, double high) => (float)(length * (low + random.NextDouble() * (high - low)));
        using var outline = new SKPath();
        for (var i = 0; i < 5; i++)
        {
            outline.AddOval(SKRect.Create(
                Part(photo.Width, 0.25, 0.45), Part(photo.Height, 0.15, 0.45),
                Part(photo.Width, 0.1, 0.3), Part(photo.Height, 0.25, 0.45)));
        }

        var cut = Blank(photo.Width, photo.Height);
        using var canvas = new SKCanvas(cut);
        canvas.Clear(SKColors.Transparent);
        using var soft = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.8f);
        using var shape = new SKPaint { IsAntialias = true, MaskFilter = soft };
        canvas.DrawPath(outline, shape);
        using var fill = new SKPaint { BlendMode = SKBlendMode.SrcIn };
        canvas.DrawBitmap(photo, 0, 0, fill);

        box = SKRectI.Ceiling(outline.Bounds, true);
        box.Inflate(3, 3);
        return cut;
    }

    /// <summary>裁成一塊（去背軟體裁掉透明邊的輸出）。</summary>
    public static SKBitmap Crop(SKBitmap source, SKRectI box)
    {
        var crop = Blank(box.Width, box.Height);
        using var canvas = new SKCanvas(crop);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(source, -box.Left, -box.Top);
        return crop;
    }

    /// <summary>下層：照片縮放到 <paramref name="place"/>（取樣品質與變形落地相同），再蓋上別的東西。</summary>
    public static SKBitmap Place(SKBitmap photo, int width, int height, SKRect place, Action<SKCanvas>? cover = null)
    {
        var canvasPixels = Blank(width, height);
        using var canvas = new SKCanvas(canvasPixels);
        canvas.Clear(new SKColor(60, 90, 140));
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
        canvas.DrawBitmap(photo, place, paint);
        cover?.Invoke(canvas);
        return canvasPixels;
    }

    /// <summary>字塊與貼紙，蓋住 <paramref name="subject"/> 大約四分之一。</summary>
    public static void Cover(SKCanvas canvas, SKRect subject, int seed)
    {
        var random = new Random(seed);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(250, 210, 40) };
        var banner = new SKRect(subject.Left - 40, subject.Top + subject.Height * 0.55f,
            subject.Right + 40, subject.Top + subject.Height * 0.71f);
        canvas.DrawRect(banner, paint);
        paint.Color = new SKColor(20, 20, 30);
        for (var x = banner.Left + 8; x < banner.Right; x += banner.Height * 0.5f) // 字的筆畫
        {
            canvas.DrawRect(x, banner.Top + banner.Height * (float)(random.NextDouble() * 0.3),
                banner.Height * 0.15f, banner.Height * 0.6f, paint);
        }
        paint.Color = new SKColor(220, 30, 60);
        canvas.DrawOval(SKRect.Create(subject.Left + subject.Width * 0.55f, subject.Top + subject.Height * 0.05f,
            subject.Width * 0.4f, subject.Height * 0.32f), paint);
    }

    /// <summary>調過亮度（加上 0..1 的 brightness）與對比，再存成 JPEG。</summary>
    public static SKBitmap Regrade(SKBitmap source, float contrast, float brightness, int quality)
    {
        using var graded = Blank(source.Width, source.Height);
        using (var canvas = new SKCanvas(graded))
        {
            using var filter = SKColorFilter.CreateColorMatrix(
            [
                contrast, 0, 0, 0, brightness,
                0, contrast, 0, 0, brightness,
                0, 0, contrast, 0, brightness,
                0, 0, 0, 1, 0,
            ]);
            using var paint = new SKPaint { ColorFilter = filter };
            canvas.DrawBitmap(source, 0, 0, paint);
        }
        using var image = SKImage.FromBitmap(graded);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        using var decoded = SKBitmap.Decode(data);
        return Crop(decoded, new SKRectI(0, 0, source.Width, source.Height)); // 轉回 premul BGRA
    }

    /// <summary>整張圖當成唯一一個圖層的文件。</summary>
    public static EditorSession Open(SKBitmap below)
    {
        var document = new Document(below.Width, below.Height);
        var layer = AddLayer(document, below, SKPointI.Empty);
        lock (document.SyncRoot) document.ActiveLayer = layer;
        return new EditorSession(document);
    }

    public static RasterLayer AddLayer(Document document, SKBitmap content, SKPointI position)
    {
        var layer = new RasterLayer { Name = "圖層" };
        using (var pixels = content.PeekPixels()) layer.Surface.CopyFrom(pixels, position);
        lock (document.SyncRoot) document.Root.Add(layer);
        return layer;
    }

    /// <summary>四個角裡差最多的那個差幾個文件像素。</summary>
    public static double Off(SKRect expected, SKRect actual) => new[]
    {
        Math.Abs(expected.Left - actual.Left), Math.Abs(expected.Top - actual.Top),
        Math.Abs(expected.Right - actual.Right), Math.Abs(expected.Bottom - actual.Bottom),
    }.Max();
}
