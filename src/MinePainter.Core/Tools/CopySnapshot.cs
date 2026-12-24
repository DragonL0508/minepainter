using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 按下複製那一刻的內容，還沒畫成影像。
///
/// 拍下來只抄引用（tile 寫時複製，選取、遮罩與效果都不可變），在介面執行緒上做，握鎖不到一毫秒；
/// <see cref="Render"/> 要幾十到幾百毫秒，在背景做。這段期間圖層被改掉、刪掉、分頁關掉都不影響：
/// 複製到的永遠是按下當時的樣子。
///
/// 取的是**算繪後的樣子**：效果堆疊（外框／陰影…）與文字物件都在裡面，群組則是整組合成後的樣子。
/// 貼到別的程式去要的就是眼睛看到的那張圖，不是圖層底下那份原始像素
/// （文字圖層根本沒有像素，只取基底的話會複製到一張空白）。
/// </summary>
public sealed class CopySnapshot : IDisposable
{
    private readonly IDisposable _hold = LayerPixelSource.HoldPixels(); // 要在進文件鎖之前拿
    private readonly Document _frozen;
    private readonly LayerNode? _node; // null＝整份文件合成起來
    private readonly MaskSurface? _mask;
    private readonly SKRectI _bounds;

    /// <summary>作用中圖層或群組在選取範圍內的樣子（無選取＝整個畫布範圍）；沒有內容可複製時回傳 null。</summary>
    public static CopySnapshot? OfActiveLayer(EditorSession session)
    {
        var doc = session.Document;
        if (doc.ActiveLayer is not { CanHaveEffects: true } node) return null;

        var selection = session.Selection is { IsEmpty: false } s ? s : null;
        var bounds = selection != null ? SKRectI.Intersect(selection.Bounds, doc.Bounds) : doc.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        return new CopySnapshot(doc, node, bounds, selection?.Mask);
    }

    /// <summary>整張圖輸出時的樣子（複製合併的影像）。</summary>
    public static CopySnapshot OfDocument(Document doc) =>
        new(doc, null, new SKRectI(0, 0, doc.OutputWidth, doc.OutputHeight), null);

    private CopySnapshot(Document doc, LayerNode? node, SKRectI bounds, MaskSurface? mask)
    {
        _bounds = bounds;
        _mask = mask;
        _frozen = OutputRender.Freeze(doc, node);
        _frozen.SetOutputSize(doc.OutputWidth, doc.OutputHeight);
        if (node != null) _node = _frozen.Root.Children[0];
    }

    /// <summary>影像左上角的文件座標，讓貼上能貼回原處。</summary>
    public SKPointI Origin => new(_bounds.Left, _bounds.Top);

    public SKSizeI Size => _bounds.Size;

    /// <summary>
    /// 畫成影像（不可變，可以直接 <see cref="SKImage.FromBitmap"/> 出好幾張共用）；記憶體不夠時回傳 null。
    /// 呼叫者接手。不可握著任何文件的鎖呼叫。
    /// </summary>
    public SKBitmap? Render()
    {
        if (_node == null) return SharedPixels.Take(OutputRender.Render(_frozen));

        LayerEffectRenderer.RenderAllNow(_frozen, Compositor.StaticGroupSourceLocked);
        if (_node.EffectsRendered) return MaskedCopy.Render(_node.FxCache.Surface, _node.EffectOffset, _bounds, _mask);
        if (_node is RasterLayer { HasElements: false } plain)
            return MaskedCopy.Render(plain.Surface, plain.Offset, _bounds, _mask);

        // 整組、或帶物件的圖層：照畫面那條路一格一格合成。凍結的複本只有這裡在用，不必取鎖
        if (_node is not GroupLayer group)
        {
            group = _frozen.Root; // 裡面只有這一層
            // 這些是它跟底下那些層的關係，不算它的內容
            (_node.IsVisible, _node.Opacity, _node.BlendMode) = (true, 1f, BlendMode.Normal);
            (_node.RestrictedChannels, _node.Mask) = (0, null);
        }
        var cells = TileIndex.CoveringRect(_bounds).ToArray();
        Parallel.For(0, cells.Length, TileStamp.BackgroundCores(),
            i => TileCompositing.RenderGroupTile(group, cells[i].ToPixelRect(), null, null, default));
        return MaskedCopy.Render(group.Cache.Surface, default, _bounds, _mask);
    }

    public void Dispose()
    {
        _frozen.Dispose();
        _hold.Dispose();
    }
}
