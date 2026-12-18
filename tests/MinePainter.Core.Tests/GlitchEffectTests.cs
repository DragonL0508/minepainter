using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;
using static MinePainter.Core.Effects.EffectMath;

namespace MinePainter.Core.Tests;

public class GlitchEffectTests
{
    /// <summary>每一項都關掉的故障效果（各測試只打開要驗的那一項）。</summary>
    private static readonly GlitchEffect Off = new()
    {
        Shift = 0, Split = 0, Blocks = 0, Scanlines = 0, Noise = 0,
    };

    private static uint[] RandomOpaque(int w, int h)
    {
        var src = new uint[w * h];
        var rng = new XorShift(11);
        for (var i = 0; i < src.Length; i++) src[i] = rng.Next() | 0xFF000000u;
        return src;
    }

    /// <summary>透明底上一塊半透明的雜色方塊，左上角在 (left, top)。</summary>
    private static uint[] Patch(int w, int h, int left, int top)
    {
        var src = new uint[w * h];
        var rng = new XorShift(5);
        for (var y = 0; y < 24; y++)
        for (var x = 0; x < 40; x++)
        {
            var v = rng.Next();
            src[(top + y) * w + left + x] = Premul((int)(v & 0xFF), (int)((v >> 8) & 0xFF), (int)((v >> 16) & 0xFF), 200);
        }
        return src;
    }

    private static uint[] Render(GlitchEffect effect, uint[] src, int w, int h)
    {
        var ctx = EffectContext.FromPixels(src, w, h);
        effect.Render(ctx);
        return ctx.Dst;
    }

    [Fact]
    public void 全部拉到零就是原圖()
    {
        var src = Patch(96, 64, 20, 16);
        Assert.Equal(src, Render(Off, src, 96, 64));
    }

    [Fact]
    public void 切片只會整列橫移_有的動有的不動()
    {
        const int w = 64, h = 64;
        var src = RandomOpaque(w, h);
        var dst = Render(Off with { Shift = 20, SliceHeight = 4, Density = 50, Edge = 2 }, src, w, h);

        var moved = 0;
        var still = 0;
        for (var y = 0; y < h; y++)
        {
            // 環繞邊界下，每一列都必須是原本那一列轉了 k 格 —— 不是的話就是切片把別列的像素帶進來了
            var k = Enumerable.Range(0, w).FirstOrDefault(
                s => Enumerable.Range(0, w).All(x => dst[y * w + x] == src[y * w + ((x - s) % w + w) % w]), -1);
            Assert.True(k >= 0, $"第 {y} 列不是原本那一列的橫移");
            if (k == 0) still++; else moved++;
        }
        Assert.True(moved > 0, "沒有任何切片被推走");
        Assert.True(still > 0, "切片比例 50% 卻整張都被推走");
    }

    [Fact]
    public void 色版分離在物件兩側露出紅邊與藍邊()
    {
        const int w = 40, h = 20;
        var src = new uint[w * h];
        for (var y = 5; y < 15; y++)
        for (var x = 15; x < 25; x++)
            src[y * w + x] = Pack(255, 255, 255, 255);

        var dst = Render(Off with { Split = 3 }, src, w, h);

        Assert.Equal(Pack(255, 255, 255, 255), dst[10 * w + 20]); // 中間三個色版都還在
        Assert.Equal(Pack(0, 0, 255, 255), dst[10 * w + 26]);     // 紅色版往右多出來的邊
        Assert.Equal(Pack(255, 0, 0, 255), dst[10 * w + 13]);     // 藍色版往左多出來的邊
    }

    [Fact]
    public void 同一個種子結果相同_換種子就換一批_而且維持premul()
    {
        const int w = 160, h = 120;
        var src = Patch(w, h, 60, 48);
        var a = Render(new GlitchEffect { Seed = 1 }, src, w, h);

        Assert.Equal(a, Render(new GlitchEffect { Seed = 1 }, src, w, h));
        Assert.NotEqual(a, Render(new GlitchEffect { Seed = 2 }, src, w, h));
        Assert.NotEqual(src, a);
        Assert.All(a, p => Assert.True(B(p) <= A(p) && G(p) <= A(p) && R(p) <= A(p),
            "色版超過 alpha：合成器會把這種像素算成過曝的亮邊"));
    }

    [Fact]
    public void 圖樣跟著內容走_內容搬家結果跟著平移()
    {
        // 快速模式輸出會把圖層位移烙進像素：圖樣要是釘在座標上，輸出的切片就跟畫面上調好的不是同一批
        const int w = 240, h = 200;
        const int dx = 23, dy = 37;
        var effect = new GlitchEffect { Seed = 9 };
        var a = Render(effect, Patch(w, h, 80, 70), w, h);
        var b = Render(effect, Patch(w, h, 80 + dx, 70 + dy), w, h);

        for (var y = 0; y < h - dy; y++)
        for (var x = 0; x < w - dx; x++)
            Assert.True(a[y * w + x] == b[(y + dy) * w + x + dx], $"({x},{y}) 的圖樣沒有跟著內容平移");
    }

    [Theory]
    [InlineData(2)] // 環繞：以畫布為範圍整層算
    [InlineData(3)] // 透明：以內容為範圍
    public void 掛在圖層上_快速模式輸出跟代理畫布是同一批切片(int edge)
    {
        const int proxy = 256, output = 512;
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(proxy, proxy, SKColors.White));
        var doc = session.Document;
        doc.SetOutputSize(output, output);

        // 16px 的色塊雜訊：切片或區塊落在不同位置，取樣到的色塊就不一樣
        using var original = new SKBitmap(new SKImageInfo(output, output, SKColorType.Bgra8888, SKAlphaType.Premul));
        var rng = new Random(7);
        using (var canvas = new SKCanvas(original))
        {
            for (var y = 0; y < output; y += 16)
            for (var x = 0; x < output; x += 16)
            {
                using var paint = new SKPaint { Color = new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)) };
                canvas.DrawRect(x, y, 16, 16, paint);
            }
        }
        var layer = ImageCommands.ImportImageLayer(session, original, "圖");
        // 雜訊是逐像素的、掃描線只有 2px，兩種解析度本來就對不起來，這裡只比位移類的
        var effect = new GlitchEffect { Seed = 4, Edge = edge, Noise = 0, Scanlines = 0 };
        LayerEffectCommands.Add(doc, session.History, layer, LayerEffect.Create(effect));

        using var proxyImage = Compositor.RenderComposite(doc);
        using var proxyBmp = SKBitmap.FromImage(proxyImage);
        using var outImage = OutputRender.Render(doc);
        using var outBmp = SKBitmap.FromImage(outImage);
        Assert.Equal(output, outBmp.Width);

        double error = 0;
        var n = 0;
        for (var y = 2; y < proxy; y += 4)
        for (var x = 2; x < proxy; x += 4)
        {
            var p = proxyBmp.GetPixel(x, y);
            var o = outBmp.GetPixel(x * 2 + 1, y * 2 + 1);
            error += Math.Abs(p.Red - o.Red) + Math.Abs(p.Green - o.Green) + Math.Abs(p.Blue - o.Blue);
            n += 3;
        }
        Assert.True(error / n < 20, $"輸出與代理畫布的故障圖樣對不上（每通道平均差 {error / n:F1}）");
    }

    [Fact]
    public void 輸出不會超出回報的餘裕()
    {
        // 快取範圍＝內容外擴 OutputMargin：推得比它遠的切片會在快取邊緣被切掉
        const int w = 400, h = 200;
        var effect = new GlitchEffect { Seed = 3, Shift = 60, Split = 10, Blocks = 100, Density = 100 };
        var margin = effect.OutputMargin;
        var dst = Render(effect, Patch(w, h, 180, 88), w, h);

        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var inside = x >= 180 - margin && x < 220 + margin && y >= 88 - margin && y < 112 + margin;
            Assert.True(inside || dst[y * w + x] == 0, $"({x},{y}) 超出餘裕 {margin} 還有像素");
        }
    }
}
