using MinePainter.Core.Documents;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 文字（或轉成路徑的文字）平面化之後就是一般像素：橡皮擦要擦得掉。
/// 使用者 2026-12-19 回報擦不掉 —— 實際是那層掛著「故障」效果，畫面上凸出去的碎片是效果畫的、
/// 原圖那裡是空的；擦不到的地方要講清楚（先烙印）。
/// </summary>
public class FlattenThenEraseTests
{
    private static int Ink(Document doc)
    {
        using var image = OutputRender.Render(doc);
        using var bitmap = SKBitmap.FromImage(image);
        var count = 0;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
            if (bitmap.GetPixel(x, y).Alpha > 128) count++;
        return count;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void 平面化之後橡皮擦擦得掉(bool viaPath, bool nodeToolFirst)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(400, 200, SKColors.Transparent));
        var doc = session.Document;
        var layer = new RasterLayer { Name = "字" };
        lock (doc.SyncRoot)
        {
            doc.Root.Add(layer);
            layer.AddElement(new TextElement
            {
                Text = "擦掉我", FontFamily = "Microsoft JhengHei", FontSize = 72,
                Color = SKColors.Black, Position = new SKPoint(40, 50),
            });
            doc.ActiveLayer = layer;
        }

        if (viaPath) Assert.Equal(1, VectorCommands.TextToPath(doc, session.History, layer));
        if (nodeToolFirst) session.ActiveTool = session.Node;
        Assert.True(LayerCommands.FlattenText(doc, session.History, layer));
        Assert.False(layer.IsTextLayer);
        var before = Ink(doc);
        Assert.True(before > 500, $"平面化後應該有字（{before}）");

        string? message = null;
        session.Notified += m => message = m;
        session.ActiveTool = session.Eraser;
        session.Eraser.Settings.Radius = 300f;
        session.Eraser.Settings.Hardness = 1f;
        session.Eraser.Settings.Smoothing = 0f;
        session.Eraser.OnPointerDown(new ToolPointerEvent(new SKPoint(100, 100), 1f), session);
        session.Eraser.OnPointerMove(new ToolPointerEvent(new SKPoint(300, 100), 1f), session);
        session.Eraser.OnPointerUp(new ToolPointerEvent(new SKPoint(300, 100), 1f), session);

        Assert.Null(message);
        Assert.Equal(0, Ink(doc));
    }

    [Fact]
    public void 平面化後在效果畫出來的地方起筆_提示要先烙印()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(400, 200, SKColors.Transparent));
        var doc = session.Document;
        var layer = new RasterLayer { Name = "字" };
        lock (doc.SyncRoot)
        {
            doc.Root.Add(layer);
            layer.AddElement(new TextElement
            {
                Text = "擦掉我", FontFamily = "Microsoft JhengHei", FontSize = 72,
                Color = SKColors.Black, Position = new SKPoint(40, 50),
            });
            layer.SetEffects([Effects.LayerEffect.Create(new Effects.ObjectOutlineEffect { Width = 6 })]);
            doc.ActiveLayer = layer;
        }
        Assert.True(LayerCommands.FlattenText(doc, session.History, layer));
        Effects.LayerEffectRenderer.RenderLayerNow(doc, layer);
        var real = Effects.LayerEffectRenderer.ReadPixels(layer.Surface, doc.Bounds);
        var shown = Effects.LayerEffectRenderer.ReadPixels(layer.DisplaySurface, doc.Bounds);
        var onOutline = Array.FindIndex(shown, (p) => p >> 24 == 255) is var i && real[i] == 0 ? i : -1;
        Assert.True(onOutline >= 0, "第一個不透明像素應該落在外框上（原圖是空的）");
        var onGlyph = Array.FindIndex(real, p => p >> 24 == 255);

        string? message = null;
        session.Notified += m => message = m;
        session.ActiveTool = session.Eraser;
        session.Eraser.Settings.Radius = 2f;
        void Dab(int index)
        {
            var at = new ToolPointerEvent(new SKPoint(index % doc.Width + 0.5f, index / doc.Width + 0.5f), 1f);
            session.Eraser.OnPointerDown(at, session);
            session.Eraser.OnPointerUp(at, session);
        }

        Dab(onGlyph);
        Assert.Null(message); // 擦得到的地方不囉嗦
        Dab(onOutline);
        Assert.Contains("烙印", message);
    }
}
