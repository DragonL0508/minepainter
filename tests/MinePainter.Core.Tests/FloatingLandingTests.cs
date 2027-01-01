using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 浮動內容的落地與取消：只動真的要動的格，拖曳中不驚動效果；
/// 放開就先在背景算好的落地，結果要跟按 Enter 才算的一模一樣。
/// </summary>
public class FloatingLandingTests
{
    private const int Size = 1024;

    private static EditorSession NewSession(out RasterLayer layer, bool defer = false)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(Size, Size, SKColors.White)) { DeferStamping = defer };
        layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot) layer.Surface.Fill(new SKRectI(80, 80, 700, 600), new SKColor(40, 90, 200));
        return session;
    }

    /// <summary>每個像素都不一樣、大半是半透明的：取樣差一點、疊錯底下的內容都看得出來。</summary>
    private static SKImage Pattern(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            bitmap.SetPixel(x, y, new SKColor((byte)(x * 7), (byte)(y * 5), (byte)(x ^ y), (byte)Math.Min(255, (x + y) % 400)));
        return SKImage.FromBitmap(bitmap);
    }

    [Fact]
    public void 沒縮放的落地_只動蓋到的格()
    {
        using var session = NewSession(out var layer);
        var before = layer.Surface.Tiles.ToDictionary(p => p.Key, p => p.Value);

        session.PasteImage(Pattern(Tile.Size, Tile.Size), new SKPointI(Tile.Size, Tile.Size)); // 剛好一格
        session.CommitFloating();

        foreach (var (idx, tile) in before)
        {
            var kept = ReferenceEquals(tile, layer.Surface.GetTileForRead(idx));
            Assert.True(kept == (idx != new TileIndex(1, 1)), $"{idx}：{(kept ? "內容沒有落下來" : "沒蓋到的格也被重寫，白佔記憶體又要重傳貼圖")}");
        }
    }

    [Fact]
    public void 取消提起_只還原挖過的那一格()
    {
        using var session = NewSession(out var layer);
        using var path = new SKPath();
        path.AddRect(SKRect.Create(300, 300, 100, 100));
        session.Selection = SelectionMask.FromPath(path, session.Document.Bounds);
        var hole = TileIndex.FromPixel(300, 300);
        var original = layer.Surface.GetTileForRead(hole);

        Assert.NotNull(session.LiftSelection());
        Assert.NotSame(original, layer.Surface.GetTileForRead(hole));
        var revision = layer.Surface.Revision;
        session.CancelFloating();

        Assert.Same(original, layer.Surface.GetTileForRead(hole));
        Assert.Equal(revision + 1, layer.Surface.Revision); // 一格＝一次；其餘的本來就沒變，不必放回去
    }

    [Fact]
    public void 帶外框的圖層上_貼上_拖曳_取消都不重算效果()
    {
        using var session = NewSession(out var layer);
        var doc = session.Document;
        lock (doc.SyncRoot)
        {
            layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 3 })]);
            doc.Root.Add(new RasterLayer { Name = "上面" }); // 上面還有圖層：浮動內容得由合成器畫，每一步都要通知它
        }
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        void AssertUntouched(string step)
        {
            lock (doc.SyncRoot) Assert.True(layer.FxCache.UpToDate, $"{step}：圖層自己的像素沒變，效果卻被標成要重算");
        }
        AssertUntouched("前置");

        session.ActiveTool = session.Move;
        session.PasteImage(Pattern(200, 150), new SKPointI(100, 100));
        Assert.False(session.IsFloatingOverlaid);
        AssertUntouched("貼上");

        var recomposed = 0;
        doc.Changed += _ => Interlocked.Increment(ref recomposed);
        session.Move.OnPointerDown(new ToolPointerEvent(new SKPoint(200, 170), 1f), session);
        session.Move.OnPointerMove(new ToolPointerEvent(new SKPoint(260, 210), 1f), session);
        session.Move.OnPointerUp(new ToolPointerEvent(new SKPoint(260, 210), 1f), session);
        Assert.Equal(SKRect.Create(160, 140, 200, 150), session.Floating!.TargetRect); // 前置：真的拖到了
        Assert.True(recomposed > 0, "合成器沒收到通知，畫面上的浮動內容不會跟著走");
        AssertUntouched("拖曳");

        session.CancelFloating();
        AssertUntouched("取消");
    }

    public enum After { Nothing, MovedAgain, LayerPainted, CanvasResized }

    /// <summary>貼上、拖到 <paramref name="target"/> 放開；<paramref name="defer"/>＝先在背景算（App 的樣子）。</summary>
    /// <param name="target">空的＝貼上就沒再動過。</param>
    private static EditorSession Landed(bool defer, SKRect target, After after, out RasterLayer layer)
    {
        var session = NewSession(out layer, defer);
        session.PasteImage(Pattern(700, 500), new SKPointI(40, 30));
        if (!target.IsEmpty)
        {
            session.Floating!.TargetRect = target;
            session.EndFloatingGesture();
        }
        switch (after)
        {
            case After.MovedAgain:
                session.Floating!.TargetRect = SKRect.Create(480f, 300f, 610f, 380f);
                break;
            case After.LayerPainted:
                lock (session.Document.SyncRoot) layer.Surface.Fill(new SKRectI(200, 100, 300, 900), SKColors.Orange);
                break;
            case After.CanvasResized:
                lock (session.Document.SyncRoot) session.Document.SetSize(300, 200);
                break;
        }
        session.CommitFloating(keepPastedSelection: true); // 選取也要比
        Assert.Null(session.Floating);
        return session;
    }

    public static TheoryData<float, float, float, float, After> Landings()
    {
        var cases = new TheoryData<float, float, float, float, After>();
        foreach (var after in Enum.GetValues<After>())
        {
            cases.Add(0, 0, 0, 0, after);              // 貼上就沒再動
            cases.Add(130, 90, 700, 500, after);       // 只搬過（照抄）
            cases.Add(100.5f, 60, 333, 241.25f, after); // 縮放過（重取樣）
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Landings))]
    public void 放開就先在背景算的落地_跟按Enter才算的逐位元相同_之後又變過就作廢重算(
        float x, float y, float width, float height, After after)
    {
        var target = SKRect.Create(x, y, width, height);
        using var ahead = Landed(defer: true, target, after, out var actual);
        using var direct = Landed(defer: false, target, after, out var expected);

        var region = new SKRectI(-64, -64, Size + 64, Size + 64);
        using (var a = ImageCommands.ReadRegion(expected.Surface, region))
        using (var b = ImageCommands.ReadRegion(actual.Surface, region))
            Assert.True(a.GetPixelSpan().SequenceEqual(b.GetPixelSpan()), "背景算好的跟當場算的像素不一樣");

        var (want, got) = (direct.Selection!, ahead.Selection!);
        Assert.Equal(want.Bounds, got.Bounds);
        foreach (var idx in TileIndex.CoveringRect(want.Bounds))
            Assert.True(AlphaOf(want, idx).SequenceEqual(AlphaOf(got, idx)), $"選取在 {idx} 不一樣");

        static ReadOnlySpan<byte> AlphaOf(SelectionMask selection, TileIndex idx) => selection.Mask.GetForRead(idx)?.Alpha;
    }

    [Fact]
    public void 背景還在算就取消_圖層原封不動_關掉分頁也不會踩到放掉的像素()
    {
        var session = NewSession(out var layer, defer: true);
        var before = layer.Surface.Tiles.ToDictionary(p => p.Key, p => p.Value);

        session.PasteImage(Pattern(700, 500), new SKPointI(40, 30));
        session.Floating!.TargetRect = SKRect.Create(100, 60, 900, 800);
        session.EndFloatingGesture();
        session.CancelFloating();
        Assert.Equal(before.Count, layer.Surface.TileCount);
        foreach (var (idx, tile) in before) Assert.Same(tile, layer.Surface.GetTileForRead(idx));

        session.PasteImage(Pattern(700, 500), new SKPointI(40, 30));
        session.Floating!.TargetRect = SKRect.Create(100, 60, 900, 800);
        session.EndFloatingGesture();
        session.Dispose();
    }
}
