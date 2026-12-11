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
