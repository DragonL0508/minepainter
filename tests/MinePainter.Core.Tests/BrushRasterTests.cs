using MinePainter.Core.Selections;
using MinePainter.Core.Tests.Reference;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 筆刷只碰會變的像素、整列用向量算；結果要跟逐像素照定義算的舊引擎（<see cref="ScalarBrushEngine"/>）一個位元都不差。
/// </summary>
public class BrushRasterTests
{
    private static readonly SKRectI Canvas = new(0, 0, 900, 700);

    /// <summary>扮演畫面端：只抄「回報有變」的範圍、只重傳換過版本號的格。少報了，畫面上就會缺一塊。</summary>
    private sealed class Display(MaskSurface mask)
    {
        private readonly Dictionary<TileIndex, byte[]> _byDirty = [];
        private readonly Dictionary<TileIndex, (long Version, byte[] Alpha)> _byVersion = [];

        public void Update(SKRectI dirty)
        {
            foreach (var idx in TileIndex.CoveringRect(dirty))
            {
                if (mask.GetForRead(idx) is not { } tile) continue;
                if (!_byDirty.TryGetValue(idx, out var copy)) _byDirty[idx] = copy = new byte[tile.Alpha.Length];
                var cell = idx.ToPixelRect();
                var part = SKRectI.Intersect(cell, dirty);
                for (var y = part.Top; y < part.Bottom; y++)
                {
                    var at = (y - cell.Top) * MaskTile.Size + (part.Left - cell.Left);
                    tile.Alpha.AsSpan(at, part.Width).CopyTo(copy.AsSpan(at));
                }
            }
            foreach (var (idx, tile) in mask.Tiles)
            {
                if (_byVersion.TryGetValue(idx, out var seen) && seen.Version == tile.Version) continue;
                _byVersion[idx] = (tile.Version, tile.Alpha.ToArray());
            }
        }

        public void AssertShowsEverything(string what)
        {
            foreach (var (idx, tile) in mask.Tiles)
            {
                Assert.True(_byDirty.TryGetValue(idx, out var shown) && tile.Alpha.AsSpan().SequenceEqual(shown),
                    $"{what}：{idx} 有像素變了，回報的範圍卻沒蓋到");
                Assert.True(tile.Alpha.AsSpan().SequenceEqual(_byVersion[idx].Alpha),
                    $"{what}：{idx} 有像素變了，版本號卻沒換");
            }
        }
    }

    /// <summary>逐格比對；沒有格＝整格是 0。回傳最大的差。</summary>
    internal static int MaxDifference(MaskSurface expected, MaskSurface actual)
    {
        var blank = new byte[MaskTile.Size * MaskTile.Size];
        var max = 0;
        foreach (var idx in expected.Tiles.Keys.Union(actual.Tiles.Keys))
        {
            var want = expected.GetForRead(idx)?.Alpha ?? blank;
            var got = actual.GetForRead(idx)?.Alpha ?? blank;
            for (var i = 0; i < blank.Length; i++) max = Math.Max(max, Math.Abs(want[i] - got[i]));
        }
        return max;
    }

    /// <summary>真的有覆蓋的像素範圍（逐像素掃）。</summary>
    private static SKRectI Ink(MaskSurface mask)
    {
        var ink = SKRectI.Empty;
        foreach (var (idx, tile) in mask.Tiles)
        {
            var cell = idx.ToPixelRect();
            for (var y = 0; y < MaskTile.Size; y++)
            {
                var row = tile.Alpha.AsSpan(y * MaskTile.Size, MaskTile.Size);
                var left = row.IndexOfAnyExcept((byte)0);
                if (left < 0) continue;
                var right = row.LastIndexOfAnyExcept((byte)0) + 1;
                var line = new SKRectI(cell.Left + left, cell.Top + y, cell.Left + right, cell.Top + y + 1);
                ink = ink.IsEmpty ? line : SKRectI.Union(ink, line);
            }
        }
        return ink;
    }

    internal static SelectionMask Oval(SKRect rect, SKRectI bounds)
    {
        using var path = new SKPath();
        path.AddOval(rect);
        return SelectionMask.FromPath(path, bounds);
    }

    private static ToolPointerEvent At(SKPoint p) => new(p, 1f);

    [Fact]
    public void 隨機筆跡_與逐像素照定義算的逐位元相同()
    {
        float[] radii = [0.3f, 0.5f, 1f, 2.3f, 6f, 17.5f, 44f, 130f, 330f];
        float[] hardnesses = [1f, 0.8f, 0.3f, 0f];
        // 一直用同一個緩衝：遮罩格是借來的，裡面留著上一筆的內容，沒清乾淨就會露出來
        var buffer = new StrokeBuffer();
        for (var seed = 0; seed < 45; seed++)
        {
            var random = new Random(seed);
            var settings = new BrushSettings
            {
                Radius = radii[seed % radii.Length],
                Hardness = hardnesses[random.Next(hardnesses.Length)],
                Aliased = seed % 4 == 3,
            };
            // 舊的鉛筆每走一格就重蓋整個方形，大尺寸又拉長線的話光算標準答案就要好幾分鐘
            var reach = settings.Aliased ? 40 : 900;
            SKRectI? bounds = random.Next(4) == 0 ? null : Canvas;
            var clip = random.Next(2) == 0 ? null : Oval(new SKRect(80.3f, 60.6f, 700.7f, 520.2f), Canvas).Mask;
            var what = $"seed {seed}（半徑 {settings.Radius}、硬度 {settings.Hardness}" +
                       $"{(settings.Aliased ? "、鉛筆" : "")}{(clip == null ? "" : "、有選取")}）";

            var stabilize = random.Next(3) * 9f;
            var window = random.Next(3) * 5f;
            var engine = new BrushEngine { Stabilize = stabilize, SmoothingWindow = window };
            var reference = new ScalarBrushEngine { Stabilize = stabilize, SmoothingWindow = window };
            var expected = new MaskSurface();
            buffer.Begin(Guid.NewGuid(), SKColors.Black, 1f, false);
            var display = new Display(buffer.Mask);

            var p = new SKPoint(random.Next(-60, 960), random.Next(-60, 760));
            reference.BeginStroke(p, expected, settings, clip, bounds);
            display.Update(engine.BeginStroke(p, buffer, settings, clip, bounds));
            for (var i = 0; i < 14; i++)
            {
                p = random.Next(7) switch
                {
                    0 => p,                                                       // 原地不動
                    1 => new SKPoint(p.X + 0.0004f, p.Y),                         // 短到當成一個點
                    2 => new SKPoint(p.X + random.Next(-reach, reach), p.Y),      // 正水平
                    3 => new SKPoint(p.X, p.Y + random.Next(-reach, reach) / 2f), // 正垂直
                    _ => new SKPoint(p.X + random.NextSingle() * 60 - 30, p.Y + random.NextSingle() * 60 - 30),
                };
                reference.ContinueStroke(p, expected, settings, clip, bounds);
                display.Update(engine.ContinueStroke(p, buffer, settings, clip, bounds));
            }
            p = new SKPoint(p.X + 7.3f, p.Y - 11.8f);
            reference.EndStroke(p, expected, settings, clip, bounds);
            display.Update(engine.EndStroke(p, buffer, settings, clip, bounds));

            Assert.True(MaxDifference(expected, buffer.Mask) == 0, $"{what}：與逐像素照定義算的不一樣");
            display.AssertShowsEverything(what);
            var ink = Ink(buffer.Mask);
            Assert.True(ink.IsEmpty || buffer.DirtyBounds.Contains(ink), $"{what}：筆劃範圍沒框住全部像素，放開時會少落地一塊");
            Assert.All(buffer.Mask.Tiles, t => Assert.True(t.Value.Alpha.AsSpan().IndexOfAnyExcept((byte)0) >= 0,
                $"{what}：{t.Key} 是空的，不該建格"));
            buffer.End();
        }
    }

    [Theory]
    [InlineData(6f, 1f, false)]
    [InlineData(40f, 1f, false)]
    [InlineData(200f, 1f, false)]
    [InlineData(200f, 0.8f, false)]
    [InlineData(12f, 1f, true)]
    public void 攢在一起的點一次餵_與一點一點餵幾乎一樣(float radius, float hardness, bool aliased)
    {
        var settings = new BrushSettings { Radius = radius, Hardness = hardness, Aliased = aliased };
        static SKPoint Path(int i) => new(120 + i * 1.7f, 330 + 90 * MathF.Sin(i / 45f));
        var single = new StrokeBuffer();
        var batched = new StrokeBuffer();
        single.Begin(Guid.NewGuid(), SKColors.Black, 1f, false);
        batched.Begin(Guid.NewGuid(), SKColors.Black, 1f, false);
        var one = new BrushEngine { SmoothingWindow = 3f, Stabilize = 8f };
        var many = new BrushEngine { SmoothingWindow = 3f, Stabilize = 8f };

        one.BeginStroke(Path(0), single, settings, null, Canvas);
        many.BeginStroke(Path(0), batched, settings, null, Canvas);
        for (var i = 1; i <= 320; i += 40)
        {
            var points = Enumerable.Range(i, 40).Select(k => At(Path(k))).ToArray();
            foreach (var e in points) one.ContinueStroke(e.DocPosition, single, settings, null, Canvas);
            many.ContinueStroke(points, batched, settings, null, Canvas);
        }
        one.EndStroke(Path(321), single, settings, null, Canvas);
        many.EndStroke(Path(321), batched, settings, null, Canvas);

        // 併起來蓋的短段離原本的折線不到千分之一個半徑；邊緣每差一個像素差 255，另外留四捨五入的份
        var allowed = aliased ? 0 : (int)(radius * 0.001f * 255) + 2;
        var difference = MaxDifference(single.Mask, batched.Mask);
        Assert.True(difference <= allowed, $"最多差 {allowed}，差了 {difference}");
    }

    [Fact]
    public void 已經蓋滿的地方再蓋一次_不回報有變_也不換版本號()
    {
        var buffer = new StrokeBuffer();
        buffer.Begin(Guid.NewGuid(), SKColors.Black, 1f, false);
        var settings = new BrushSettings { Radius = 150f, Hardness = 0.7f };
        var center = new SKPoint(400, 400);

        Assert.False(new BrushEngine().BeginStroke(center, buffer, settings).IsEmpty);
        Assert.Null(buffer.Mask.GetForRead(new TileIndex(0, 0))); // 圓碰不到的角落不建格
        var versions = buffer.Mask.Tiles.ToDictionary(t => t.Key, t => t.Value.Version);

        Assert.True(new BrushEngine().BeginStroke(center, buffer, settings).IsEmpty, "什麼都沒變卻要畫面重畫");
        Assert.All(buffer.Mask.Tiles, t => Assert.Equal(versions[t.Key], t.Value.Version));
    }
}
