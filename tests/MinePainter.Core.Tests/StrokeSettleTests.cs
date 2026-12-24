using MinePainter.Core.Compositing;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 有效果的圖層上快畫：放開之後效果還在算，畫面靠「舊的效果快取＋疊著的那一筆」撐住。
/// 這時起下一筆，遮罩要讓出來，上一筆卻不能跟著從畫面上消失。
/// </summary>
public class StrokeSettleTests
{
    /// <summary>照畫面的組法合成一格：效果快取＋還疊著的筆劃。</summary>
    private static unsafe uint[] Screen(EditorSession session, TileIndex idx)
    {
        var pixels = new uint[Tile.Size * Tile.Size];
        fixed (uint* address = pixels)
        {
            using var surface = SKSurface.Create(Tile.Info, (IntPtr)address, Tile.RowBytes);
            lock (session.Document.SyncRoot)
            {
                TileCompositing.CompositeGroup(session.Document.Root, surface, idx.ToPixelRect(),
                    session.StrokeBuffer, null, (null, false));
            }
            surface.Canvas.Flush();
        }
        return pixels;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 效果還沒追上就起下一筆_上一筆在畫面上一個像素都不變(bool eraser)
    {
        using var doc = ImageCodec.CreateBlankDocument(768, 256, SKColors.Transparent);
        using var session = new EditorSession(doc);
        var layer = (RasterLayer)doc.ActiveLayer!;
        layer.Offset = new SKPointI(17, -9); // 效果快取是圖層座標、筆劃是文件座標
        lock (doc.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(10, 20, 700, 240), SKColors.SteelBlue);
            layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 4 })]);
        }
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        session.Compositor.Suspend(); // 效果從這裡開始追不上

        static ToolPointerEvent At(float x, float y) => new(new SKPoint(x, y), 1f);
        var cell = new TileIndex(0, 0);
        var clean = Screen(session, cell);
        session.Foreground = new SKColor(250, 40, 40);
        BrushTool tool = eraser ? session.Eraser : session.Brush;
        tool.Settings.Radius = 14f;
        tool.Settings.Opacity = 0.6f;
        tool.OnPointerDown(At(60, 60), session);
        tool.OnPointerMove(At(200, 120), session);
        tool.OnPointerUp(At(200, 120), session);
        Assert.True(session.StrokeBuffer.IsLingering, "前提：放開之後那一筆還疊著");
        var before = Screen(session, cell);
        Assert.False(before.AsSpan().SequenceEqual(clean), "前提：畫面上看得到上一筆");

        tool.OnPointerDown(At(600, 60), session); // 下一筆在另一頭

        Assert.False(session.StrokeBuffer.IsLingering);
        Assert.True(before.AsSpan().SequenceEqual(Screen(session, cell)), "新的一筆一開始，上一筆就閃掉或變了樣");

        // 墊進舊快取的那一筆只是撐場面：效果追上之後，畫面就是整層從頭算的樣子
        tool.OnPointerUp(At(600, 60), session);
        LayerEffectRenderer.RenderLayerNow(doc, layer);
        var area = new SKRectI(-256, -256, 1024, 512);
        Assert.True(EffectReference.FromScratch(layer, area).AsSpan()
            .SequenceEqual(LayerEffectRenderer.ReadPixels(layer.FxCache.Surface, area)), "墊進快取的筆劃沒有被蓋掉");
    }
}
