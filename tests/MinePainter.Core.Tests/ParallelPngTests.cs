using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MinePainter.Core.IO;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 自己寫的平行 PNG（專案檔的圖層、匯出成圖）：別的程式要打得開、像素一個位元都不能差，
/// 自己平行解回來的也要跟 Skia 解的一樣；檔案有任何一點不對就承認解不了，改讓 Skia 來。
/// </summary>
public class ParallelPngTests
{
    private static unsafe SKBitmap Paint(int width, int height, Func<int, int, uint> premul)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var pixels = (uint*)bitmap.GetPixels();
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            pixels[y * width + x] = premul(x, y);
        return bitmap;
    }

    private static uint Premul(int alpha, int red, int green, int blue) =>
        (uint)alpha << 24 | (uint)red << 16 | (uint)green << 8 | (uint)blue;

    /// <summary>每八列換一種畫法，七種輪一遍再換一種透明度：五種濾鏡都有它最划算的列。</summary>
    private static SKBitmap Mixed(int width, int height, bool opaque)
    {
        var random = new Random(7);
        return Paint(width, height, (x, y) =>
        {
            var level = (y / 8 % 7) switch
            {
                0 => random.Next(256),              // 怎麼猜都差不多
                1 => x * 3 + y * 5,                 // 左邊最像
                2 => x * x / 50,                    // 跟上一列一樣
                3 => 77,                            // 平塗
                4 => 20 + random.Next(32),          // 左邊與上面平均最像
                5 => x / 10 % 2 * 100 + y * 5,      // 直的邊緣加上往下漸層：Paeth
                _ => random.Next(5) - 2,            // 在 0 附近抖動：不減反而最小
            };
            var alpha = opaque ? 255 : (y / 56 % 4) switch { 0 => 255, 1 => 40 + x % 200, 2 => random.Next(256), _ => 0 };
            return Premul(alpha, (level & 0xFF) * alpha / 255, (level * 3 & 0xFF) * alpha / 255, (255 - level & 0xFF) * alpha / 255);
        });
    }

    /// <summary>匯出時常見的四種圖。除了相片，都分透明底與白底。</summary>
    private static IEnumerable<(string Name, SKBitmap Picture)> Pictures(int width, int height)
    {
        var random = new Random(5);
        int Noisy(int level) => Math.Clamp(level + random.Next(13) - 6, 0, 255);
        yield return ("相片式雜訊", Paint(width, height, (x, y) =>
            Premul(255, Noisy(x * 255 / width), Noisy(y * 255 / height), Noisy(128))));

        foreach (var background in new[] { SKColors.Transparent, SKColors.White })
        {
            var suffix = background.Alpha == 0 ? "，透明底" : "，白底";
            yield return ("平塗圖形" + suffix, Draw(background, (canvas, paint) =>
            {
                for (var i = 0; i < 60; i++)
                {
                    paint.Color = new SKColor((uint)random.Next()).WithAlpha(255);
                    var at = new SKPoint(random.Next(width), random.Next(height));
                    if (i % 2 == 0) canvas.DrawCircle(at, random.Next(10, height / 6), paint);
                    else canvas.DrawRoundRect(SKRect.Create(at.X, at.Y, random.Next(20, width / 5), random.Next(20, height / 5)), 12, 12, paint);
                }
            }));
            yield return ("文字" + suffix, Draw(background, (canvas, paint) =>
            {
                for (float size = 12, y = 20; y < height; y += size * 1.3f, size = size > 90 ? 12 : size * 1.12f)
                {
                    paint.TextSize = size;
                    paint.Color = new SKColor((uint)random.Next()).WithAlpha(255);
                    canvas.DrawText("MinePainter 0123456789 The quick brown fox jumps over the lazy dog.", random.Next(width / 3), y, paint);
                }
            }));
            yield return ("半透明漸層" + suffix, Draw(background, (canvas, paint) =>
            {
                using var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height),
                    new[] { new SKColor(255, 80, 0, 0), new SKColor(40, 120, 255, 200) }, null, SKShaderTileMode.Clamp);
                paint.Shader = shader;
                canvas.DrawRect(SKRect.Create(width, height), paint);
            }));
        }

        SKBitmap Draw(SKColor background, Action<SKCanvas, SKPaint> draw)
        {
            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(background);
            using var paint = new SKPaint { IsAntialias = true };
            draw(canvas, paint);
            return bitmap;
        }
    }

    private static byte[] Encode(SKBitmap bitmap, bool small)
    {
        using var pixels = bitmap.PeekPixels();
        using var stream = new MemoryStream();
        ParallelPng.Write(pixels, stream, small);
        return stream.ToArray();
    }

    private static void AssertSame(SKBitmap expected, SKBitmap? actual, string what)
    {
        Assert.True(actual != null, $"{what}：解不開");
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        Assert.Equal(SKColorType.Bgra8888, actual.ColorType);
        var at = expected.GetPixelSpan().CommonPrefixLength(actual.GetPixelSpan());
        Assert.True(at == expected.ByteCount,
            $"{what}：({at / 4 % expected.Width}, {at / 4 / expected.Width}) 的像素與原圖不同");
    }

    private static List<(string Type, int Start, int Length)> Chunks(byte[] png)
    {
        var chunks = new List<(string, int, int)>();
        for (var at = 8; at < png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            chunks.Add((Encoding.ASCII.GetString(png, at + 4, 4), at + 8, length));
            at += length + 12;
        }
        return chunks;
    }

    /// <summary>所有 IDAT 接起來解壓縮：濾好的每一列（第一個位元組是濾鏡代碼）。檢查碼不對這裡就會丟例外。</summary>
    private static byte[] FilteredRows(byte[] png)
    {
        using var packed = new MemoryStream();
        foreach (var (type, start, length) in Chunks(png))
            if (type == "IDAT") packed.Write(png, start, length);
        packed.Position = 0;
        using var zlib = new ZLibStream(packed, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        return raw.ToArray();
    }

    /// <summary>照規格的定義算的預測值。</summary>
    private static int Predict(int filter, int left, int up, int upLeft)
    {
        if (filter == 4)
        {
            var p = left + up - upLeft;
            var (pa, pb, pc) = (Math.Abs(p - left), Math.Abs(p - up), Math.Abs(p - upLeft));
            return pa <= pb && pa <= pc ? left : pb <= pc ? up : upLeft;
        }
        return filter switch { 1 => left, 2 => up, 3 => (left + up) / 2, _ => 0 };
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    [InlineData(37, 63)]
    [InlineData(64, 64)]
    [InlineData(255, 65)]
    [InlineData(301, 257)]
    [InlineData(1030, 777)] // 求小時也會切成兩條以上
    public void 各種尺寸寫出來_Skia與自己都解得回原圖(int width, int height)
    {
        foreach (var opaque in new[] { false, true })
        {
            using var source = Mixed(width, height, opaque);
            foreach (var small in new[] { false, true })
            {
                var what = $"{width}×{height}{(opaque ? "不透明" : "半透明")}{(small ? "求小" : "求快")}";
                var png = Encode(source, small);
                using var skia = SKBitmap.Decode(png);
                AssertSame(source, skia, what + "，Skia 解");
                using var own = ParallelPng.TryDecode(png);
                if (small) Assert.Null(own); // 匯出的檔沒有寫切法，不歸平行解碼管
                else AssertSame(source, own, what + "，平行解");
            }
        }
    }

    [Fact]
    public void 每一種透明度配每一種顏色_來回一趟都是原值()
    {
        using var source = Paint(256, 256, (value, alpha) =>
            value > alpha ? 0 : Premul(alpha, value, alpha - value, value));
        var png = Encode(source, small: false);
        using var own = ParallelPng.TryDecode(png);
        AssertSame(source, own, "平行解");
        using var skia = SKBitmap.Decode(png);
        AssertSame(source, skia, "Skia 解");
        using var exported = SKBitmap.Decode(Encode(source, small: true));
        AssertSame(source, exported, "匯出的檔");
    }

    [Fact]
    public void 真的有切成一條一條寫_而且每一塊的檢查碼都對()
    {
        using var source = Mixed(300, 200, opaque: false);
        var png = Encode(source, small: false);
        var chunks = Chunks(png);

        // 200 列、64 列一條＝4 條，前後各多一個 IDAT 放 zlib 的頭尾。這裡對不上，多半是執行階段的
        // DeflateStream.Flush 不再停在位元組邊界，寫出器退回單執行緒的 Skia 了 —— 檔案沒壞，但慢二十倍
        Assert.Equal("IHDR mpTS IDAT IDAT IDAT IDAT IDAT IDAT IEND", string.Join(' ', chunks.Select(c => c.Type)));
        foreach (var (type, start, length) in chunks)
        {
            var crc = uint.MaxValue; // 逐位元照定義算
            foreach (var value in png.AsSpan(start - 4, length + 4))
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320u : crc >> 1;
            }
            Assert.True(~crc == BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(start + length)), $"{type} 的 CRC 不對");
        }
        Assert.Equal(200 * (300 * 4 + 1), FilteredRows(png).Length); // 整段的 Adler-32 由 ZLibStream 驗
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 求小時每一列挑的濾鏡_就是照定義算差值總和最小的那個(bool opaque)
    {
        const int width = 333, height = 224; // 七種畫法 × 四種透明度都輪到
        using var source = Mixed(width, height, opaque);
        var png = Encode(source, small: true);
        var channels = opaque ? 3 : 4; // 整張不透明就不存 alpha
        Assert.Equal(opaque ? 2 : 6, png[Chunks(png)[0].Start + 9]);

        var rows = FilteredRows(png);
        var length = width * channels;
        Assert.Equal(height * (length + 1), rows.Length);
        var above = new byte[length];
        var used = new HashSet<int>();
        for (var y = 0; y < height; y++)
        {
            var filter = rows[y * (length + 1)];
            var filtered = rows.AsSpan(y * (length + 1) + 1, length);
            var row = new byte[length];
            for (var i = 0; i < length; i++)
            {
                row[i] = (byte)(filtered[i] + Predict(filter, i < channels ? 0 : row[i - channels], above[i],
                    i < channels ? 0 : above[i - channels]));
            }

            var costs = new long[y == 0 ? 2 : 5]; // 第一列不看上一列，只有 None 與 Sub 可選
            for (var candidate = 0; candidate < costs.Length; candidate++)
            {
                for (var i = 0; i < length; i++)
                {
                    costs[candidate] += Math.Abs((int)(sbyte)(row[i] - Predict(candidate, i < channels ? 0 : row[i - channels],
                        above[i], i < channels ? 0 : above[i - channels])));
                }
            }
            Assert.True(filter == Array.IndexOf(costs, costs.Min()),
                $"第 {y} 列用了濾鏡 {filter}，照定義算各濾鏡的總和是 {string.Join("、", costs)}");
            used.Add(filter);
            above = row;
        }
        Assert.True(used.Count == 5, $"只用到濾鏡 {string.Join("、", used.Order())}，這張圖沒有把五種都測到");
    }

    [Fact]
    public void 匯出的檔案不比Skia的預設參數大超過百分之二()
    {
        foreach (var (name, picture) in Pictures(1920, 1080))
        {
            using (picture)
            {
                using var pixels = picture.PeekPixels();
                using var skia = pixels.Encode(SKPngEncoderOptions.Default);
                var ratio = Encode(picture, small: true).Length / (double)skia.Size;
                Assert.True(ratio <= 1.02, $"{name}：是 Skia 的 {ratio:P2}");
            }
        }
    }

    [Fact]
    public void 解進圖層表面_與Skia解的相同_透明的格子不建()
    {
        // 三格寬、兩格高又多一點，只有左上與右下有內容；圖層座標在負的那邊
        using var source = Paint(700, 520, (x, y) =>
            x < 200 && y < 100 ? Premul(200, x, 90, 7) : x > 600 && y > 512 ? Premul(255, 1, 2, x & 0xFF) : 0);
        var png = Encode(source, small: false);
        var origin = new SKPointI(-300, -512);

        using var own = new TileSurface();
        Assert.True(ParallelPng.TryDecode(png, own, origin));
        using var expected = new TileSurface();
        using (var pixels = source.PeekPixels()) expected.CopyFrom(pixels, origin);

        Assert.Equal(expected.Tiles.Keys.OrderBy(i => (i.Y, i.X)), own.Tiles.Keys.OrderBy(i => (i.Y, i.X)));
        foreach (var (idx, tile) in expected.Tiles)
            Assert.True(tile.PixelSpan.SequenceEqual(own.GetTileForRead(idx)!.PixelSpan), $"{idx} 不一樣");
        Assert.Equal(3, own.TileCount); // 左上那塊跨兩格，右下一格；其餘透明
    }

    [Fact]
    public void 檔案有任何一點不對_就說解不了()
    {
        using var source = Mixed(260, 300, opaque: false);
        var good = Encode(source, small: false);
        var chunks = Chunks(good);
        using (var decoded = ParallelPng.TryDecode(good)) Assert.NotNull(decoded);

        byte[] Broken(int at, byte flip)
        {
            var copy = (byte[])good.Clone();
            copy[at] ^= flip;
            return copy;
        }

        var middle = chunks[4];
        var cases = new Dictionary<string, byte[]>
        {
            ["像素資料改了一個位元"] = Broken(middle.Start + middle.Length / 2, 0x10),
            ["整段檢查碼不對"] = Broken(chunks[^2].Start + 5, 1),
            ["條數不對"] = Broken(chunks[1].Start + 11, 1),
            ["一條幾列不對"] = Broken(chunks[1].Start + 7, 0x40),
            ["切法是新版的"] = Broken(chunks[1].Start + 3, 2),
            ["寬度大到不可能"] = Broken(chunks[0].Start, 0x40),
            ["沒有寫切法"] = Broken(chunks[1].Start - 1, 0x20),
            ["尾巴被截掉"] = good[..^40],
            ["只剩檔頭"] = good[..20],
            ["Skia 寫的"] = Skia(source),
        };
        foreach (var (what, png) in cases)
        {
            using var decoded = ParallelPng.TryDecode(png);
            Assert.True(decoded == null, $"{what}，卻說解得開");
        }
    }

    private static byte[] Skia(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 接不起來時改請Skia編_檔案照樣是對的(bool small)
    {
        using var source = Mixed(130, 90, opaque: false);
        using var pixels = source.PeekPixels();
        using var stream = new MemoryStream();
        ParallelPng.WriteWithSkia(source.Width, source.Height, ParallelPng.RowsOf(pixels), stream, small);
        using var decoded = SKBitmap.Decode(stream.ToArray());
        AssertSame(source, decoded, "退回 Skia");
    }
}
