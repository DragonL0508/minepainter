using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>變形、拖曳的途中外框也要跟著東西走，不是手一動就不見、放開才回來。</summary>
public sealed class LiveOutlineTests : EffectStage
{
    /// <summary>過了這麼久（毫秒）背景還沒追上，畫面就不等了。</summary>
    private const int TooLate = 150;

    /// <summary>
    /// 變形途中的外框是手勢開始時那一份跟著拉的，粗細會差一點，所以比的是「跟放開後算好的差不多」：
    /// 外框不在的話，差的像素就跟一整圈外框一樣多。
    /// </summary>
    [Theory]
    [InlineData("縮放")]
    [InlineData("旋轉")]
    [InlineData("放開又抓起來")]
    [InlineData("物件透視")]
    [InlineData("彎曲")]
    [InlineData("彎曲第二次")]
    [InlineData("整組縮放")]
    [InlineData("整組縮放，組裡有混合模式")]
    public void 變形途中外框一路跟著(string what)
    {
        var whole = what.StartsWith("整組");
        using var session = Open(onGroup: whole, covered: false, element: what == "物件透視");
        var doc = session.Document;
        if (whole)
            lock (doc.SyncRoot)
            {
                var other = Beside(session, Midway);
                if (what.EndsWith("混合模式")) other.BlendMode = BlendMode.LinearBurn; // Skia 沒有的，整張走另一條畫法
                doc.ActiveLayer = other.Parent;
            }
        LayerEffectRenderer.RenderAllNow(doc);
        var transform = session.BeginTransform()!;
        var shown = new List<(string When, uint[] Frame)>();
        switch (what)
        {
            case "旋轉":
                Gesture(() => transform.RotationDeg = 30);
                break;
            case "放開又抓起來":
                Gesture(() => Scale(1.3f));
                Assert.False(((RasterLayer)doc.ActiveLayer!).FxCache.UpToDate, "前提：效果還沒追上");
                Gesture(() => transform.RotationDeg = 30);
                break;
            case "物件透視":
                Assert.True(transform.EnterQuadMode());
                Gesture(() => Assert.True(transform.SetQuad(QuadGeometry.PerspectiveDrag(transform.Quad!, 1, new SKPoint(0, 12)))));
                break;
            case "彎曲" or "彎曲第二次":
                Assert.True(transform.EnterWarpMode());
                Gesture(() => Assert.True(transform.SetWarp(WarpMesh.Drag(transform.Warp!, 5, new SKPoint(15, 10)))));
                if (what == "彎曲") break;
                LayerEffectRenderer.RenderAllNow(doc);
                Frame(session); // 覆疊收掉了，接下來是新的一次
                Gesture(() => Assert.True(transform.SetWarp(WarpMesh.Drag(transform.Warp!, 5, new SKPoint(10, 15)))));
                break;
            default:
                Gesture(() => Scale(1.3f));
                break;
        }
        CatchUp(session, Background.預覽到了);
        shown.Add(("預覽到了", Frame(session)));
        CatchUp(session, Background.算好了);

        var settled = Frame(session);
        var outline = settled.Count(IsBlack);
        Assert.True(outline > 1000, "前提：算好的有外框");
        foreach (var (when, frame) in shown)
        {
            var wrong = settled.Zip(frame).Count(p => FrameStage.Difference(p.First, p.Second) > 100);
            Assert.True(wrong * 2 < outline, $"{what}，{when}：跟算好的差了 {wrong} 個像素，外框一共才 {outline} 個");
        }

        void Scale(float by)
        {
            var from = transform.SourceRect;
            transform.TargetRect = SKRect.Create(from.Left, from.Top, from.Width * by, from.Height * by);
        }

        void Gesture(Action change)
        {
            shown.Clear();
            transform.BeginGesturePreview(session.LiveElementRendering);
            change();
            transform.Apply(preview: true);
            shown.Add(("拖曳中", Frame(session)));
            transform.EndGesture();
            shown.Add(("剛放開", Frame(session)));
        }
    }

    /// <summary>整組一起搬，算好的那份平移過去就是對的：每一步都跟重算的一模一樣。復原、接著畫都從那裡接下去。</summary>
    [Fact]
    public void 拖整組_外框平移過去_跟重算的一模一樣()
    {
        using var session = Open(onGroup: true, covered: true);
        var doc = session.Document;
        var layer = doc.ActiveLayer!;
        var group = Beside(session, SKRectI.Create(Home.Left, Home.Bottom + 30, 40, 20)).Parent!;
        doc.ActiveLayer = group;
        LayerEffectRenderer.RenderAllNow(doc);
        var before = Frame(session);

        Press(session, Center(Home));
        foreach (var at in new[] { Midway, Away })
        {
            Drag(session, Center(at));
            Assert.NotEqual(SKPointI.Empty, group.FxCache.Shift);
            var moved = Frame(session);
            Framed(session, "拖曳中", at);
            LayerEffectRenderer.RenderAllNow(doc); // 剛好在這時算好，接著拖
            Assert.Equal(SKPointI.Empty, group.FxCache.Shift);
            FrameStage.Same(Frame(session), moved);
        }
        Drag(session, Center(Midway));
        Release(session, Center(Midway));
        session.Undo();
        FrameStage.Same(before, Frame(session));
        session.Redo();
        Assert.True(group.FxCache.IsRight, "復原、重做也不必等重算");

        // 還沒重算就接著畫：搬過去的外框留在原地，不能跳回搬動前的位置
        var landed = Frame(session);
        doc.ActiveLayer = layer;
        Draw(session, session.Brush, 400);
        Lift(session, session.Brush, 400);
        Assert.NotEqual(SKPointI.Empty, group.FxCache.Shift);
        FrameStage.Same(landed, Frame(session), where: Elsewhere);
        LayerEffectRenderer.RenderAllNow(doc);
        var settled = Frame(session);
        FrameStage.Same(landed, settled, where: Elsewhere);
        lock (doc.SyncRoot) group.FxCache.MarkAllDirty();
        LayerEffectRenderer.RenderAllNow(doc);
        FrameStage.Same(Frame(session), settled); // 從頭算一次也一樣

        static bool Elsewhere(int i) => Math.Abs(i / FrameStage.Width - 400) > 24;
    }

    /// <summary>
    /// 只搬組裡的一層：邊搬邊看預覽。手停一下再動不算追不上；真的追不上才改看子層，而且放開之前就這樣一路看到底，
    /// 一下有外框、一下沒有的話會一直閃。
    /// </summary>
    [Fact]
    public void 拖群組裡的其中一層_跟得上就有外框_跟不上也不會停在原地()
    {
        using var session = Open(onGroup: true, covered: false);
        var other = SKRectI.Create(Home.Left, 300, 60, 60);
        Beside(session, other);
        LayerEffectRenderer.RenderAllNow(session.Document);

        Press(session, Center(Home));
        Drag(session, Center(Midway));
        CatchUp(session, Background.預覽到了);
        var preview = Frame(session);
        Shows(session, "預覽到了", Midway, other);
        Framed(session, "預覽到了", Midway);

        Thread.Sleep(TooLate); // 手停了一下，預覽一直是對的
        Drag(session, Center(Away));
        FrameStage.Same(preview, Frame(session)); // 才剛落後，再等它一下
        CatchUp(session, Background.預覽到了);
        preview = Frame(session);
        Framed(session, "接著拖", Away);

        Drag(session, Center(Midway));
        Thread.Sleep(TooLate);
        Shows(session, "追不上", Midway, other);
        Assert.DoesNotContain(Frame(session), IsBlack);
        Drag(session, Center(Away));
        CatchUp(session, Background.預覽到了);
        Shows(session, "又追上了", Away, other);
        Assert.DoesNotContain(Frame(session), IsBlack);

        Release(session, Center(Away));
        Frame(session);
        FrameStage.Same(preview, Frame(session));
        CatchUp(session, Background.算好了);
        FrameStage.Same(preview, Frame(session));
    }

    /// <summary>按下去一甩就放開，背景來不及算任何東西：不能又彈回原位等到算好。</summary>
    [Fact]
    public void 一甩就放開_東西留在放開的地方()
    {
        using var session = Open(onGroup: true, covered: false);
        var other = SKRectI.Create(Home.Left, 300, 60, 60);
        Beside(session, other);
        LayerEffectRenderer.RenderAllNow(session.Document);
        Press(session, Center(Home));
        Drag(session, Center(Away));
        Frame(session);
        Release(session, Center(Away));
        Thread.Sleep(TooLate);
        Shows(session, "放開了，還沒算好", Away, other);
        Settles(session, Away, other);
    }

    /// <summary>作用中的那一層旁邊再放一層紅的。</summary>
    private static RasterLayer Beside(EditorSession session, SKRectI at)
    {
        var layer = new RasterLayer();
        layer.Surface.Fill(at, SKColors.Red);
        lock (session.Document.SyncRoot) session.Document.ActiveLayer!.Parent!.Add(layer);
        return layer;
    }

    private static bool IsBlack(uint pixel) => FrameStage.Difference(pixel, (uint)SKColors.Black) < 30;
}
