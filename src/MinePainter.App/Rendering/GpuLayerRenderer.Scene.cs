using MinePainter.Core.Adjustments;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 一幀分成兩半：握著文件鎖時照圖層樹記下這一刻要畫什麼（<see cref="Shoot"/>），放掉鎖才縮小、上傳、畫。
/// 光是下繪圖指令，八層相片就要十幾毫秒、帶光暈的文字也是；握著鎖做的話，那段時間介面執行緒碰到文件就得等。
///
/// 記下來的只有不可變的值、自己的貼圖和佔住引用的影像，之後文件怎麼改都不影響手上這一幀。
/// 反過來說，**畫的那一半不准碰文件、圖層或工具的任何東西**：那時候沒有鎖。
/// </summary>
public sealed unsafe partial class GpuLayerRenderer
{
    private abstract class SceneNode(LayerNode node)
    {
        public readonly float Opacity = node.Opacity;
        public readonly BlendMode BlendMode = node.BlendMode;
        public readonly int RestrictedChannels = node.RestrictedChannels;
        public readonly LayerMask? Mask = node.Mask;
    }

    private sealed class SceneGroup(GroupLayer group) : SceneNode(group)
    {
        public readonly bool IsPassThrough = group.IsPassThrough;
        public readonly bool HasActiveEffects = group.HasActiveEffects;

        /// <summary>整組套過效果的那一份；有它就不看子層。</summary>
        public BlockSet? Rendered;

        /// <summary>看得見的子層，由下往上。</summary>
        public readonly List<SceneNode> Children = new();
    }

    private sealed class SceneAdjustment(AdjustmentLayer layer, SKColorFilter filter) : SceneNode(layer)
    {
        public readonly SKColorFilter Filter = filter;
    }

    private sealed class SceneLayer(RasterLayer layer) : SceneNode(layer)
    {
        public BlockSet? Pixels;    // 圖層的樣子（效果也套好了）
        public SceneImage? Gesture; // 變形手勢中頂替它的那張圖；兩個只會有一個
        public SceneStroke? Stroke;
        public readonly List<SceneImage> Images = new(); // 蓋在筆劃上面的：浮動內容、拖曳中的物件
        public readonly List<VectorElement> Elements = new();
        public bool IsTransforming;
    }

    private sealed record SceneStroke(SKColor Color, bool IsEraser, List<(SKImage Image, SKRectI At)> Tiles);

    private sealed class Scene(SceneGroup root, bool needsPsdComposite)
    {
        public readonly SceneGroup Root = root;
        public readonly bool NeedsPsdComposite = needsPsdComposite;

        /// <summary>蓋在所有圖層上面的殘影：像素已經落地，但效果與合成還沒追上，少了它們會閃一下。</summary>
        public readonly List<SceneImage> Ghosts = new();

        /// <summary>每一塊都會是該用的那一階；false＝有的先用別階頂著，要再排一幀補。</summary>
        public bool IsComplete = true;
    }

    // 進行中筆劃的遮罩：每一步只有筆尖那幾格換版本，其餘沿用（影像沒換，Skia 就不會重傳）
    private readonly Dictionary<TileIndex, (long Version, SKImage Image)> _strokeTiles = new();
    private bool _strokeDrawn;

    private readonly Dictionary<Guid, (IAdjustment Adjustment, SKColorFilter Filter, long Used)> _adjustments = new();

    private SKRectI _docBounds;
    private SKRectI _visible;    // 這一幀看得到的範圍（文件座標）
    private SKMatrix _toDevice;  // 文件座標→裝置像素；離屏都只差整數位移
    private SKRectI _deviceClip; // 裝置像素裡看得到的範圍

    /// <summary>
    /// 記下這一刻要畫的東西，並排定要補哪些貼圖。必須在 Document.SyncRoot 內呼叫；不縮小、不上傳、不畫。
    /// </summary>
    /// <param name="viewScale">文件像素→螢幕像素的實際比例，用來選 LOD 階。</param>
    /// <param name="ghostQuality">沒縮放過的殘影要用的取樣方式。</param>
    /// <param name="budget">最多補幾塊貼圖。</param>
    private Scene Shoot(EditorSession session, SKRectI visible, double viewScale, SKMatrix toDevice, SKRectI deviceClip,
        SKFilterQuality ghostQuality, long budget)
    {
        _docBounds = session.Document.Bounds;
        _visible = visible;
        _toDevice = toDevice;
        _deviceClip = deviceClip;
        var root = session.Document.Root;
        var scene = new Scene(new SceneGroup(root), NeedsPsdComposite(root));
        if (visible.IsEmpty) return scene; // 整份都在檢視區外

        var overlay = session.Transform?.Overlay; // 只讀一次：介面執行緒隨時會換掉它
        ShootChildren(scene.Root, root, session, overlay is { HandingOver: false } ? overlay : null);
        if (session.Ghost is { } ghost) scene.Ghosts.Add(Place(PlacedImage.Of(ghost, ghostQuality)));
        if (overlay is { HandingOver: true })
            foreach (var item in overlay.Items) scene.Ghosts.Add(Place(PlacedImage.Of(item, overlay.Warp)));

        ChooseLevels(LodLevelFor(viewScale));
        scene.IsComplete = Plan(budget);
        return scene;
    }

    /// <param name="gesture">變形手勢正由覆疊頂替著的那些層（交接中的不算 —— 那時像素已經蓋回層裡了）。</param>
    private void ShootChildren(SceneGroup scene, GroupLayer group, EditorSession session, TransformSession.GestureOverlay? gesture)
    {
        foreach (var child in group.Children)
        {
            if (!child.IsVisible || child.Opacity <= 0 || IsMaskedOut(child.Mask)) continue;
            switch (child)
            {
                case AdjustmentLayer adjustment:
                    scene.Children.Add(new SceneAdjustment(adjustment, AdjustmentFilter(adjustment)));
                    break;
                case RasterLayer raster:
                    scene.Children.Add(ShootLayer(raster, session, gesture));
                    break;
                case GroupLayer nested:
                    var inner = new SceneGroup(nested);
                    // 整組套過效果的那份已經算好了就直接畫它（外框／陰影包住整組，而不是每個子層各一份）。
                    // 組裡有手勢中的圖層就不行：它還是舊的樣子，拖了半天畫面動也不動；
                    // 改成逐層畫，手勢中先不看整組的效果（同單層的作法）。
                    if (nested.EffectsRendered && gesture?.IsInside(nested) != true)
                        inner.Rendered = Want(nested.FxCache.Surface, SKPointI.Empty);
                    else ShootChildren(inner, nested, session, gesture);
                    scene.Children.Add(inner);
                    break;
            }
        }
    }

    private SceneLayer ShootLayer(RasterLayer raster, EditorSession session, TransformSession.GestureOverlay? gesture)
    {
        var scene = new SceneLayer(raster);
        var item = gesture?.ItemOf(raster);
        if (item is { } moving)
        {
            // 變形手勢中的這一層：圖層裡還是手勢開始前的樣子，改用手勢矩陣把那張圖畫在**這個層序位置**。
            // 放開之後也一直頂到新像素換進圖層、效果算好為止，中間不會露出舊的樣子
            scene.Gesture = Place(PlacedImage.Of(moving, gesture!.Warp));
        }
        else
        {
            // 效果一律拿 CPU 算好的那份（DisplaySurface）——「畫面看到的」與「匯出得到的」是同一份。
            // 曾經試過把效果翻成 Skia 濾鏡交給 GPU 算，但 Skia 的 dilate 是方形核心，
            // 而外框走的是精確歐氏距離場：15px 的外框會把中文筆畫糊成一塊塊方塊（使用者回報）。
            scene.Pixels = Want(raster.DisplaySurface, raster.Offset);
        }

        // 含烙進去之後的餘暉（見 StrokeBuffer.IsLingering）
        if (session.StrokeBuffer.ShouldOverlay(raster)) scene.Stroke = ShootStroke(session.StrokeBuffer);
        if (session.Floating is { } floating && floating.LayerId == raster.Id)
            scene.Images.Add(Place(PlacedImage.Of(floating)));
        // 手勢中的物件（「物件＋效果」的快照）照層序畫在它自己那一層的位置，上面有東西也不會被蓋錯
        if (session.ElementOverlay is { Image: not null } drag && ReferenceEquals(drag.Layer, raster))
            scene.Images.Add(Place(PlacedImage.Of(drag)));

        // 套過效果的那份已經含物件；手勢的那張圖就是物件本身的話也是，再畫就是兩份
        if (!raster.EffectsRendered && item is not { IsElements: true })
        {
            foreach (var element in raster.Elements)
                if (!raster.IsElementHidden(element.Id)) scene.Elements.Add(element);
            scene.IsTransforming = session.Transform is { GestureActive: true };
        }
        return scene;
    }

    /// <summary>
    /// 進行中的筆劃：遮罩本身就是一張張 Alpha8 的圖，照 doc 座標貼上去即可。只走看得到的格。
    /// 遮罩會就地改寫，鎖外不能讀，所以換過版本的那幾格在這裡就複製一份。
    /// </summary>
    private SceneStroke ShootStroke(StrokeBuffer stroke)
    {
        _strokeDrawn = true;
        var scene = new SceneStroke(
            stroke.IsEraser
                ? SKColors.White.WithAlpha((byte)(stroke.Opacity * 255))
                : stroke.Color.WithAlpha((byte)(stroke.Color.Alpha * stroke.Opacity)),
            stroke.IsEraser, new());
        var info = new SKImageInfo(MaskTile.Size, MaskTile.Size, SKColorType.Alpha8, SKAlphaType.Premul);
        foreach (var (idx, tile) in stroke.Mask.TilesIn(_visible))
        {
            if (!_strokeTiles.TryGetValue(idx, out var cached) || cached.Version != tile.Version)
            {
                cached.Image?.Dispose();
                _strokeTiles[idx] = cached = (tile.Version, SKImage.FromPixelCopy(info, tile.Alpha, MaskTile.Size));
                LastUploads++;
            }
            scene.Tiles.Add((cached.Image, idx.ToPixelRect()));
        }
        return scene;
    }

    /// <summary>
    /// 遮色片把看得到的範圍整片遮掉：這一層連貼圖都不必準備。只認不必算就知道的 —— 羽化、反轉過的
    /// 要整張算過一遍才知道，那不能在鎖裡做，先當作看得到（畫的時候會再問一次）。
    /// </summary>
    private bool IsMaskedOut(LayerMask? mask) =>
        mask is { Enabled: true, Inverted: false, Feather: <= 0, Density: >= 1, DefaultValue: 0 } &&
        !mask.Bounds.IntersectsWith(_visible);

    /// <summary>這個調整圖層的色彩濾鏡（參數沒換就沿用 —— 曲線／色階每次都要建 256 格表）。</summary>
    private SKColorFilter AdjustmentFilter(AdjustmentLayer layer)
    {
        if (_adjustments.TryGetValue(layer.Id, out var cached) &&
            ReferenceEquals(cached.Adjustment, layer.Adjustment))
        {
            _adjustments[layer.Id] = (cached.Adjustment, cached.Filter, _frame);
            return cached.Filter;
        }
        cached.Filter?.Dispose();
        var filter = layer.Adjustment.CreateColorFilter();
        _adjustments[layer.Id] = (layer.Adjustment, filter, _frame);
        return filter;
    }

    /// <summary>這一幀畫完了（或出錯了）：佔住的格與影像都要還，不管走到哪一步。</summary>
    private void EndScene()
    {
        ReleaseJobs();
        foreach (var image in _images) image.Dispose();
        _images.Clear();
        _sets.Clear();
    }
}
