using System.Diagnostics;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    private const int StackedLayers = 5;

    [Fact]
    public void IoOps() => Run("IO", () =>
    {
        Scene(() => InTempFolder(SaveExportOpen));
        Scene(() => InTempFolder(SaveManyLayers));
        Scene(() => InTempFolder(SaveSparseAndMasked));
        Scene(() => InTempFolder(SaveFastModeProject));
    });

    private static void InTempFolder(Action<string> body)
    {
        // 暫存檔放在輸出檔旁邊：同一顆磁碟，寫檔的數字才跟輸出檔所在的環境一致
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(OutPath!))!, $"perf-io-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            body(folder);
        }
        finally
        {
            // 量完就刪：幾個檔加起來幾百 MB，留著只會把暫存資料夾塞滿
            Directory.Delete(folder, recursive: true);
        }
    }

    private void SaveExportOpen(string folder)
    {
        var mpp = Path.Combine(folder, "photo.mpp");
        var png = Path.Combine(folder, "photo.png");
        var jpg = Path.Combine(folder, "photo.jpg");

        using (var s = PhotoSession())
        {
            var doc = s.Document;
            if (Measure(s, "存 .mpp", () => MppFormat.Save(doc, mpp))) Note($"photo.mpp {FileSize(mpp)}");

            lock (doc.SyncRoot)
            {
                ((RasterLayer)doc.ActiveLayer!).Surface.Fill(SKRectI.Create(_w / 4, _h / 4, 300, 200), SKColors.Red);
            }
            Measure(s, "按下存檔（拍下這一刻，寫檔在背景）", () => new MppFormat.Capture(doc).Dispose());
            Measure(s, "再存一次 .mpp（只改了幾格）", () => MppFormat.Save(doc, mpp));
            MeasureInBackground(s, "自動備份", () => MppFormat.Save(doc, Path.Combine(folder, "backup.mpp"), background: true));

            Measure(s, "整張合成（存檔縮圖與匯出共用）", () => Compositor.RenderComposite(doc).Dispose());
            if (MeasureInBackground(s, "匯出 PNG", () => MppFormat.Export(doc, png))) Note($"photo.png {FileSize(png)}");
            if (Measure(s, "匯出 JPG（品質 92）", () => MppFormat.Export(doc, jpg))) Note($"photo.jpg {FileSize(jpg)}");

            // 3D LUT 只能逐像素算，是合成裡最貴的一種圖層；有它的文件連畫面都是合成器畫的
            Measure(s, "放上 3D LUT 調整圖層", () => LayerCommands.InsertLayer(doc, s.History, doc.Root, 1,
                new AdjustmentLayer(new LutAdjustment())), Wait.Canvas);
            Measure(s, "整張合成：加一張 3D LUT 調整圖層", () => Compositor.RenderComposite(doc).Dispose());
        }

        OpenFile("開 .mpp", () => MppFormat.Load(mpp));
        OpenFile("開 PNG", () => ImageCodec.LoadAsDocument(png));
        OpenFile("開 JPG", () => ImageCodec.LoadAsDocument(jpg));
    }

    private void SaveManyLayers(string folder)
    {
        var mpp = Path.Combine(folder, "layers.mpp");
        using (var s = PhotoSession())
        {
            var doc = s.Document;
            for (var i = 1; i < StackedLayers; i++) LayerCommands.DuplicateNode(doc, s.History, doc.ActiveLayer!);
            WaitForCanvas(s);
            Measure(s, $"整張合成：{StackedLayers} 層", () => Compositor.RenderComposite(doc).Dispose());

            // 群組的格子快取裡可能有畫到一半的筆劃，整張合成不拿來用，整組重合一次
            LayerCommands.GroupNodes(doc, s.History, doc.Root.Children.ToList());
            WaitForCanvas(s);
            Measure(s, $"整張合成：{StackedLayers} 層收在一個群組裡", () => Compositor.RenderComposite(doc).Dispose());
            Must(s.Undo(), "收進群組沒有進 undo");

            if (Measure(s, $"存 .mpp：{StackedLayers} 層", () => MppFormat.Save(doc, mpp))) Note($"layers.mpp {FileSize(mpp)}");
        }
        OpenFile($"開 .mpp：{StackedLayers} 層", () => MppFormat.Load(mpp));
    }

    /// <summary>兩個角落各畫一筆的圖層：存一次再打開之後，中間空的地方不該變成滿滿的格子。</summary>
    private void SaveSparseAndMasked(string folder)
    {
        var mpp = Path.Combine(folder, "sparse.mpp");
        using var doc = new Document(_w, _h);
        var layer = new RasterLayer { Name = "兩個角落各一筆" };
        layer.Surface.Fill(SKRectI.Create(20, 20, 200, 200), SKColors.Red);
        layer.Surface.Fill(SKRectI.Create(_w - 220, _h - 220, 200, 200), SKColors.Blue);
        lock (doc.SyncRoot) doc.Root.Add(layer);
        Measure(null, "存 .mpp：稀疏圖層", () => MppFormat.Save(doc, mpp));
        Document? loaded = null;
        if (Measure(null, "開 .mpp：稀疏圖層", () => loaded = MppFormat.Load(mpp)))
        {
            Write($"稀疏圖層重開之後佔幾格（存之前 {layer.Surface.TileCount} 格）",
                $"{((RasterLayer)loaded!.Root.Children[0]).Surface.TileCount}");
        }
        loaded?.Dispose();

        // 整張畫布大小的遮罩：一張在圖層上、一張限制效果範圍（效果關著，不然量到的是算效果的時間）
        var alpha = new byte[_w * _h];
        for (var i = 0; i < alpha.Length; i++) alpha[i] = (byte)((i % _w + i / _w) >> 5);
        var region = new MaskSurface();
        var cell = alpha.AsSpan(0, Math.Min(alpha.Length, MaskTile.Size * MaskTile.Size));
        foreach (var idx in TileIndex.CoveringRect(doc.Bounds)) cell.CopyTo(region.GetForWrite(idx).Alpha);
        region.ExtendBounds(doc.Bounds);
        lock (doc.SyncRoot)
        {
            layer.Mask = new LayerMask(doc.Bounds, alpha, 0);
            layer.SetEffects([LayerEffect.Create(new GaussianBlurEffect { Radius = 8 }, region) with { Enabled = false }]);
        }
        Measure(null, "存 .mpp：全幅圖層遮罩＋全幅效果遮罩", () => MppFormat.Save(doc, mpp));
        Document? masked = null;
        Measure(null, "開 .mpp：全幅圖層遮罩＋全幅效果遮罩", () => masked = MppFormat.Load(mpp));
        masked?.Dispose();
    }

    private void SaveFastModeProject(string folder)
    {
        var mpp = Path.Combine(folder, "fast.mpp");
        var (w, h) = FastMode.ProxySize(_w, _h);
        var project = new Document(w, h);
        project.SetOutputSize(_w, _h);
        using (var s = OpenSession(project))
        {
            var doc = s.Document;
            var built = ImageCommands.BuildImageLayer(doc, Photo, "相片"); // App 在背景做這一段
            Measure(s, "快速模式：把做好的圖層掛上去", () => ImageCommands.AttachImageLayer(s, built));
            Must(s.Undo(), "匯入圖層沒有進 undo");
            Measure(s, "快速模式：匯入大圖成圖層", () => ImageCommands.ImportImageLayer(s, Photo, "相片"));
            Measure(s, "快速模式：存 .mpp", () => MppFormat.Save(doc, mpp));
            MeasureInBackground(s, "快速模式：匯出 JPG", () => MppFormat.Export(doc, Path.Combine(folder, "fast.jpg")));
        }
        OpenFile("快速模式：開 .mpp", () => MppFormat.Load(mpp));
    }

    /// <summary>
    /// 背景做一件久的事，這條執行緒（App 裡就是介面執行緒）同時不停地拿文件鎖：
    /// 記做完花多久，以及等鎖最久的一次 —— 使用者這時候落筆就會頓那麼久。
    /// </summary>
    private bool MeasureInBackground(EditorSession s, string op, Action work)
    {
        var worst = 0.0;
        var measured = Measure(s, op, () =>
        {
            var job = Task.Run(work);
            while (!job.IsCompleted)
            {
                var asked = Stopwatch.GetTimestamp();
                lock (s.Document.SyncRoot)
                {
                }
                worst = Math.Max(worst, Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                Thread.Sleep(1);
            }
            job.GetAwaiter().GetResult(); // 背景失敗要記成 FAILED，不能當成做完
        });
        if (measured) Write($"{op}期間等文件鎖最久", Ms(worst));
        return measured;
    }

    /// <summary>
    /// 開檔分兩段記：讀檔解碼成文件，以及之後建 session、合成器把整張畫布合成完 ——
    /// 使用者要到第二段結束才看得到圖。
    /// </summary>
    private void OpenFile(string op, Func<Document> load)
    {
        Document? doc = null;
        if (!Measure(null, op, () => doc = load())) return;

        EditorSession? opened = null;
        Measure(null, $"{op}：接著建 session 到首次合成完成", () => opened = OpenSession(doc!));
        if (opened != null) opened.Dispose();
        else doc!.Dispose(); // session 沒建起來就沒有人替它釋放文件
    }

    private static string FileSize(string path) => $"{new FileInfo(path).Length / 1048576.0:0.0} MB";
}
