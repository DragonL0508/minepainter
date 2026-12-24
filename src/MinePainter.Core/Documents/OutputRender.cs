using MinePainter.Core.Compositing;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Documents;

/// <summary>
/// 輸出用的算繪：快速模式（見 <see cref="Document.OutputWidth"/>）下，畫布是縮小的代理，
/// 真正要出圖時把整份文件複製一份、放大成專案的解析度再合成。
///
/// 「放大」不是把合成好的圖拉大 —— 那樣只是一張模糊的 1080p。這裡放大的是**文件本身**：
/// 　• 文字、形狀：以新尺寸重新排版／重畫（4K 上就是 4K 的清晰度）
/// 　• 效果堆疊：像素長度的參數（外框寬度、模糊半徑、陰影距離…）與遮罩跟著放大後重算
/// 　• 有「原始高清來源」的像素（放進來的圖、轉快速模式前的像素）：從原圖重畫
/// 　• 筆刷畫上去的像素：只能重新取樣（這是快速模式唯一會失真的東西，UI 要講清楚）
/// 縮放規則全在 <see cref="ScaleRules"/>，與「調整影像大小」共用。
/// </summary>
public static class OutputRender
{
    /// <summary>這份文件輸出時該有的樣子。一般模式＝直接合成。</summary>
    public static SKImage Render(Document doc, IProgress<double>? progress = null,
        ResampleMode resample = ResampleMode.Bicubic)
    {
        if (!doc.IsFastMode)
        {
            var image = Compositor.RenderComposite(doc);
            progress?.Report(1);
            return image;
        }

        // 複製放大占前六成（逐層報），合成占後四成
        var scaling = progress == null ? null : new Progress<double>(v => progress.Report(v * 0.6));
        using var scaled = CloneScaled(doc, doc.OutputWidth, doc.OutputHeight, resample, scaling, clampEffects: false);
        progress?.Report(0.6);
        var result = Compositor.RenderComposite(scaled);
        progress?.Report(1);
        return result;
    }

    /// <summary>
    /// 拍一份只給輸出讀的凍結複本：tile、物件與算好的效果都共用，鎖內只花幾毫秒。輸出一算就是幾百毫秒，
    /// 握著原文件的鎖算會卡住介面；分段放鎖，浮動面板（進度視窗擋不到）又會插進來改文件，出來的圖一半新一半舊。
    /// 複本沒有別人看得到，讀它不必上鎖。要讀原始高清來源的，先 <see cref="LayerPixelSource.HoldPixels"/> 再拍。
    /// </summary>
    /// <param name="only">只拍這個節點（連同它底下的）；null＝整份文件。</param>
    internal static Document Freeze(Document doc, LayerNode? only = null)
    {
        lock (doc.SyncRoot)
        {
            var frozen = new Document(doc.Width, doc.Height) { Dpi = doc.Dpi }; // .psd 要寫進檔案
            IReadOnlyList<LayerNode> sources = only != null ? [only] : doc.Root.Children;
            CopyInto(frozen.Root, sources);

            // 群組與物件的合成快取不帶：裡面可能有畫到一半的筆劃。效果快取的像素已經跟著複製過來，
            // 「算好了」要等複本都掛上去才補記，掛的時候會標髒
            foreach (var (live, copy) in Document.WithDescendants(sources).Zip(frozen.Descendants()))
            {
                var (from, to) = (live.FxCache, copy.FxCache);
                if (!from.UpToDate)
                {
                    to.ClearTiles(); // 剛好又被改過：那是舊的樣子，讓複本自己重算
                    to.Rendered = false;
                    continue;
                }
                to.DirtyAll = false;
                (to.LastRegion, to.LastClipped, to.LastCanvas) = (from.LastRegion, from.LastClipped, from.LastCanvas);
                (to.LastOffset, to.HasLastOffset) = (from.LastOffset, from.HasLastOffset);
            }
            return frozen;
        }
    }

    /// <summary>
    /// 複製整份文件並縮放到指定尺寸（不動原文件、不進 undo）。
    /// 「以一般模式開啟快速模式的專案」與「開檔時轉成快速模式」用的也是這個。
    /// 複本與原文件完全獨立（原始來源的像素會複製一份），原文件之後釋放也沒關係。
    /// </summary>
    /// <param name="clampEffects">
    /// 效果的像素長度夾在滑桿範圍內。複本要當正式文件用（開檔轉模式）時要夾，之後才調得動；
    /// 只是輸出用的暫時複本不夾，4K 上外框該多粗就多粗。
    /// </param>
    public static Document CloneScaled(Document doc, int width, int height,
        ResampleMode resample = ResampleMode.Bicubic, IProgress<double>? progress = null,
        bool clampEffects = true)
    {
        var clone = new Document(Math.Max(1, width), Math.Max(1, height)) { Dpi = doc.Dpi, Print = doc.Print };
        var sx = clone.Width / (float)doc.Width;
        var sy = clone.Height / (float)doc.Height;
        using var hold = LayerPixelSource.HoldPixels(); // 原圖是借來的：重畫要好幾百毫秒，途中不能被釋放
        lock (doc.SyncRoot) CopyInto(clone.Root, doc.Root.Children); // 鎖內只加引用，重取樣留到鎖外

        var nodes = clone.Descendants().ToList();
        var budget = new ScaleRules.Budget();
        for (var i = 0; i < nodes.Count; i++)
        {
            // 要當正式文件用的複本，原文件隨後會釋放：原始來源的像素不能共用
            ScaleRules.ScaleNode(nodes[i], sx, sy, resample, clone.Bounds, budget, clampEffects, shareSource: !clampEffects);
            progress?.Report((i + 1) / (double)nodes.Count);
        }
        progress?.Report(1);
        return clone;
    }

    private static void CopyInto(GroupLayer to, IReadOnlyList<LayerNode> nodes)
    {
        foreach (var node in nodes)
        {
            var copy = ContentDraft.Copy(node);
            to.Add(copy);
            if (node is GroupLayer group) CopyInto((GroupLayer)copy, group.Children);
        }
    }

    /// <summary>
    /// 這一層在輸出解析度下的樣子（原始高清來源重畫＋效果堆疊放大後算好），包成新的原始高清來源。
    /// 快速模式下「烙印效果」與「去背前先平面化」靠這個保留高清：代理上的像素照樣烙，
    /// 但來源換成輸出解析度算出來的那份，之後輸出仍是從它重畫。
    /// 不是快速模式、這層沒有有效來源、或結果太大（<see cref="ScaleRules.MaxSourcePixels"/>）時回 null。
    /// 回傳的 Revision 未對齊，呼叫端要設。可能很慢（4K 上跑一遍效果），別在鎖內呼叫。
    /// </summary>
    internal static LayerPixelSource? RenderLayerAsSource(Document doc, RasterLayer layer)
    {
        if (!doc.IsFastMode || layer.ValidPixelSource == null) return null;
        var sx = doc.OutputWidth / (float)doc.Width;
        var sy = doc.OutputHeight / (float)doc.Height;

        using var temp = new Document(doc.OutputWidth, doc.OutputHeight);
        RasterLayer copy;
        lock (doc.SyncRoot) copy = (RasterLayer)ContentDraft.Copy(layer);
        temp.Root.Add(copy);
        ScaleRules.ScaleNode(copy, sx, sy, ResampleMode.Bicubic, temp.Bounds, new ScaleRules.Budget(), clampEffects: false);

        if (copy.HasActiveEffects) LayerEffectRenderer.RenderLayerNow(temp, copy);
        var surface = copy.HasActiveEffects && copy.FxCache.Rendered ? copy.FxCache.Surface : copy.Surface;
        var region = surface.ExactContentBounds();
        if (region.Width <= 0 || region.Height <= 0) return null;
        if ((long)region.Width * region.Height > ScaleRules.MaxSourcePixels) return null;

        // 複本的 Offset 是 0：表面座標＝輸出 doc 座標；除回比例就是代理 doc 座標
        return new LayerPixelSource(surface.ToImage(region), region, SKMatrix.CreateScale(1 / sx, 1 / sy), layer.Offset,
            SKRect.Create(region.Left / sx, region.Top / sy, region.Width / sx, region.Height / sy),
            0f, new SKSize(region.Width, region.Height), 0);
    }
}
