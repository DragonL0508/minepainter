using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 「縮小落地後再拉大不能糊」：變形落地後把原始高清像素掛回圖層
/// （<see cref="LayerPixelSource"/>），之後不論隔多久、中間做過什麼，
/// 只要沒有直接改到這層像素，再變形都是從原始重取樣。
/// 浮動選取另有一套短命的續接點（history 頂端驗證），也在這裡一起測。
/// </summary>
public class TransformResumeTests
{
    private static SKColor Px(RasterLayer layer, int docX, int docY)
    {
        var lx = docX - layer.Offset.X;
        var ly = docY - layer.Offset.Y;
        var idx = TileIndex.FromPixel(lx, ly);
        var tile = layer.Surface.GetTileForRead(idx);
        if (tile == null) return SKColors.Transparent;
        var rect = idx.ToPixelRect();
        using var pixmap = tile.AsPixmap();
        return pixmap.GetPixelColor(lx - rect.Left, ly - rect.Top);
    }

    /// <summary>16×16 高頻棋盤：任何重取樣殘留都會現形。</summary>
    private static void FillChecker(RasterLayer layer, int left, int top)
    {
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
                if ((x + y) % 2 == 0)
                    layer.Surface.Fill(new SKRectI(left + x, top + y, left + x + 1, top + y + 1), SKColors.Black);
    }

    private static void AssertChecker(RasterLayer layer, int left, int top, SKColor background)
    {
        for (var y = 0; y < 16; y++)
        {
            for (var x = 0; x < 16; x++)
            {
                var expected = (x + y) % 2 == 0 ? SKColors.Black : background;
                Assert.Equal(expected, Px(layer, left + x, top + y));
            }
        }
    }

    [Fact]
    public void Transform_ShrinkCommit_ThenEnlargeBack_IsLossless_AndUndoStepsBack()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.White));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) FillChecker(layer, 100, 100);
        session.ActiveTool = session.Move;

        // 第一輪：縮到 1/8 並落地
        var t1 = session.BeginTransform()!;
        Assert.False(t1.IsResumed);
        var source = t1.SourceRect;
        t1.TargetRect = new SKRect(source.Left, source.Top,
            source.Left + source.Width / 8, source.Top + source.Height / 8);
        t1.Apply(preview: false);
        session.CommitTransform();
        Assert.Single(session.History.UndoStack);
        Assert.NotEqual(SKColors.Black, Px(layer, 100 + 15, 100 + 15)); // 真的縮小了

        // 第二輪：對同一圖層再開變形 → 續接（像素仍是原始那份），拉回原尺寸原位
        var t2 = session.BeginTransform()!;
        Assert.True(t2.IsResumed);
        Assert.Equal(source.Size, t2.ResetSize);
        t2.TargetRect = source;
        t2.Apply(preview: true);   // 拖曳中
        t2.Apply(preview: false);  // 手勢結束
        session.CommitTransform();

        AssertChecker(layer, 100, 100, SKColors.White); // 逐位元回到原狀，不糊
        Assert.Equal(2, session.History.UndoStack.Count);

        // undo 只退回「縮小後」的狀態，不是一步跳回最初
        Assert.True(session.Undo());
        Assert.NotEqual(SKColors.Black, Px(layer, 100 + 15, 100 + 15));
        Assert.True(session.Undo());
        AssertChecker(layer, 100, 100, SKColors.White);
    }

    [Fact]
    public void 續接的變形復原後_上一輪的內容要回得來()
    {
        // 上一輪縮小並搬遠；這一輪從原始高清續接再搬一次。復原要記的是「這一輪開始時內容在哪」，
        // 不是原圖最初的位置 —— 以前記成後者，復原之後那一層就空了
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(2000, 2000, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot) layer.Surface.Fill(new SKRectI(10, 10, 110, 110), SKColors.Red);
        session.ActiveTool = session.Move;

        var first = session.BeginTransform()!;
        first.TargetRect = SKRect.Create(1500, 1500, 50, 50);
        first.Apply(preview: false);
        session.CommitTransform();
        Assert.Equal(SKColors.Red, Px(layer, 1525, 1525));

        var second = session.BeginTransform()!;
        Assert.True(second.IsResumed);
        second.TargetRect = SKRect.Create(800, 100, 80, 80);
        second.Apply(preview: false);
        session.CommitTransform();
        Assert.Equal(SKColors.Red, Px(layer, 840, 140));

        Assert.True(session.Undo());
        Assert.Equal(SKColors.Red, Px(layer, 1525, 1525));
        Assert.Equal(0, Px(layer, 840, 140).Alpha);
    }

    [Theory]
    [InlineData(GeometryOp.Rotate90CW, 0f)]
    [InlineData(GeometryOp.Rotate90CCW, 30f)]
    [InlineData(GeometryOp.Rotate180, 30f)]
    [InlineData(GeometryOp.FlipHorizontal, 0f)]
    [InlineData(GeometryOp.FlipVertical, 30f)]
    public void 整張影像轉過或翻過之後再變形_框還是貼著內容(GeometryOp op, float rotation)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(800, 600, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot) layer.Surface.Fill(new SKRectI(100, 200, 500, 300), SKColors.Red);
        session.ActiveTool = session.Move;
        var first = session.BeginTransform()!;
        first.TargetRect = SKRect.Create(200, 250, 200, 50); // 400×100 縮成一半
        first.RotationDeg = rotation;
        first.Apply(preview: false);
        session.CommitTransform();
        DocumentCommands.ApplyGeometry(session, op, "轉");

        var t = session.BeginTransform()!;
        Assert.True(t.IsResumed);
        var frame = SKMatrix.CreateRotationDegrees(t.RotationDeg, t.TargetRect.MidX, t.TargetRect.MidY).MapRect(t.TargetRect);
        SKRect content;
        lock (session.Document.SyncRoot) content = layer.Surface.ExactContentBounds();
        content.Offset(layer.Offset.X, layer.Offset.Y);
        Assert.InRange(frame.Left - content.Left, -2f, 2f);
        Assert.InRange(frame.Top - content.Top, -2f, 2f);
        Assert.InRange(frame.Right - content.Right, -2f, 2f);
        Assert.InRange(frame.Bottom - content.Bottom, -2f, 2f);

        Assert.Equal(rotation, Math.Abs(t.RotationDeg), 1f); // 沒轉過的圖層，框上不該冒出 90° 或 180°
        var sideways = op is GeometryOp.Rotate90CW or GeometryOp.Rotate90CCW;
        Assert.Equal(sideways ? 0.25f : 4f, t.ResetSize.Width / t.ResetSize.Height, 0.05f); // Shift 等比要對得上
    }

    [Fact]
    public void 轉一下又轉回來再搬走_原始高清還在()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.Transparent));
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot) FillChecker(layer, 100, 100);
        session.ActiveTool = session.Move;
        session.BeginTransform()!.TargetRect = SKRect.Create(100, 100, 4, 4);
        session.CommitTransform();
        var source = layer.ValidPixelSource;
        Assert.NotNull(source);

        var t = session.BeginTransform()!;
        foreach (var degrees in new[] { 15f, 0f })
        {
            t.RotationDeg = degrees;
            t.Apply(preview: false);
        }
        t.TargetRect = SKRect.Create(300, 200, 4, 4);
        t.Apply(preview: false);
        session.CommitTransform();
        Assert.Same(source, layer.ValidPixelSource); // 沒了的話，之後拉大就是拿 4×4 的像素放大
    }

    [Fact]
    public void Transform_ResumeSurvivesUnrelatedEdits_ButDropsWhenPixelsAreEdited()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.White));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) FillChecker(layer, 100, 100);
        session.ActiveTool = session.Move;

        var t1 = session.BeginTransform()!;
        t1.TargetRect = new SKRect(t1.SourceRect.Left, t1.SourceRect.Top,
            t1.SourceRect.Left + t1.SourceRect.Width / 2, t1.SourceRect.Top + t1.SourceRect.Height / 2);
        t1.Apply(preview: false);
        session.CommitTransform();

        // 中間做了不碰這層像素的事 → 原始高清那份還在，照樣續接
        session.History.Push(new ActionHistoryEntry("別的編輯", SKRectI.Empty, _ => { }, _ => { }));
        var t2 = session.BeginTransform()!;
        Assert.True(t2.IsResumed);
        session.CancelTransform();

        // 直接改到這層像素 → 原始那份對不上了，下一輪從目前像素重新提起
        lock (doc.SyncRoot) layer.Surface.Fill(new SKRectI(0, 0, 8, 8), SKColors.Red);
        var t3 = session.BeginTransform()!;
        Assert.False(t3.IsResumed);
        session.CancelTransform();
    }


    /// <summary>
    /// 複製一個變形過的圖層、把複本搬開、兩層編成群組再拉群組的變形框：
    /// 兩層各有各的原始來源與位移，不能共用第一層的映射 —— 以前複本會被蓋到原件的位置上，
    /// 看起來就是「複製的那個消失了」（2026-12-19 使用者回報）。
    /// </summary>
    [Fact]
    public void GroupTransform_OfLayerAndItsMovedCopy_KeepsEachInItsOwnPlace()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.White));
        var doc = session.Document;
        var original = new RasterLayer { Name = "原件" };
        lock (doc.SyncRoot)
        {
            original.Surface.Fill(new SKRectI(100, 100, 164, 164), SKColors.Red);
            doc.Root.Add(original);
            doc.ActiveLayer = original;
        }
        session.ActiveTool = session.Move;

        // 先縮小落地：這層帶著原始高清來源
        var t1 = session.BeginTransform()!;
        t1.TargetRect = SKRect.Create(100, 100, 32, 32);
        t1.Apply(preview: false);
        session.CommitTransform();

        var copy = LayerCommands.DuplicateLayer(doc, session.History, original)!;
        lock (doc.SyncRoot) copy.Offset = new SKPointI(copy.Offset.X + 100, copy.Offset.Y);
        var group = LayerCommands.GroupNodes(doc, session.History, [original, copy])!;
        lock (doc.SyncRoot) doc.ActiveLayer = group;

        // 群組的框是 (100,100)-(232,132)，以左上為基準拉成 1.5 倍
        var t2 = session.BeginTransform()!;
        Assert.Equal(SKRect.Create(100, 100, 132, 32), t2.TargetRect);
        t2.TargetRect = SKRect.Create(100, 100, 198, 48);
        t2.Apply(preview: false);
        session.CommitTransform();

        Assert.Equal(SKColors.Red, Px(original, 124, 124));
        Assert.Equal(0, Px(original, 274, 124).Alpha);
        Assert.Equal(SKColors.Red, Px(copy, 274, 124)); // 複本還在自己的位置（200 → 250 起）
        Assert.Equal(0, Px(copy, 124, 124).Alpha);      // 沒有疊到原件上
        // 仍然是從原始高清重取樣，來源沒丟
        Assert.NotNull(original.ValidPixelSource);
        Assert.NotNull(copy.ValidPixelSource);

        // undo 退回群組變形前：兩層各在原位、來源也接回去
        Assert.True(session.Undo());
        Assert.Equal(SKColors.Red, Px(original, 110, 110));
        Assert.Equal(SKColors.Red, Px(copy, 210, 110));
        Assert.NotNull(copy.ValidPixelSource);
    }

    /// <summary>
    /// 群組旋轉落地後，每一層記的都是「整個群組」的框。刪掉其他成員再變形，
    /// 框要貼著剩下的那一層，不是還停在舊的那一大塊（2026-12-19 使用者回報）。
    /// </summary>
    [Fact]
    public void GroupTransform_AfterDeletingMembers_FramesWhatIsLeft()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.White));
        var doc = session.Document;
        var left = new RasterLayer { Name = "左" };
        var right = new RasterLayer { Name = "右" };
        lock (doc.SyncRoot)
        {
            left.Surface.Fill(new SKRectI(100, 200, 164, 264), SKColors.Red);
            right.Surface.Fill(new SKRectI(300, 200, 364, 264), SKColors.Blue);
            doc.Root.Add(left);
            doc.Root.Add(right);
        }
        var group = LayerCommands.GroupNodes(doc, session.History, [left, right])!;
        lock (doc.SyncRoot) doc.ActiveLayer = group;
        session.ActiveTool = session.Move;

        var t1 = session.BeginTransform()!;
        t1.RotationDeg = 30f;
        t1.Apply(preview: false);
        session.CommitTransform();

        LayerCommands.RemoveLayer(doc, session.History, right);
        lock (doc.SyncRoot) doc.ActiveLayer = group;

        var t2 = session.BeginTransform()!;
        Assert.True(t2.IsResumed);
        Assert.Equal(30f, t2.RotationDeg);
        // 剩下的是一塊 64×64 轉了 30°：框就是那 64×64，不是原本 264 寬的群組框
        Assert.InRange(t2.TargetRect.Width, 63f, 65f);
        Assert.InRange(t2.TargetRect.Height, 63f, 65f);
        session.CancelTransform();
    }

    [Fact]
    public void Transform_ShrinkCommit_SaveReload_ThenEnlargeBack_IsLossless()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mp-src-{Guid.NewGuid():N}.mpp");
        SKRect source;
        try
        {
            using (var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.White)))
            {
                var doc = session.Document;
                var layer = (RasterLayer)doc.ActiveLayer!;
                lock (doc.SyncRoot) FillChecker(layer, 100, 100);
                session.ActiveTool = session.Move;

                var t1 = session.BeginTransform()!;
                source = t1.SourceRect;
                t1.TargetRect = new SKRect(source.Left, source.Top,
                    source.Left + source.Width / 8, source.Top + source.Height / 8);
                t1.Apply(preview: false);
                session.CommitTransform();
                Assert.NotNull(layer.ValidPixelSource);

                MppFormat.Save(doc, path);
            }

            // 存檔重開：專案檔記的是原始高清那份，拉回原尺寸仍然逐位元還原
            using var reopened = new EditorSession(MppFormat.Load(path));
            var reloaded = (RasterLayer)reopened.Document.ActiveLayer!;
            Assert.NotNull(reloaded.ValidPixelSource);
            reopened.ActiveTool = reopened.Move;

            var t2 = reopened.BeginTransform()!;
            Assert.True(t2.IsResumed);
            t2.TargetRect = source;
            t2.Apply(preview: false);
            reopened.CommitTransform();

            AssertChecker(reloaded, 100, 100, SKColors.White);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Floating_ShrinkCommit_ThenLiftAgain_UsesOriginalPixels()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.White));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) FillChecker(layer, 100, 100);

        using var path = new SKPath();
        path.AddRect(SKRect.Create(100, 100, 16, 16));
        session.Selection = Selections.SelectionMask.FromPath(path, doc.Bounds);

        // 提起、縮到 4×4、落地
        var f1 = session.LiftSelection()!;
        f1.TargetRect = SKRect.Create(100, 100, 4, 4);
        session.CommitFloating();
        Assert.NotNull(session.Selection);
        Assert.Equal(new SKRectI(100, 100, 104, 104), session.Selection!.Bounds);

        // 再提起：像素是落地前的原始 16×16，而不是圖層上已縮成 4×4 的那份
        var f2 = session.LiftSelection()!;
        Assert.Equal(new SKSizeI(16, 16), f2.PixelSize);
        Assert.Equal(new SKRectI(100, 100, 104, 104), f2.SourceBounds);

        f2.TargetRect = SKRect.Create(100, 100, 16, 16);
        session.CommitFloating();
        AssertChecker(layer, 100, 100, SKColors.White); // 拉回原尺寸 = 逐位元還原
    }

    /// <summary>落地時選取會被裁到畫布內，續接點卻是整張原圖：以前再抓起來拖，整張圖會縮成一半擠進剩下那塊。</summary>
    [Fact]
    public void Floating_EnlargePastCanvasCommit_ThenLiftAgain_KeepsWhatIsOnScreen()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(512, 512, SKColors.White));
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) // 左半紅、右半藍；放大四倍之後藍的那半整個在畫布外
        {
            layer.Surface.Fill(new SKRectI(448, 448, 464, 480), SKColors.Red);
            layer.Surface.Fill(new SKRectI(464, 448, 480, 480), SKColors.Blue);
        }
        using var path = new SKPath();
        path.AddRect(SKRect.Create(448, 448, 32, 32));
        session.Selection = Selections.SelectionMask.FromPath(path, doc.Bounds);

        session.LiftSelection()!.TargetRect = SKRect.Create(448, 448, 128, 128);
        session.CommitFloating();
        Assert.Equal(new SKRectI(448, 448, 512, 512), session.Selection!.Bounds);

        var again = session.LiftSelection()!;
        Assert.Equal(new SKSizeI(64, 64), again.PixelSize);
        again.TargetRect = SKRect.Create(100, 100, 64, 64);
        session.CommitFloating();
        Assert.Equal(SKColors.Red, Px(layer, 104, 132));
        Assert.Equal(SKColors.Red, Px(layer, 150, 132)); // 壓扁的話這裡是藍的
    }
}
