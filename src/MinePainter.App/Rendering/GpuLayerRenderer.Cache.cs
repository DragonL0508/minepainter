using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>貼圖留多久、什麼時候放掉。</summary>
public sealed unsafe partial class GpuLayerRenderer
{
    /// <summary>此 viewport 保留的貼圖預算；不含離屏、遮色片與筆劃的貼圖。</summary>
    public long ImageCacheBudgetBytes { get; set; } = Core.Compositing.Compositor.DefaultBudgetBytes;

    /// <summary>現在留著的貼圖位元組數；一幀畫到一半時可以暫時超過預算。</summary>
    public long CachedImageBytes => _blocks.Count * (long)Tile.BytesPerTile;

    private IntPtr _contextHandle;
    private Thread? _renderThread;
    private volatile bool _disposeRequested;

    private void SetGpuContext(GRContext? context)
    {
        _renderThread = Thread.CurrentThread;
        if (_disposeRequested)
        {
            _disposeRequested = false;
            ReleaseAll();
        }
        var handle = context?.Handle ?? IntPtr.Zero;
        if (_contextHandle != handle)
        {
            ReleaseTextures(); // 貼圖與離屏都綁定建立它的 context，切換裝置不能拿舊的繼續畫
            _contextHandle = handle;
            // Skia 自己的上限比這裡留的還小的話，它每一幀都以為超支，會一直清掉馬上又要用的東西
            var needed = ImageCacheBudgetBytes + 256L * 1024 * 1024;
            if (context != null && context.GetResourceCacheLimit() < needed) context.SetResourceCacheLimit(needed);
        }
        _gpuContext = context;
    }

    /// <summary>內容畫完之後收拾沒在用的。沒畫到內容的幀不能呼叫：進行中的筆劃會被當成沒有人在用。</summary>
    private void SweepCaches()
    {
        SweepMaskTextures(); // 不只 PSD 路徑：切到一般文件後遮色片貼圖也要放掉（一張可到數十 MB）
        foreach (var (id, entry) in _adjustments)
        {
            if (entry.Used >= _frame - 120) continue; // 與遮色片貼圖一樣，120 幀沒用到就放掉
            entry.Filter.Dispose();
            _adjustments.Remove(id);
        }
        foreach (var (lut, entry) in _lutTextures)
        {
            if (entry.Used >= _frame - 120) continue;
            entry.Image.Dispose();
            _lutTextures.Remove(lut);
        }
        foreach (var (version, tile) in _strokeTiles)
        {
            if (tile.Used == _frame) continue; // 每一步都換版本，舊的留著也不會再用到
            tile.Image.Dispose();
            _strokeTiles.Remove(version);
        }
        SweepOverlays();
        while (CachedImageBytes > ImageCacheBudgetBytes && _recent.First is { } oldest) RemoveBlock(oldest);
    }

    private void ReleaseTextures()
    {
        foreach (var (_, image) in _recent) image.Dispose();
        _recent.Clear();
        _blocks.Clear();
        foreach (var (image, _) in _strokeTiles.Values) image.Dispose();
        _strokeTiles.Clear();
        ReleaseOverlays();
        _painted = null;
        _frameSurface?.Dispose();
        _frameSurface = null;
        foreach (var (image, _) in _lutTextures.Values) image.Dispose();
        _lutTextures.Clear();
        DisposePsdResources();
    }

    private void ReleaseAll()
    {
        ReleaseTextures();
        foreach (var entry in _adjustments.Values) entry.Filter.Dispose();
        _adjustments.Clear();
        _rotatedText.Dispose();
        // 設回 null：畫布重新掛上時用 ??= 重建，不然會拿到已釋放的 shader
        _psdCompositeEffect?.Dispose();
        _psdCompositeEffect = null;
        _psdBlendEffect?.Dispose();
        _psdBlendEffect = null;
        _lutEffect?.Dispose();
        _lutEffect = null;
    }

    /// <summary>
    /// GPU 物件只能在畫它的那條執行緒放（context 不是執行緒安全的），而畫布是在介面執行緒上拆下來的：
    /// 那時只留個話，下次再畫之前才放；之後再也不畫的話，它們跟著 context 一起走。
    /// </summary>
    public void Dispose()
    {
        if (_renderThread == null || _renderThread == Thread.CurrentThread) ReleaseAll();
        else _disposeRequested = true;
    }
}
