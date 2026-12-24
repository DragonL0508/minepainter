using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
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
    private abstract class SceneNode(LayerNode? node)
    {
        public readonly float Opacity = node?.Opacity ?? 1f;
        public readonly BlendMode BlendMode = node?.BlendMode ?? BlendMode.Normal;
        public readonly int RestrictedChannels = node?.RestrictedChannels ?? 0;
        public readonly LayerMask? Mask = node?.Mask;
    }

    private sealed class SceneGroup(GroupLayer group) : SceneNode(group)
    {
        public readonly bool IsPassThrough = group.IsPassThrough;
        public readonly bool HasActiveEffects = group.HasActiveEffects;

        /// <summary>整組套過效果的那一份；有它就不看子層，除了 <see cref="Strokes"/> 蓋到的地方。</summary>
        public BlockSet? Rendered;

        /// <summary>預覽（對話框正在試的參數、組裡有東西在搬）：<see cref="Window"/> 以內改看這一份。</summary>
        public BlockSet? Proxy;
        public SKRectI Window;

        /// <summary>整組一起變形的手勢中：套好效果的樣子跟著手勢走，別的都不必看。</summary>
        public SceneImage? Moving;

        /// <summary>還沒算進上面那兩份的筆跡。</summary>
        public readonly List<(SKImage Image, SKRectI At)> Strokes = new();

        /// <summary>看得見的子層，由下往上。</summary>
        public readonly List<SceneNode> Children = new();
    }

    /// <param name="layer">null＝群組自己的調色效果，暫時當成疊在它最上面的調整圖層（見 <see cref="ShootChildren"/>）。</param>
    private sealed class SceneAdjustment(AdjustmentLayer? layer, IAdjustment adjustment, SKColorFilter? filter) : SceneNode(layer)
    {
        public readonly IAdjustment Adjustment = adjustment; // 不可變，鎖外也讀得

        /// <summary>null＝濾鏡表達不了（3D LUT），畫的時候逐像素算。</summary>
        public readonly SKColorFilter? Filter = filter;
    }

    private sealed class SceneLayer(RasterLayer layer) : SceneNode(layer)
    {
        public BlockSet? Pixels;   // 圖層的樣子（效果也套好了）；變形手勢中沒有
        public bool FromCache;     // Pixels 是套過效果的那一份，不是圖層自己的像素
        public SceneImage? Moving; // 變形手勢中頂替 Pixels 的那張圖
        public SceneImage? Cover;  // 墊在上面的落地殘影
        public Missing CoverOn = Missing.Everywhere;
        public SKColorFilter? Filter; // 預覽：像素與物件還差這道色彩濾鏡
        public BlockSet? Proxy;   // 預覽：Window 以內改看這一份，物件也在裡面了
        public SKRectI Window;
        public SceneStroke? Stroke;
        public Missing StrokeOn = Missing.Everywhere;
        public readonly List<SceneImage> Images = new(); // 蓋在筆劃上面的：浮動內容、拖曳中的物件
        public readonly List<VectorElement> Elements = new();
        public bool IsTransforming;
    }

    private sealed record SceneStroke((SKColor Color, SKBlendMode Blend) Ink, List<(SKImage Image, SKRectI At)> Tiles, SKColorFilter? Colors)
    {
        public bool IsEraser => Ink.Blend == SKBlendMode.DstOut;
    }

    /// <summary>
    /// 剛放回圖層的內容（落地殘影、筆劃餘暉）哪一份裡還沒有，要疊上去。已經有的再疊一次，半透明的會深一倍。
    /// </summary>
    [Flags]
    private enum Missing { Nowhere, Pixels, Proxy, Everywhere }

    private sealed class Scene(SceneGroup root, bool needsPsdComposite)
    {
        public readonly SceneGroup Root = root;
        public readonly bool NeedsPsdComposite = needsPsdComposite;

        /// <summary>每一塊都會是該用的那一階；false＝有的先用別階頂著，要再排一幀補。</summary>
        public bool IsComplete = true;
    }

    // 筆劃遮罩的內容版本 → 影像與上次用到的幀：每一步只有筆尖那幾格換版本，其餘沿用（影像沒換，Skia 就不會重傳）
    private readonly Dictionary<long, (SKImage Image, long Used)> _strokeTiles = new();

    private readonly Dictionary<Guid, (IAdjustment Adjustment, SKColorFilter Filter, long Used)> _adjustments = new();
    private readonly List<SKColorFilter> _composed = new(); // 只活一幀

    private readonly HashSet<GroupLayer> _open = new(); // 見 OpenGroups
    private readonly HashSet<GroupLayer> _late = new(); // 其中追不上手的：這一趟放開之前都逐層畫
    private const int LateMs = 100;                     // 畫面落後手這麼久（毫秒）就算追不上

    private SKRectI _docBounds;
    private SKRectI _visible;    // 這一幀看得到的範圍（文件座標）
    private SKMatrix _toDevice;  // 文件座標→裝置像素；離屏都只差整數位移
    private SKRectI _deviceClip; // 裝置像素裡看得到的範圍

    /// <summary>
    /// 記下這一刻要畫的東西，並排定要補哪些貼圖。必須在 Document.SyncRoot 內呼叫；不縮小、不上傳、不畫。
    /// </summary>
    /// <param name="viewScale">文件像素→螢幕像素的實際比例，用來選 LOD 階。</param>
    /// <param name="budget">最多補幾塊貼圖。</param>
    private Scene Shoot(EditorSession session, SKRectI visible, double viewScale, SKMatrix toDevice, SKRectI deviceClip, long budget)
    {
        _docBounds = session.Document.Bounds;
        _visible = visible;
        _toDevice = toDevice;
        _deviceClip = deviceClip;
        var root = session.Document.Root;
        var scene = new Scene(new SceneGroup(root), NeedsPsdComposite(root));
        if (visible.IsEmpty) return scene; // 整份都在檢視區外

        // 只讀一次：介面執行緒隨時會換掉它。交接中的那種是給合成器的 tile 用的，這條路的像素已經換好了
        var gesture = session.Transform?.Overlay is { HandingOver: false } overlay ? overlay : null;
        OpenGroups(session, gesture);
        ShootChildren(scene.Root, root, session, gesture);

        ChooseLevels(LodLevelFor(viewScale));
        scene.IsComplete = Plan(budget);
        return scene;
    }

    /// <summary>
    /// 哪些群組要逐層畫、先不看整組的效果。組裡有圖層在搬，整組一起搬的平移著看、其他的看預覽（見 GroupMotion）；
    /// 預覽追不上手、或根本沒有的才逐層畫 —— 拿舊的那份來畫的話，正在搬的東西會停在原地、甚至整個不見。
    /// 放開之後也一直逐層畫到整組重算好，中間才不會閃回搬動前的樣子。
    /// </summary>
    private void OpenGroups(EditorSession session, TransformSession.GestureOverlay? gesture)
    {
        _open.RemoveWhere(group => group.FxCache.IsRight || group.FxCache.HasCurrentProxy || group.Document != session.Document);
        if (session.Floating is { } floating)
            Open(session.Document.FindLayer(floating.LayerId), floating.IsPasted || floating.TargetRect != (SKRect)floating.SourceBounds);
        if (session.ElementOverlay is { } drag) Open(drag.Layer, drag.CurrentRect != drag.InitialRect || drag.Rotation != 0);
        if (gesture != null)
            foreach (var item in gesture.Items) Open(item.Layer);

        foreach (var layer in session.DraggedLayers)
            for (var group = layer.Parent; group != null; group = group.Parent)
                if (!group.FxCache.IsFollowed && IsBehind(group)) _late.Add(group);
        // 不只正在搬的：一甩就放開的，放開之後才發現追不上
        foreach (var group in session.Document.Descendants().OfType<GroupLayer>())
            if (group.FxCache.IsFollowed && IsBehind(group) && group.FxCache.LagMs(Environment.TickCount64) > LateMs) _late.Add(group);
        _open.UnionWith(_late);
        if (session.DraggedLayers.Length == 0) _late.Clear(); // 途中不收：一下看預覽、一下逐層畫，外框會一直閃

        static bool IsBehind(GroupLayer group) => group is { HasActiveEffects: true, FxCache: { IsRight: false, HasCurrentProxy: false } };

        // 只是按住、還沒動：舊的那份剛好還是對的，等它重算好（少了被提起的那塊）才換，點一下就不會讓整組的效果閃一次。
        // 自己就有覆疊頂著的不拆：它先算好、別層還在算的時候，外框會不見一陣子又回來
        void Open(LayerNode? layer, bool moved = true)
        {
            for (var group = layer?.Parent; group != null; group = group.Parent)
                if (gesture?.ItemOf(group) == null && (moved || group.FxCache.UpToDate)) _open.Add(group);
        }
    }

    /// <param name="gesture">變形手勢正由覆疊頂替著的那些層。</param>
    private void ShootChildren(SceneGroup scene, GroupLayer group, EditorSession session, TransformSession.GestureOverlay? gesture)
    {
        foreach (var child in group.Children)
        {
            if (!child.IsVisible || child.Opacity <= 0 || IsMaskedOut(child.Mask)) continue;
            switch (child)
            {
                case AdjustmentLayer adjustment:
                    scene.Children.Add(new SceneAdjustment(adjustment, adjustment.Adjustment, AdjustmentFilter(adjustment.Id, adjustment.Adjustment)));
                    break;
                case RasterLayer raster:
                    scene.Children.Add(ShootLayer(raster, session, gesture));
                    break;
                case GroupLayer nested:
                    var inner = new SceneGroup(nested);
                    if (gesture?.ItemOf(nested) is { } whole && !HasLanded(session, nested.FxCache)) inner.Moving = Place(whole, gesture.Warp);
                    else if (!_open.Contains(nested) && ShootWhole(inner, nested)) ShootUnderStrokes(inner, nested, session, gesture);
                    else ShootChildren(inner, nested, session, gesture);
                    scene.Children.Add(inner);
                    break;
            }
        }
        // 看的是子層本身，整組的效果還沒套上去：調色先補上，理由同 ColorsOf
        foreach (var (id, adjustment) in LayerColors.Of(group.Effects))
            scene.Children.Add(new SceneAdjustment(null, adjustment, AdjustmentFilter(id, adjustment)));
    }

    /// <summary>
    /// 整組套過效果的樣子有得看就直接畫它（外框／陰影包住整組，而不是每個子層各一份）。
    /// 哪一塊看哪一份同 <see cref="ShootPixels"/>。false＝還有蓋不到的地方，子層也要畫。
    /// </summary>
    private bool ShootWhole(SceneGroup scene, GroupLayer group)
    {
        var cache = group.FxCache;
        if (cache.Proxy is { } proxy)
        {
            scene.Proxy = Want(proxy.Surface, SKPointI.Empty, proxy.Level);
            scene.Window = proxy.Window;
            if (scene.Window.Contains(_visible)) return true;
        }
        if (group.EffectsRendered) scene.Rendered = Want(cache.Surface, cache.Shift);
        return scene.Rendered != null;
    }

    /// <summary>
    /// 組裡有人在畫：整組的效果在背景重算，追不上手。筆跡蓋到的地方改看子層現在的樣子（那一筆照層序就在裡面），
    /// 別的地方照舊 —— 像搬動那樣整組都改看子層的話，每畫一筆外框、陰影就整個消失再出現。
    /// </summary>
    private void ShootUnderStrokes(SceneGroup scene, GroupLayer group, EditorSession session, TransformSession.GestureOverlay? gesture)
    {
        foreach (var mask in session.StrokeBuffer.MissingFrom(group)) scene.Strokes.AddRange(ShootMask(mask));
        if (scene.Strokes.Count == 0) return;
        var visible = _visible;
        var area = scene.Strokes[0].At;
        foreach (var (_, at) in scene.Strokes) area.Union(at);
        _visible = SKRectI.Intersect(visible, area); // 只準備筆跡底下那幾塊貼圖
        ShootChildren(scene, group, session, gesture);
        _visible = visible;
    }

    private SceneLayer ShootLayer(RasterLayer raster, EditorSession session, TransformSession.GestureOverlay? gesture)
    {
        var scene = new SceneLayer(raster);
        var cache = raster.FxCache;
        bool hasElements; // 物件已經在選好的那份裡面，再畫就是兩份
        if (gesture?.ItemOf(raster) is { } moving && !HasLanded(session, cache))
        {
            // 變形手勢中的這一層：圖層裡還是手勢開始前的樣子，改用手勢矩陣把那張圖畫在**這個層序位置**。
            // 放開之後也一直頂到新像素換進圖層、它的效果有預覽可看（或算好）為止，中間不會露出舊的樣子
            scene.Moving = Place(moving, gesture.Warp);
            hasElements = moving.IsElements;
            if (!hasElements) scene.Filter = ColorsOf(raster);
        }
        else
        {
            hasElements = ShootPixels(scene, raster);
            // 剛放回來的內容：效果重算好之前，那一份裡還沒有它，先墊上殘影
            if (session.Ghost is { } ghost && ReferenceEquals(ghost.Layer, raster) && raster.HasActiveEffects && !cache.UpToDate)
            {
                scene.Cover = Place(PlacedImage.Of(ghost), ghost.ElementId == null ? ColorsOf(raster) : null);
                scene.CoverOn = MissingFrom(scene, ghost.IsInProxy);
            }
        }

        // 含烙進去之後的餘暉（見 StrokeBuffer.IsLingering）
        if (session.StrokeBuffer.ShouldOverlay(raster))
        {
            scene.Stroke = new SceneStroke(session.StrokeBuffer.Ink, ShootMask(session.StrokeBuffer.Mask), ColorsOf(raster));
            if (session.StrokeBuffer.IsLingering) scene.StrokeOn = MissingFrom(scene, session.StrokeBuffer.IsInProxy(raster));
        }
        if (session.Floating is { } floating && floating.LayerId == raster.Id)
            scene.Images.Add(Place(PlacedImage.Of(floating), ColorsOf(raster)));
        // 手勢中的物件（「物件＋效果」的快照）照層序畫在它自己那一層的位置，上面有東西也不會被蓋錯
        if (session.ElementOverlay is { Image: not null } drag && ReferenceEquals(drag.Layer, raster))
            scene.Images.Add(Place(PlacedImage.Of(drag)));

        if (!hasElements)
        {
            foreach (var element in raster.Elements)
                if (!raster.IsElementHidden(element.Id)) scene.Elements.Add(element);
            scene.IsTransforming = session.Transform is { GestureActive: true };
        }
        return scene;
    }

    /// <summary>變形放開之後的樣子已經換進圖層，它的效果也有得看了：不必再由覆疊頂著。</summary>
    private static bool HasLanded(EditorSession session, LayerEffectCache cache) => session.Transform is { HasLanded: true } &&
        (cache.UpToDate || cache.Proxy != null || cache.PendingAdjustment != null);

    /// <summary>放回圖層的內容，圖層自己的像素裡一定有，套過效果的那一份還沒有；代理要看是放回去之前還是之後畫的。</summary>
    private static Missing MissingFrom(SceneLayer scene, bool inProxy) =>
        (scene.FromCache ? Missing.Pixels : Missing.Nowhere) | (inProxy ? Missing.Nowhere : Missing.Proxy);

    /// <summary>
    /// 選這一層的像素看哪一份，回傳那一份是不是已經含物件。
    ///
    /// 效果一律拿 CPU 算好的那份（快取）——「畫面看到的」與「匯出得到的」是同一份。
    /// 曾經試過把效果翻成 Skia 濾鏡交給 GPU 算，但 Skia 的 dilate 是方形核心，
    /// 而外框走的是精確歐氏距離場：15px 的外框會把中文筆畫糊成一塊塊方塊（使用者回報）。
    ///
    /// 例外只有剛改過、那份還沒跟上的時候：只差一道色彩調整就現在套（色彩濾鏡逐像素算，跟 CPU 是同一個），
    /// 其他的看代理（也是 CPU 算的，只是只算看得到又不對的那一塊、解析度夠看就好）。算好的那一刻兩者都會收掉。
    /// </summary>
    private bool ShootPixels(SceneLayer scene, RasterLayer raster)
    {
        var cache = raster.FxCache;
        scene.FromCache = raster.EffectsRendered;
        if (cache.PendingAdjustment is { } pending)
        {
            scene.Filter = AdjustmentFilter(pending.Entry.Id, ((AdjustmentEffect)pending.Entry.Effect).Adjustment);
            scene.FromCache &= !pending.OnBase;
        }
        else
        {
            if (!scene.FromCache) scene.Filter = ColorsOf(raster);
            if (cache.Proxy is { } proxy)
            {
                scene.Proxy = Want(proxy.Surface, raster.Offset, proxy.Level);
                scene.Window = proxy.Window;
                scene.Window.Offset(raster.Offset.X, raster.Offset.Y);
                if (scene.Window.Contains(_visible)) return true;
            }
        }
        scene.Pixels = Want(scene.FromCache ? cache.Surface : raster.Surface, raster.Offset);
        return scene.FromCache;
    }

    /// <summary>
    /// 筆劃的遮罩本身就是一張張 Alpha8 的圖，照 doc 座標貼上去即可。只走看得到的格。
    /// 遮罩會就地改寫，鎖外不能讀，所以換過版本的那幾格在這裡就複製一份。
    /// </summary>
    private List<(SKImage Image, SKRectI At)> ShootMask(MaskSurface mask)
    {
        var tiles = new List<(SKImage, SKRectI)>();
        var info = new SKImageInfo(MaskTile.Size, MaskTile.Size, SKColorType.Alpha8, SKAlphaType.Premul);
        foreach (var (idx, tile) in mask.TilesIn(_visible))
        {
            if (!_strokeTiles.TryGetValue(tile.Version, out var cached))
            {
                cached.Image = SKImage.FromPixelCopy(info, tile.Alpha, MaskTile.Size);
                LastUploads++;
            }
            _strokeTiles[tile.Version] = (cached.Image, _frame);
            tiles.Add((cached.Image, idx.ToPixelRect()));
        }
        return tiles;
    }

    /// <summary>
    /// 遮色片把看得到的範圍整片遮掉：這一層連貼圖都不必準備。只認不必算就知道的 —— 羽化、反轉過的
    /// 要整張算過一遍才知道，那不能在鎖裡做，先當作看得到（畫的時候會再問一次）。
    /// </summary>
    private bool IsMaskedOut(LayerMask? mask) =>
        mask is { Enabled: true, Inverted: false, Feather: <= 0, Density: >= 1, DefaultValue: 0 } &&
        !mask.Bounds.IntersectsWith(_visible);

    /// <summary>
    /// 這個調整圖層（或圖層效果）的色彩濾鏡。參數沒換就沿用 —— 曲線／色階每次都要建 256 格表。
    /// 比的是內容不是實例：復原之後同一條效果會有兩份一樣的參數，同一幀先後問到，前面那道不能被當成舊的收掉。
    /// </summary>
    private SKColorFilter? AdjustmentFilter(Guid id, IAdjustment adjustment)
    {
        if (adjustment.RequiresPixelPath) return null;
        if (_adjustments.TryGetValue(id, out var cached) && Equals(cached.Adjustment, adjustment))
        {
            _adjustments[id] = (cached.Adjustment, cached.Filter, _frame);
            return cached.Filter;
        }
        cached.Filter?.Dispose();
        var filter = adjustment.CreateColorFilter();
        _adjustments[id] = (adjustment, filter, _frame);
        return filter;
    }

    /// <summary>
    /// 這一層的調色效果合成一道濾鏡。畫的是還沒套過效果的原始像素時（變形中的整層、提起的選取、畫到一半的筆劃，
    /// 或效果一份都還沒算好）先補上：外框、模糊可以晚點來，顏色一拖就跳回原本的卻很醒目。
    /// 濾鏡表達不了的（3D LUT）不算。
    /// </summary>
    private SKColorFilter? ColorsOf(RasterLayer raster)
    {
        SKColorFilter? all = null;
        foreach (var (id, adjustment) in LayerColors.Of(raster.Effects))
        {
            if (AdjustmentFilter(id, adjustment) is not { } filter) continue;
            if (all == null) all = filter;
            else _composed.Add(all = SKColorFilter.CreateCompose(filter, all));
        }
        return all;
    }

    /// <summary>這一幀畫完了（或出錯了）：佔住的格與影像都要還，不管走到哪一步。</summary>
    private void EndScene()
    {
        ReleaseJobs();
        foreach (var image in _images) image.Dispose();
        _images.Clear();
        foreach (var filter in _composed) filter.Dispose();
        _composed.Clear();
        _sets.Clear();
    }
}
