using MinePainter.App.Rendering;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>「縮小時用降取樣貼圖」關掉的時候。整個程式共用一個開關，不能跟別的畫面測試同時跑。</summary>
[Collection("畫面開關")]
public class LodSwitchTests
{
    [Fact]
    public void 關掉降取樣_圖層多到裝不下也補得齊_放著不動不會一直重畫()
    {
        var doc = ImageCodec.CreateBlankDocument(1024, 768, SKColors.White);
        lock (doc.SyncRoot)
        {
            for (var i = 0; i < 3; i++)
            {
                var layer = new RasterLayer();
                foreach (var cell in TileIndex.CoveringRect(doc.Bounds))
                    layer.Surface.Fill(cell.ToPixelRect(), new SKColor((byte)(60 * cell.X), (byte)(80 * cell.Y), (byte)(90 * i)));
                doc.Root.Add(layer);
            }
        }
        using var session = FrameStage.Open(doc);
        using var stage = new FrameStage();
        stage.Renderer.ImageCacheBudgetBytes = 8 * Tile.BytesPerTile; // 看得到的原寸貼圖，三層就要 18 格
        const long upload = 2 * Tile.BytesPerTile;
        GpuLayerRenderer.LodEnabled = false;
        try
        {
            stage.Frame(session, ViewportTransform.Identity, budget: upload);
            for (var more = 0; stage.Renderer.NeedsAnotherFrame; more++)
            {
                Assert.True(more < 20, "一直補不完");
                stage.Frame(session, ViewportTransform.Identity, changed: false, budget: upload);
            }
            stage.Frame(session, ViewportTransform.Identity, budget: upload);
            Assert.Equal(0, stage.Renderer.LastUploads);
            Assert.False(stage.Renderer.NeedsAnotherFrame);
        }
        finally
        {
            GpuLayerRenderer.LodEnabled = true;
        }
    }
}

[CollectionDefinition("畫面開關", DisableParallelization = true)]
public sealed class RenderSwitchCollection;
