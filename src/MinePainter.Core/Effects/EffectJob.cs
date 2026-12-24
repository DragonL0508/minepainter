using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 領走的一份效果運算：來源與堆疊的快照，鎖外慢慢算。範圍都是圖層座標。
/// 取消（來源又變了、合成器暫停或停止）之後要把範圍還給快取，見 <see cref="LayerEffectCache.GiveBack"/>。
/// </summary>
internal sealed class EffectJob(LayerNode layer, CancellationToken ct) : IDisposable
{
    private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

    public LayerNode Layer { get; } = layer;
    public required IReadOnlyList<LayerEffect> Effects { get; init; }

    /// <summary>整串效果往外看、往外長的總距離。</summary>
    public required int Margin { get; init; }

    /// <summary>輸出只跟鄰近 <see cref="Margin"/> 內的來源有關（沒有整層來源、也不看畫布位置）：來源變了只影響附近。</summary>
    public required bool Local { get; init; }

    /// <summary>快取涵蓋的範圍（內容＋效果外擴）。</summary>
    public required SKRectI Region { get; init; }

    public required SKRectI Canvas { get; init; }         // 畫布落在哪裡；縮小了算的話跟 Region 一樣縮過
    public required SKPointI Offset { get; init; }        // 領工作當時的圖層位移（遮罩座標要用）
    public required float ContentRotation { get; init; }  // 這層唯一的文字物件的角度（見 EffectContext.ContentRotation）
    public required SKPointI PatternOrigin { get; init; } // 見 EffectContext.PatternOrigin；一律是原寸的

    public bool TakenAll;          // 領走的髒區；沒寫回時照這份還
    public SKRectI Taken;
    public bool Restacked;         // 堆疊換過：沒標髒的格也是舊的
    public bool Whole;             // 要嘛一次全換、要嘛作廢：沒有「先換波及不到的那幾格」
    public bool Full;              // 整層重算：寫回範圍以外的舊格一個都不留
    public SKRectI Write;          // 寫回的範圍（Compute 以外的部分是透明）
    public SKRectI Compute;        // 這次算的範圍
    public SKRectI? Touched;       // 效果只碰得到這幾格（tile 對齊），其餘等於底圖、直接共用；null＝整層都會變
    public RasterEffectSource? RasterSource; // 點陣圖層在鎖外才複製與點陣化
    public TileSnapshot? Previous; // 快取原本的格：沒變的沿用、只蓋到一部分的接著補

    public CancellationToken Token => _cts.Token;
    public bool Cancelled => _cts.IsCancellationRequested;

    /// <summary>只有快取會呼叫（它的鎖保證工作還沒結束、還沒 Dispose）。</summary>
    public void Cancel() => _cts.Cancel();

    /// <summary>釋放來源與舊格的引用；一次上百 MB，要在文件鎖外呼叫。</summary>
    public void Dispose()
    {
        RasterSource?.Dispose();
        Previous?.Dispose();
        _cts.Dispose();
    }
}
