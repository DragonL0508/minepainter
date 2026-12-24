using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// undo 步驟握著的東西（圖層、原始高清來源）不能被別的路徑先釋放掉；
/// 步驟執行失敗不能讓它從堆疊消失、也不能停在半套。
/// 2026-12 整體審查找到的三個根因，對應「undo 後東西消失」與 Delete 時的 AccessViolation。
/// </summary>
public class UndoOwnershipTests
{
    private static SKBitmap Solid(int size, SKColor color)
    {
        var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(color);
        return bitmap;
    }

    [Fact]
    public void 過期的原始來源被讀過之後_重做不會掛回已釋放的原圖()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(128, 128, SKColors.Transparent));
        var doc = session.Document;
        var layer = Assert.IsType<RasterLayer>(doc.ActiveLayer);
        using var original = Solid(512, SKColors.Red);
        lock (doc.SyncRoot)
        {
            using var small = Solid(128, SKColors.Red);
            using var pixmap = small.PeekPixels();
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
            layer.SetPixelSource(new LayerPixelSource(SKImage.FromBitmap(original),
                new SKRectI(0, 0, 512, 512), SKMatrix.CreateScale(0.25f, 0.25f), SKPointI.Empty,
                SKRect.Create(0, 0, 128, 128), 0f, new SKSize(512, 512), layer.Surface.Revision));
        }

        EditCommands.EraseSelection(session);           // 來源 A → A'
        EditCommands.FillSelection(session);            // 像素變了，A' 過期但還掛著
        lock (doc.SyncRoot) _ = layer.ValidPixelSource; // 存檔／匯出／複製圖層都會讀這個
        Assert.True(session.Undo());                    // 復原填色
        Assert.True(session.Undo());                    // 復原清除
        Assert.True(session.Redo());                    // 重做清除：A' 被掛回來

        LayerPixelSource? source;
        lock (doc.SyncRoot) source = layer.ValidPixelSource;
        Assert.NotNull(source);
        Assert.True(source.Pixels.Handle != IntPtr.Zero,
            "圖層上掛著已釋放的原圖；下一次 Delete／存檔／匯出會 AccessViolation");
        EditCommands.EraseSelection(session);           // 當時閃退的那個動作，現在要能走完
    }

    [Fact]
    public void 新增圖層的步驟被淘汰後_復原刪除圖層像素還在()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(128, 128, SKColors.Transparent));
        var doc = session.Document;
        var history = session.History;

        var added = new RasterLayer { Name = "新圖層" };
        using (var red = Solid(64, SKColors.Red))
        using (var pixmap = red.PeekPixels())
            added.Surface.CopyFrom(pixmap, SKPointI.Empty);

        LayerCommands.InsertLayer(doc, history, doc.Root, doc.Root.Children.Count, added);
        EditCommands.FillSelection(session);    // 背景層上一步有記憶體成本的操作
        history.MemoryLimit = 1;                // 逼下一次 Push 淘汰舊步驟
        LayerCommands.RemoveLayer(doc, history, added);

        Assert.True(session.Undo());            // 復原刪除
        Assert.Same(doc, added.Document);
        Assert.True(added.Surface.Tiles.Count > 0,
            "復原刪除後圖層回來了，但像素已被淘汰的「新增圖層」步驟釋放掉");
    }

    [Fact]
    public void 新增圖層被復原後再做別的事_圖層才釋放()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(128, 128, SKColors.Transparent));
        var doc = session.Document;
        var added = new RasterLayer();
        using (var red = Solid(64, SKColors.Red))
        using (var pixmap = red.PeekPixels())
            added.Surface.CopyFrom(pixmap, SKPointI.Empty);

        LayerCommands.InsertLayer(doc, session.History, doc.Root, doc.Root.Children.Count, added);
        Assert.True(session.Undo());
        EditCommands.FillSelection(session);    // 清掉 redo：那個圖層再也回不來

        Assert.True(added.Surface.Tiles.Count == 0, "回不來的圖層沒有釋放，tile 會一直佔著");
    }

    [Fact]
    public void 平面化與向下合併被擠出歷史_回不來的圖層跟著釋放()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.White));
        var doc = session.Document;
        var history = session.History;
        history.MemoryLimit = 1; // 只留得住最新的一步

        var merged = AddRedLayer(session);
        Assert.True(LayerCommands.MergeLayerDown(doc, history, merged));
        Assert.NotEqual(0, merged.Surface.TileCount); // 還復原得回來
        var top = AddRedLayer(session);               // 合併那一步被擠掉
        Assert.Equal(0, merged.Surface.TileCount);

        var bottom = (RasterLayer)doc.Root.Children[0];
        Assert.True(LayerCommands.Flatten(doc, history));
        Assert.NotEqual(0, top.Surface.TileCount);
        EditCommands.FillSelection(session);          // 平面化那一步被擠掉
        Assert.Equal(0, top.Surface.TileCount);
        Assert.Equal(0, bottom.Surface.TileCount);
    }

    [Fact]
    public void 平面化復原後再做別的事_放掉的是平面化的結果()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.White));
        var doc = session.Document;
        AddRedLayer(session);
        Assert.True(LayerCommands.Flatten(doc, session.History));
        var flattened = (RasterLayer)doc.Root.Children.Single();

        Assert.True(session.Undo());
        EditCommands.FillSelection(session); // 清掉 redo

        Assert.Equal(0, flattened.Surface.TileCount);
        Assert.All(doc.Root.Children, child => Assert.NotEqual(0, ((RasterLayer)child).Surface.TileCount));
    }

    private static RasterLayer AddRedLayer(EditorSession session)
    {
        var layer = new RasterLayer();
        layer.Surface.Fill(new SKRectI(0, 0, 200, 200), SKColors.Red);
        var root = session.Document.Root;
        LayerCommands.InsertLayer(session.Document, session.History, root, root.Children.Count, layer);
        return layer;
    }

    /// <summary>原圖可能有上百 MB：縮放那一步走了，要由還在用它的圖層接手釋放，不能誰都不管。</summary>
    [Fact]
    public void 縮放那一步被擠出歷史_原圖交給圖層繼續用()
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(128, 128, SKColors.Red));
        var layer = Assert.IsType<RasterLayer>(session.Document.ActiveLayer);
        ImageCommands.ResizeImage(session, 64, 64); // 縮小：原本的 128×128 留成原始高清來源
        ImageCommands.ResizeImage(session, 96, 96); // 從同一張原圖重畫
        var original = layer.ValidPixelSource?.Pixels;
        Assert.NotNull(original);

        session.History.MemoryLimit = 1;
        EditCommands.SelectAll(session);
        Assert.Single(session.History.UndoStack);       // 前提：兩步縮放都被擠掉了
        Assert.NotEqual(IntPtr.Zero, original.Handle);  // 圖層還在用

        session.Dispose();
        Assert.True(PixelProbe.FreedSoon(original), "圖層關掉了，原圖還沒釋放");
    }

    [Fact]
    public void 復原失敗時_步驟留在堆疊而且不停在半套()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(64, 64, SKColors.Transparent));
        var history = session.History;
        var value = 1;
        var counter = new ActionHistoryEntry("計數", SKRectI.Empty, undo: _ => value = 0, redo: _ => value = 1);
        var broken = new ActionHistoryEntry("壞掉", SKRectI.Empty,
            undo: _ => throw new InvalidOperationException("測試用"), redo: _ => { });
        history.Push(new CompositeHistoryEntry("綑在一起", broken, counter)); // undo 反序：counter 先、broken 後

        Assert.Throws<InvalidOperationException>(() => session.Undo());

        Assert.Equal(1, value); // counter 已被退回去，沒有停在半套
        Assert.Single(history.UndoStack);
        Assert.Empty(history.RedoStack);
    }

    [Fact]
    public void 變形復原與重做_原始來源都還在()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(128, 128, SKColors.Transparent));
        var doc = session.Document;
        var layer = Assert.IsType<RasterLayer>(doc.ActiveLayer);
        using var original = Solid(512, SKColors.Red);
        lock (doc.SyncRoot)
        {
            using var small = Solid(128, SKColors.Red);
            using var pixmap = small.PeekPixels();
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
            layer.SetPixelSource(new LayerPixelSource(SKImage.FromBitmap(original),
                new SKRectI(0, 0, 512, 512), SKMatrix.CreateScale(0.25f, 0.25f), SKPointI.Empty,
                SKRect.Create(0, 0, 128, 128), 0f, new SKSize(512, 512), layer.Surface.Revision));
        }
        session.ActiveTool = session.Move;

        var t = session.BeginTransform()!;
        t.TargetRect = new SKRect(0, 0, 64, 64);
        t.Apply(preview: false);
        session.CommitTransform();
        LayerPixelSource? Source() { lock (doc.SyncRoot) return layer.ValidPixelSource; }
        Assert.NotNull(Source());

        Assert.True(session.Undo());
        var undone = Source();
        Assert.True(undone != null, "復原變形後原始來源不見了：快速模式的輸出會改拿代理像素放大");
        Assert.Equal(128f, undone.TargetRect.Width);

        Assert.True(session.Redo());
        var redone = Source();
        Assert.NotNull(redone);
        Assert.Equal(64f, redone.TargetRect.Width);
        Assert.True(redone.Pixels.Handle != IntPtr.Zero);
    }
}
