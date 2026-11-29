using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>玩家頭像工具：拖出來的一定是正方形；放進去的圖層落在指定位置、一步復原。</summary>
public class SkinHeadToolTests
{
    [Fact]
    public void 拖出長方形也只回報正方形_點一下不回報()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(256, 256, SKColors.White));
        var tool = session.SkinHead;
        var boxes = new List<SKRectI>();
        tool.Boxed = boxes.Add;

        tool.OnPointerDown(new ToolPointerEvent(new SKPoint(100, 100), 1f), session);
        tool.OnPointerMove(new ToolPointerEvent(new SKPoint(60, 120), 1f), session);
        Assert.NotNull(session.Preview);
        tool.OnPointerUp(new ToolPointerEvent(new SKPoint(60, 120), 1f), session);
        Assert.Null(session.Preview);

        tool.OnPointerDown(new ToolPointerEvent(new SKPoint(10, 10), 1f), session);
        tool.OnPointerUp(new ToolPointerEvent(new SKPoint(10, 10), 1f), session);

        Assert.Equal([new SKRectI(60, 100, 100, 140)], boxes); // 邊長取較長的一軸、方向跟著指標
    }

    [Fact]
    public void 匯入圖層可指定位置且一步復原()
    {
        using var doc = ImageCodec.CreateBlankDocument(64, 64, SKColors.White);
        using var session = new EditorSession(doc);
        using var bitmap = new SKBitmap(new SKImageInfo(8, 8, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.Magenta);

        var layer = ImageCommands.ImportImageLayer(session, bitmap, "頭", new SKPointI(20, 30), "玩家頭像");

        using var output = MinePainter.Core.Documents.OutputRender.Render(doc);
        using var pixels = SKBitmap.FromImage(output);
        Assert.Equal(SKColors.Magenta, pixels.GetPixel(24, 34));
        Assert.Equal(SKColors.White, pixels.GetPixel(4, 4));
        Assert.Same(layer, doc.ActiveLayer);
        Assert.True(session.Undo());
        Assert.Single(doc.Root.Children);
    }
}
