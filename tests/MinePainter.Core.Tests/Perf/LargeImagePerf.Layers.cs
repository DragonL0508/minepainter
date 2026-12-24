using System.Diagnostics;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void LayerOps() => Run("圖層", () =>
    {
        Scene(LayerCommandsAndThumbnails);
        Scene(AutoAlignOntoPhoto);
    });

    private void LayerCommandsAndThumbnails()
    {
        using var s = PhotoSession();
        var doc = s.Document;
        var photo = (RasterLayer)doc.ActiveLayer!;

        // 縮圖尺寸照 App：圖層面板的列 48×38、分頁上的整份文件 46×34、圖層屬性視窗 176×132
        Measure(s, "圖層縮圖 48×38", () => Thumbnail(doc, photo, 48, 38));
        Measure(s, "整份文件縮圖 46×34", () => Thumbnail(doc, doc.Root, 46, 34));
        Measure(s, "圖層屬性預覽 176×132", () => Thumbnail(doc, photo, 176, 132));
        RefreshThumbnail(s, photo);

        Command(s, "新增圖層", () => AddLayer(s));
        s.SetActiveLayer(photo);

        Measure(s, "複製圖層", () => Must(LayerCommands.DuplicateNode(doc, s.History, photo) != null, "複製不了"), Wait.Canvas);
        UndoRedo(s, "複製圖層");
        var top = doc.Root.Children[^1] as RasterLayer ?? throw new InvalidOperationException("複本不在最上層");

        // 以下都是兩張滿版相片疊在一起：改上層的屬性＝整張畫布重新合成
        Command(s, "改不透明度 100%→50%", () => LayerCommands.SetOpacity(doc, s.History, top, 0.5f));
        Measure(s, "切換可見性（隱藏上層）", () => LayerCommands.SetVisible(doc, s.History, top, false), Wait.Canvas);
        Measure(s, "切換可見性（顯示上層）", () => LayerCommands.SetVisible(doc, s.History, top, true), Wait.Canvas);
        UndoRedo(s, "切換可見性（顯示上層）");
        Measure(s, "整份文件縮圖 46×34（兩層）", () => Thumbnail(doc, doc.Root, 46, 34));

        Command(s, "向下合併", () => Must(LayerCommands.MergeLayerDown(doc, s.History, top), "合併不了"));
        Command(s, "平面化（兩層）", () => Must(LayerCommands.Flatten(doc, s.History), "沒有東西可平面化"));

        var text = new RasterLayer { Name = "文字" };
        text.AddElement(new TextElement { Text = "平面化文字", Position = P(600, 1200), FontSize = P(1300, 0).X });
        LayerCommands.InsertLayer(doc, s.History, doc.Root, doc.Root.Children.Count, text);
        WaitForCanvas(s);
        Command(s, "平面化文字（橫跨畫布的大字）", () => Must(LayerCommands.FlattenText(doc, s.History, text), "沒有文字"));
    }

    /// <summary>
    /// 自動對位：下面是縮到 37% 的相片，上面是滿版去背圖；貼上的（浮動）與已經是圖層的各量一次。
    /// 「下面有兩份」是要比最多次的情形：留著原圖的那份認出來之後，還得看疊在它上面的是不是同一張。
    /// </summary>
    private void AutoAlignOntoPhoto()
    {
        // 漸層加雜訊的那張相片縮小之後什麼都不剩，沒有東西可以對，另外生一張
        using var photo = AlignScene.Photo(_w, _h, 7);
        using var cut = AlignScene.CutOut(photo, 7, out _);
        using var below = AlignScene.Place(photo, _w, _h, SKRect.Create(_w * 0.1f, _h * 0.07f, _w * 0.37f, _h * 0.37f));
        using var s = AlignScene.Open(below);
        WaitForCanvas(s);

        Must(s.PasteImage(SKImage.FromBitmap(cut), SKPointI.Empty), "貼不上去");
        Align(s, "自動對位（貼上的）");
        s.CancelFloating();

        var layer = AlignScene.AddLayer(s.Document, cut, SKPointI.Empty);
        lock (s.Document.SyncRoot) s.Document.ActiveLayer = layer;
        WaitForCanvas(s);
        Align(s, "自動對位（圖層）");

        using var twice = AlignScene.Open(photo);
        twice.BeginTransform()!.TargetRect = new SKRect(0, 0, _w * 0.9f, _h * 0.9f);
        twice.CommitTransform();
        var upper = AlignScene.AddLayer(twice.Document, below, SKPointI.Empty);
        lock (twice.Document.SyncRoot) twice.Document.ActiveLayer = upper;
        WaitForCanvas(twice);
        Must(twice.PasteImage(SKImage.FromBitmap(cut), SKPointI.Empty), "貼不上去");
        Align(twice, "自動對位（貼上的，下面有兩份）");

        void Align(EditorSession session, string op)
        {
            AutoAlign? align = null;
            Measure(session, $"{op}：按下", () => align = AutoAlign.Begin(session, out _), Wait.None);
            var waited = 0.0;
            Measure(session, $"{op}：背景計算", () =>
            {
                var work = Task.Run(align!.Run);
                while (!work.Wait(5))
                {
                    var asked = Stopwatch.GetTimestamp();
                    lock (session.Document.SyncRoot) waited = Math.Max(waited, Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                }
            }, Wait.None);
            Write($"{op}：背景計算期間等文件鎖最久", Ms(waited));
            Measure(session, $"{op}：換到新位置", () => Must(align!.Land(), "找不到對得上的位置"), Wait.None);
            align?.Dispose();
        }
    }

    /// <summary>新增圖層，照 App 的做法（MainWindow.OnAddLayerClicked）：插在作用中圖層上面並切過去。</summary>
    private static void AddLayer(EditorSession s)
    {
        var doc = s.Document;
        var active = doc.ActiveLayer;
        var parent = active?.Parent ?? doc.Root;
        var index = active?.Parent != null ? parent.IndexOf(active) + 1 : parent.Children.Count;
        var layer = new RasterLayer { Name = $"圖層 {parent.Children.Count + 1}" };
        LayerCommands.InsertLayer(doc, s.History, parent, index, layer);
        lock (doc.SyncRoot) doc.ActiveLayer = layer;
    }

    /// <summary>
    /// 改了一格之後更新一列縮圖，照 App 的背景執行緒（Rendering.LayerThumbnail）拆開量：抄內容握著文件鎖，
    /// 畫的時候不握；內容沒變的列只有抄這一步。介面執行緒只排隊，不在這裡面。
    /// </summary>
    private void RefreshThumbnail(EditorSession s, RasterLayer layer)
    {
        var doc = s.Document;
        lock (doc.SyncRoot) layer.Surface.GetTileForWrite(new TileIndex(1, 1));
        LayerThumbnailScene? scene = null;
        try
        {
            if (!Measure(s, "更新縮圖：抄內容（背景，握著文件鎖）", () => scene = LayerThumbnailScene.Capture(doc, layer))) return;
            Measure(s, "更新縮圖：畫 48×38（背景，不握鎖）",
                () => Thumbnail(48, 38, canvas => LayerThumbnailRenderer.Draw(canvas, scene!, 48, 38)));
            Measure(s, "更新縮圖：內容沒變（背景，握著文件鎖）",
                () => Must(LayerThumbnailScene.Capture(doc, layer, scene) == null, "內容沒變卻要重畫"));
        }
        finally
        {
            scene?.Dispose();
        }
    }

    /// <summary>畫一張縮圖：開一張盒子大小的表面交給 LayerThumbnailRenderer。</summary>
    private static void Thumbnail(Document doc, LayerNode node, int width, int height) =>
        Thumbnail(width, height, canvas => LayerThumbnailRenderer.Draw(canvas, doc, node, width, height));

    private static void Thumbnail(int width, int height, Action<SKCanvas> draw)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas);
        surface.Canvas.Flush();
    }
}
