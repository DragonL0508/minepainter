using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 變形框 session（移動工具）：把作用中圖層或整個群組的像素與文字物件框起來
/// 移動／縮放／旋轉。與浮動選取同級的「進行中編輯」（IPendingEdit）。
///
/// 核心不變量：**整段 session 期間永遠以「開始時提起的原始像素 × 單一累積矩陣」重取樣** ——
/// 縮小再拉大不會糊；回到恰好原狀（identity）時直接還原快照，一個位元都不差。
/// 只有落地（<see cref="EditorSession.CommitTransform"/>）那一次才真正烙進圖層。
///
/// 效能分兩條路：
/// - 縮放/旋轉改變 → 全量重蓋章（拖曳中 Low、手勢結束補 High）。
/// - **純平移（尺寸與角度沒變）→ 不重蓋章**，位移放進各層的 Offset（蓋章的像素不動）——
///   大圖放大後拖著走的成本從「整片重取樣」變成「改一個位移值」；單一圖層時
///   呼叫端還能再接上拖曳覆疊快路徑（BeginLayerDrag，render thread 直接畫，零重合成）。
///
/// 開始時不動任何像素（零成本）；第一次偏離 identity 才清掉原像素改為蓋章。
/// 只在 UI thread 操作；像素/元素的讀寫都在 Document.SyncRoot 內。
/// </summary>
public sealed partial class TransformSession : IDisposable
{
    /// <summary>
    /// 文字物件在目前狀態下該長什麼樣：矩形模式走參數式 TransformedBy；
    /// 四角／彎曲模式把單應／網格疊在進入時的物件輸出端（排版參數不動 → 文字永遠可編輯）。
    /// </summary>
    private VectorElement TransformedElement(TransformItem item, VectorElement start, SKMatrix m, float sx, float sy)
    {
        if (IsMeshMode && item.MeshStartElements != null &&
            item.MeshStartElements.TryGetValue(start.Id, out var meshStart) && meshStart is TextElement text)
        {
            if (_warp != null) return IsWarpChanged ? text.Warped(_warp) : text;
            if (_quad != null && _quadStart != null)
                return IsQuadChanged ? text.Deformed(QuadGeometry.QuadToQuad(_quadStart, _quad)) : text;
            return text;
        }
        // 輪廓物件沒有「輸出端變形」這回事：透視／彎曲直接烙進點座標
        if (IsMeshMode && item.MeshStartElements != null &&
            item.MeshStartElements.TryGetValue(start.Id, out var pathStart) && pathStart is PathElement path)
        {
            if (_warp is { } warp) return IsWarpChanged ? path.Mapped(warp.MapPoint) : path;
            if (_quad != null && _quadStart != null)
                return IsQuadChanged ? path.Mapped(QuadGeometry.QuadToQuad(_quadStart, _quad).MapPoint) : path;
            return path;
        }
        if (_stripDeform && start is TextElement t) start = t.WithoutDeform();
        return start.TransformedBy(m, sx, sy, DeltaRotation);
    }

    /// <summary>進入網格模式：把此刻的文字物件記下來當網格變形的輸入端。</summary>
    private void CaptureMeshStartElements()
    {
        lock (_doc.SyncRoot)
        {
            foreach (var item in _items)
            {
                if (item.StartElements.Length == 0) continue;
                var dict = new Dictionary<Guid, VectorElement>();
                foreach (var start in item.StartElements)
                {
                    if (item.Layer.FindElement(start.Id) is { } current) dict[start.Id] = current;
                }
                item.MeshStartElements = dict;
            }
        }
    }

    /// <summary>有沒有帶著透視／彎曲的文字（重設鈕要亮：拿掉才是最原始）。</summary>
    public bool HasDeformedElements =>
        _items.Any(i => i.StartElements.Any(e => e is TextElement { Deform: not null }));

    /// <summary>單層內容的尺寸上限（單邊），與整層提起相同的保險。</summary>

    private readonly Document _doc;
    private readonly List<TransformItem> _items;
    private readonly IReadOnlyList<(LayerNode Layer, LayerMask Mask)> _startMasks;
    private bool _disposed;

    // 續接（見 TransformResume）：各層有自己的「原始像素 → 上一輪落地結果」映射（TransformItem.PreMatrix）。
    // 像素一律以「原始像素 × Pre × 本輪矩陣」重取樣；文字物件與框只吃本輪矩陣（它們本來就在落地結果上）。
    // _resumed＝各層的 Pre 是同一個，「重設」可以把它整段丟掉（見 TransformResume.SamePre）。
    private bool _resumed;
    private float _baseRotation;     // 續接時開始的角度（IsIdentity / 相對旋轉的基準）

    // ---- 四角模式（透視／扭曲，Photoshop「編輯 → 變形 → 透視／扭曲」）----
    // 進入四角模式時把矩形模式的狀態凍結：之後的映射 = 單應(起始四角 → 目前四角) × 凍結時的矩陣。
    // 像素照常以「原始像素 × 單一累積矩陣」重取樣（矩陣含透視項，Skia 直接吃），不變量不變。
    private SKPoint[]? _quad;         // 目前四角（doc 座標；0 左上 1 右上 2 右下 3 左下）
    private SKPoint[]? _quadStart;    // 進入時的框四角（＝四角模式的 identity）
    private SKMatrix _quadBase = SKMatrix.Identity; // 進入時的矩形模式矩陣
    private SKPoint[]? _stampedQuad;  // 蓋章時的四角（Offset=Base 基準；純平移判斷用）

    /// <summary>四角模式中的四角（null＝矩形模式）。陣列視為 immutable，每次改動換新實例（render thread 直接讀）。</summary>
    public SKPoint[]? Quad => _quad;

    /// <summary>TargetRect 往外加效果外擴（外框／陰影／光暈畫在像素之外，框要包住它們）。</summary>
    private SKRect PaddedTargetRect
    {
        get
        {
            var pad = HandleDragController.EffectPad(Target);
            var r = TargetRect;
            if (pad > 0) r.Inflate(pad, pad);
            return r;
        }
    }

    /// <summary>目前框在畫面上的外接矩形：四角模式取四角外框，矩形模式就是 TargetRect。</summary>
    public SKRect FrameRect => _warp != null ? _warp.Bounds : _quad != null ? QuadGeometry.Bounds(_quad) : TargetRect;

    /// <summary>把手框該畫的旋轉角：四角／彎曲模式的框本身就是網格，不再另外轉。</summary>
    public float DisplayRotation => IsMeshMode ? 0f : RotationDeg;

    /// <summary>文字物件也能透視／彎曲（變形疊在輸出端，文字仍可編輯），任何目標都能進網格模式。</summary>
    public bool CanUseQuad => true;

    /// <summary>
    /// 進入四角模式：以目前框（含旋轉）的四角為起點。已在四角模式回 true；有文字物件回 false。
    /// 矩形模式的 TargetRect／RotationDeg 之後凍結不再變（呼叫端一律改四角）。
    /// </summary>
    public bool EnterQuadMode()
    {
        if (_disposed) return false;
        if (_quad != null) return true;
        if (!CanUseQuad) return false;
        FinishStamp();

        _quadBase = Matrix; // 矩形模式的累積矩陣（此時 _quad 仍為 null）
        // 起始四角用「含效果外擴」的框：把手才會框在外框／陰影之外。單應映射定義在整個平面上，
        // 參考矩形取哪個都一樣，像素照樣對得上。
        var padded = PaddedTargetRect;
        var center = new SKPoint(padded.MidX, padded.MidY);
        _quadStart = QuadGeometry.Rotated(QuadGeometry.Corners(padded), center, RotationDeg);
        _quad = (SKPoint[])_quadStart.Clone();
        // 目前蓋章的像素位置 = 現在的框 − 純平移位移（蓋章一律在 Offset=Base 基準）
        _stampedQuad = QuadGeometry.Translated(_quadStart, -OffsetDelta.X, -OffsetDelta.Y);
        CaptureMeshStartElements();
        return true;
    }

    /// <summary>設定四角（拒絕凹／翻面／退化的四邊形，回 false 表示沒改）。之後要呼叫 Apply。</summary>
    public bool SetQuad(SKPoint[] quad)
    {
        if (_disposed || _quad == null || quad.Length != 4) return false;
        if (!QuadGeometry.IsConvex(quad)) return false;
        if (QuadGeometry.NearlyEqual(quad, _quad, 0.001f)) return false;
        _quad = (SKPoint[])quad.Clone();
        return true;
    }

    /// <summary>四角模式且四角已偏離起點。</summary>
    public bool IsQuadChanged => _quad != null && _quadStart != null && !QuadGeometry.NearlyEqual(_quad, _quadStart);

    // ---- 彎曲模式（Photoshop「彎曲」；使用者稱「扭曲」）----
    // 疊在目前狀態之上：像素先走 PixelMatrix（含矩形／四角模式的累積映射）落在平的框裡，
    // 再由 4×4 貝茲曲面把框映射到曲面（WarpMesh.Draw 以三角網格貼圖）。彎曲不是矩陣，落地後不留續接點。
    private WarpMesh? _warp;
    private WarpMesh? _warpStart;
    private SKMatrix _warpBase = SKMatrix.Identity;
    private WarpMesh? _stampedWarp;

    /// <summary>彎曲模式中的網格（null＝不在彎曲模式）。</summary>
    public WarpMesh? Warp => _warp;

    public bool IsWarpChanged => _warp != null && _warpStart != null &&
                                 !QuadGeometry.NearlyEqual(_warp.Points, _warpStart.Points, 0.01f);

    /// <summary>進入彎曲模式：以目前框的外接矩形鋪平網格。有文字物件回 false（呼叫端先平面化）。</summary>
    public bool EnterWarpMode()
    {
        if (_disposed) return false;
        if (_warp != null) return true;
        if (!CanUseQuad) return false;
        FinishStamp();

        _warpBase = Matrix; // 目前（矩形或四角模式）的累積矩陣
        // 網格框同樣含效果外擴（貝茲映射的參考框取哪個都一樣）
        var paddedRect = PaddedTargetRect;
        var frame = _quad != null
            ? QuadGeometry.Bounds(_quad)
            : QuadGeometry.Bounds(QuadGeometry.Rotated(QuadGeometry.Corners(paddedRect),
                new SKPoint(paddedRect.MidX, paddedRect.MidY), RotationDeg));
        _warpStart = WarpMesh.Flat(frame);
        _warp = _warpStart;
        _stampedWarp = _warpStart.Translated(-OffsetDelta.X, -OffsetDelta.Y);
        CaptureMeshStartElements();
        return true;
    }

    public bool SetWarp(WarpMesh mesh)
    {
        if (_disposed || _warp == null) return false;
        if (QuadGeometry.NearlyEqual(mesh.Points, _warp.Points, 0.001f)) return false;
        _warp = mesh;
        return true;
    }

    /// <summary>四角或彎曲模式（把手框不是矩形）。</summary>
    public bool IsMeshMode => _quad != null || _warp != null;

    // 蓋章狀態：目前圖層裡的像素是用哪組參數蓋出來的
    private (float Sx, float Sy, float Rot, float W, float H) _stampedParams;
    private SKPoint _stampedOrigin;  // 蓋章時 TargetRect 的左上（呈現位置 = 這裡 + OffsetDelta）
    private bool _stampedHigh;       // 蓋章已是最終品質（純平移的 None 視為無損）
    private bool _pixelsStamped;     // 已經動過像素（false = 圖層裡還是原始像素）
    private bool _elementsReshaped;  // 手勢中直接改過物件的樣子（快照拍不出來時才會）

    public bool IsGroup { get; }

    /// <summary>開始時的內容外框（像素 ∪ 文字物件；doc 座標，可超出畫布）。</summary>
    public SKRect SourceRect { get; private set; }

    /// <summary>「重設」把續接的前段也丟掉（回到最初的原始像素）後，identity 不再等於開始時的快照。</summary>
    private bool _resetFromResume;

    /// <summary>
    /// 有沒有東西可以重設：任何角度／尺寸／四角／網格偏離原始，或這是續接的 session
    /// （上一輪的變形也算，重設要回到「最原始」的狀態）。
    /// </summary>
    /// <summary>重設後文字物件拿掉透視／彎曲（回到排版本身）。</summary>
    private bool _stripDeform;

    public bool CanReset =>
        IsResumed && !_resetFromResume ||
        HasDeformedElements && !_stripDeform ||
        IsQuadChanged || IsWarpChanged ||
        Math.Abs(RotationDeg) > 0.01f ||
        Math.Abs(TargetRect.Width - ResetSize.Width) > 0.5f ||
        Math.Abs(TargetRect.Height - ResetSize.Height) > 0.5f;

    /// <summary>
    /// 重設回最原始的狀態與比例：退出四角／彎曲模式、角度 0、尺寸回 ResetSize（維持目前中心）；
    /// 續接的 session 連上一輪落地的縮放／旋轉／透視一起丟掉 —— 像素本來就是最初提起的那份，
    /// 改成只做平移重蓋一次即可（無損）。使用者只要求「回到最原始」，位置留在原地。
    /// </summary>
    public void ResetAll()
    {
        if (_disposed) return;
        FinishStamp();
        var frame = FrameRect;
        var center = new SKPoint(frame.MidX, frame.MidY);
        var pixelMatrixBefore = PixelMatrixOf(_items[0]); // 下面會丟掉前段，先記住原始像素目前落在哪

        _quad = null; _quadStart = null; _stampedQuad = null;
        _warp = null; _warpStart = null; _stampedWarp = null;
        RotationDeg = 0f;
        // 還頂在畫面上的覆疊是重設前的樣子：拿掉透視的文字、換回原圖的像素都對不上了
        if (HasDeformedElements || IsResumed) (_overlay, _handoverReady) = (null, false);
        if (HasDeformedElements) _stripDeform = true; // 文字的透視／彎曲一併拿掉
        // 蓋章狀態標成未知：強制下一次 Apply 走全量路徑（純平移的捷徑在位移為 0 時會直接略過，
        // 文字物件就不會被重新算一次、透視／彎曲拿不掉）
        _stampedParams = (float.NaN, float.NaN, float.NaN, float.NaN, float.NaN);

        if (IsResumed)
        {
            // 丟掉前段：原始像素 × 純平移 就是「最原始」。SourceRect 改成原始像素的外框，
            // 蓋章狀態標成未知（強制重蓋），identity 也不再成立（開始時的快照是上一輪的結果）。
            SKRect? src = null;
            foreach (var item in _items)
            {
                if (item.Pixels == null) continue;
                var r = new SKRect(item.SrcBounds.Left, item.SrcBounds.Top, item.SrcBounds.Right, item.SrcBounds.Bottom);
                src = src is { } a
                    ? new SKRect(Math.Min(a.Left, r.Left), Math.Min(a.Top, r.Top), Math.Max(a.Right, r.Right), Math.Max(a.Bottom, r.Bottom))
                    : r;
            }
            if (src is { } original)
            {
                // 續接的框貼著實際內容（SessionTransforms.BuildResumeFromLayers），不一定是整張原圖的框；
                // 重設後的框是整張原圖，中心要用「原圖中心目前落在哪」，不然內容會偏一段
                center = pixelMatrixBefore.MapPoint(original.MidX, original.MidY);
                foreach (var item in _items) item.PreMatrix = SKMatrix.Identity;
                _resumed = false;
                _baseRotation = 0f;
                SourceRect = original;
                ResetSize = original.Size;
                _resetFromResume = true;
                _stampedParams = (float.NaN, float.NaN, float.NaN, float.NaN, float.NaN); // 強制重蓋章
            }
        }

        // 位移取整：純平移的蓋章才是無損（None 取樣）
        var left = MathF.Round(center.X - ResetSize.Width / 2f);
        var top = MathF.Round(center.Y - ResetSize.Height / 2f);
        TargetRect = SKRect.Create(left, top, ResetSize.Width, ResetSize.Height);
    }

    /// <summary>目前的目標矩形（軸對齊；移動/縮放都改這個）。</summary>
    public SKRect TargetRect { get; set; }

    /// <summary>順時針旋轉角度（度），以 TargetRect 中心為軸。</summary>
    public float RotationDeg { get; set; }

    /// <summary>純平移累積的位移（各層 Offset = BaseOffset + 這個值）。</summary>
    public SKPointI OffsetDelta { get; private set; }

    /// <summary>變形中的每一層。</summary>
    public RasterLayer[] Layers => [.. _items.Select(i => i.Layer)];

    /// <summary>本輪相對於開始時的旋轉（續接時以上一輪落地的角度為 0）。</summary>
    private float DeltaRotation
    {
        get
        {
            var d = RotationDeg - _baseRotation;
            return Math.Abs(d) < 0.01f ? 0f : d;
        }
    }

    private bool RectIsIdentity => TargetRect == SourceRect && DeltaRotation == 0f;

    public bool IsIdentity => !_resetFromResume && !_stripDeform && RectIsIdentity && !IsQuadChanged && !IsWarpChanged;

    /// <summary>
    /// 「重設角度與比例」該回到的尺寸：第一輪＝SourceRect；續接時＝最初提起時的原始尺寸
    /// （不是上一輪落地的尺寸，重設才真的是重設）。
    /// </summary>
    public SKSize ResetSize { get; private set; }

    /// <summary>本 session 是從上一輪落地結果續接的（像素仍以最初的原始像素重取樣）。</summary>
    public bool IsResumed => _resumed;

    /// <summary>變形的目標（作用中圖層或群組；續接點要對得上同一個）。</summary>
    public LayerNode Target { get; }

    private TransformSession(Document doc, LayerNode target, List<TransformItem> items, SKRect sourceRect)
    {
        _doc = doc;
        Target = target;
        _items = items;
        _startMasks = MoveTool.SnapshotMasks(target);
        _elementPreviews = new TransformElementPreviews(doc, items);
        SourceRect = sourceRect;
        TargetRect = sourceRect;
        ResetSize = sourceRect.Size;
        IsGroup = target is GroupLayer;
        ResetStampStateToOriginal();
    }

    /// <summary>「原始像素」本身就是 identity 參數的無損蓋章 —— 純移動的 session 從頭到尾不必重蓋。</summary>
    private void ResetStampStateToOriginal()
    {
        _stampedParams = (1f, 1f, 0f, SourceRect.Width, SourceRect.Height);
        _stampedOrigin = new SKPoint(SourceRect.Left, SourceRect.Top);
        _stampedHigh = true;
        _pixelsStamped = false;
        _elementsReshaped = false;
        OffsetDelta = SKPointI.Empty;
        // 四角模式：原始像素 = 起始四角（identity 時 _quadBase 也是 identity）
        _stampedQuad = _quadStart == null ? null : (SKPoint[])_quadStart.Clone();
        _stampedWarp = _warpStart;
    }

    /// <summary>SourceRect → 目前狀態 的完整映射（縮放平移在前、旋轉在後）。</summary>
    public SKMatrix Matrix
    {
        get
        {
            // 彎曲模式：矩陣部分凍結（彎曲本身在 Stamp／覆疊時以網格套在矩陣之後）
            if (_warp != null) return _warpBase;

            // 四角模式：單應(起始四角 → 目前四角) 疊在凍結的矩形模式矩陣上
            if (_quad != null && _quadStart != null)
            {
                if (!IsQuadChanged) return _quadBase;
                return SKMatrix.Concat(QuadGeometry.QuadToQuad(_quadStart, _quad), _quadBase);
            }

            var (sx, sy) = Scales;
            var m = SKMatrix.CreateScaleTranslation(sx, sy,
                TargetRect.Left - SourceRect.Left * sx,
                TargetRect.Top - SourceRect.Top * sy);
            var rot = DeltaRotation;
            if (rot != 0f)
            {
                m = SKMatrix.Concat(
                    SKMatrix.CreateRotationDegrees(rot, TargetRect.MidX, TargetRect.MidY), m);
            }
            return m;
        }
    }

    /// <summary>這一層的原始像素（TransformItem.SrcBounds）→ 目前狀態 的映射：續接時多乘一段它自己上一輪的結果。</summary>
    private SKMatrix PixelMatrixOf(TransformItem item) =>
        item.PreMatrix.IsIdentity ? Matrix : SKMatrix.Concat(Matrix, item.PreMatrix);

    /// <summary>像素矩陣是不是整數平移（蓋章可用 None 取樣，逐位元無損）。</summary>
    private static bool IsIntegerTranslation(SKMatrix m) =>
        Math.Abs(m.ScaleX - 1f) < 0.0001f && Math.Abs(m.ScaleY - 1f) < 0.0001f &&
        Math.Abs(m.SkewX) < 0.0001f && Math.Abs(m.SkewY) < 0.0001f &&
        Math.Abs(m.Persp0) < 1e-7f && Math.Abs(m.Persp1) < 1e-7f && Math.Abs(m.Persp2 - 1f) < 0.0001f &&
        Math.Abs(m.TransX - MathF.Round(m.TransX)) < 0.001f &&
        Math.Abs(m.TransY - MathF.Round(m.TransY)) < 0.001f;

    private (float Sx, float Sy) Scales => (
        SourceRect.Width > 0.5f ? TargetRect.Width / SourceRect.Width : 1f,
        SourceRect.Height > 0.5f ? TargetRect.Height / SourceRect.Height : 1f);

    /// <summary>
    /// 對作用中圖層（或群組 = 所有子孫點陣圖層）開始變形。
    /// 不動像素，只做快照；無內容或內容過大時回傳 null（reason 帶原因）。
    /// </summary>
    public static TransformSession? Begin(Document doc, LayerNode target, out string? reason)
    {
        var capture = TransformSourceCapture.Begin(doc, target, out reason);
        return capture is { } c ? new TransformSession(doc, target, c.Items, c.Bounds) : null;
    }

    /// <summary>
    /// 從上一輪落地結果續接（使用者縮小、落地、之後又把它拉大 —— 不能糊）：
    /// 像素改以 <paramref name="resume"/> 保留的最初原始像素重取樣，框與文字物件則從目前狀態出發，
    /// 所以 identity（沒動）＝上一輪結果、undo 也只退回上一輪結果。
    /// 目標圖層集合對不上（結構變了）時回傳 null，呼叫端退回 <see cref="Begin"/>。
    /// 成功時接手 resume 內像素的擁有權。
    /// </summary>
    public static TransformSession? Resume(Document doc, LayerNode target, TransformResume resume)
    {
        var items = TransformSourceCapture.Resume(doc, target, resume);
        if (items == null) return null;
        var session = new TransformSession(doc, target, items, resume.TargetRect)
        {
            _resumed = resume.SamePre,
            _baseRotation = resume.RotationDeg,
            RotationDeg = resume.RotationDeg,
            ResetSize = resume.OriginalSize,
        };
        return session;
    }

    public void Apply(bool preview) => Apply(preview, null);

    /// <summary>
    /// 把目前的 TargetRect/RotationDeg 套到畫面上。
    /// <paramref name="pixelsHandledExternally"/>：回傳 true 的圖層像素改由外部呈現
    /// （拖曳覆疊快路徑），純平移時就不失效它的像素區域。
    /// </summary>
    public void Apply(bool preview, Func<RasterLayer, bool>? pixelsHandledExternally)
    {
        if (_disposed) return;
        FinishStamp();

        // 手勢覆疊中：像素由 render thread 以目前矩陣直接畫，這裡只發布新矩陣、更新文字物件
        if (_gestureOverlay)
        {
            if (_liveOverlay) _elementPreviews.CatchUp();
            PublishOverlay(handingOver: false);
            UpdateElements();
            return;
        }
        // 放開了但效果還在算、覆疊還頂著：接著搬動的話它要跟著走，不然內容看起來釘在原地
        if (_handoverReady) PublishOverlay(handingOver: false);

        if (IsIdentity)
        {
            if (_pixelsStamped || OffsetDelta != SKPointI.Empty) RestoreOriginal();
            return;
        }

        var (sx, sy) = Scales;
        var rot = Math.Abs(RotationDeg) < 0.01f ? 0f : RotationDeg;

        // 彎曲模式：網格只是整體平移了整數向量 → 純平移；否則全量重蓋章
        if (_warp != null)
        {
            if (_stampedWarp != null && (preview || _stampedHigh) &&
                QuadGeometry.IsIntegerTranslationOf(_warp.Points, _stampedWarp.Points, out var warpDelta))
            {
                TranslateTo(warpDelta, pixelsHandledExternally);
                return;
            }
            StampAll(preview);
            return;
        }

        // 四角模式：四角只是整體平移了整數向量 → 純平移；否則全量重蓋章
        if (_quad != null)
        {
            if (_stampedQuad != null && (preview || _stampedHigh) &&
                QuadGeometry.IsIntegerTranslationOf(_quad, _stampedQuad, out var quadDelta))
            {
                TranslateTo(quadDelta, pixelsHandledExternally);
                return;
            }
            StampAll(preview);
            return;
        }

        // 尺寸與角度沒變 → 純平移：不重蓋章（不重取樣），位移放進各層 Offset
        var s = _stampedParams;
        if (Math.Abs(s.Sx - sx) < 0.0001f && Math.Abs(s.Sy - sy) < 0.0001f &&
            Math.Abs(s.Rot - rot) < 0.01f &&
            Math.Abs(s.W - TargetRect.Width) < 0.5f && Math.Abs(s.H - TargetRect.Height) < 0.5f &&
            (preview || _stampedHigh))
        {
            var delta = new SKPointI(
                (int)MathF.Round(TargetRect.Left - _stampedOrigin.X),
                (int)MathF.Round(TargetRect.Top - _stampedOrigin.Y));
            TranslateTo(delta, pixelsHandledExternally);
            return;
        }

        StampAll(preview);
    }

    /// <summary>純平移：只改各層 Offset 與文字物件位置，像素蓋章原地不動。</summary>
    private void TranslateTo(SKPointI delta, Func<RasterLayer, bool>? pixelsHandledExternally)
    {
        var old = OffsetDelta;
        if (old == delta) return;
        OffsetDelta = delta;

        // 物件也走同一個整數位移（而不是從起始快照以矩陣重算）：整數相加不累積誤差，效果也不必重算（見 RasterLayer.MoveTo）。
        // 網格模式例外：那裡的位移是套在網格上的，物件要照原本的路重算。
        var step = delta - old;
        var lockstep = _quad == null && _warp == null;
        var m = Matrix;
        var (sx, sy) = Scales;
        GroupMotion.Together(_doc, MovingNodes, step, () =>
        {
            foreach (var (node, _) in _startMasks)
            {
                node.Mask = node.Mask?.Translated(step.X, step.Y);
                node.InvalidateComposite(_doc.Bounds);
            }
            foreach (var item in _items)
            {
                var present = item.StartElements.Where(start => item.Layer.FindElement(start.Id) != null).ToList();
                item.Layer.MoveTo(item.BaseOffset + delta,
                    lockstep ? [.. present.Select(start => item.Layer.FindElement(start.Id)!.Translated(step.X, step.Y))] : []);
                if (!lockstep)
                    foreach (var start in present) item.Layer.ReplaceElement(TransformedElement(item, start, m, sx, sy));

                if (item.LastStamp.IsEmpty || pixelsHandledExternally?.Invoke(item.Layer) == true) continue;
                // 純平移只改 Offset：效果快取是圖層座標、不必重算，只重新合成（含效果外擴）
                var pad = LayerEffectRenderer.TotalMargin(item.Layer);
                var dirty = SKRectI.Union(OffsetRect(item.LastStamp, old), OffsetRect(item.LastStamp, delta));
                dirty.Inflate(pad, pad);
                item.Layer.InvalidateComposite(dirty);
            }
        });
    }

    /// <summary>純平移時一起走的節點：變形中的每一層，加上遮色片跟著走的。</summary>
    private LayerNode[] MovingNodes => [.. _items.Select(i => i.Layer), .. _startMasks.Select(m => m.Layer)];

    private static SKRectI OffsetRect(SKRectI r, SKPointI d) =>
        r.IsEmpty ? r : new SKRectI(r.Left + d.X, r.Top + d.Y, r.Right + d.X, r.Bottom + d.Y);

    /// <summary>把文字物件更新到目前的累積矩陣（一律從起始快照換算）。</summary>
    private void UpdateElements()
    {
        var m = Matrix;
        var (sx, sy) = Scales;
        foreach (var item in _items)
        {
            if (_elementPreviews.StandsFor(item)) continue;
            _elementsReshaped = true;
            lock (_doc.SyncRoot)
            {
                foreach (var start in item.StartElements)
                {
                    if (item.Layer.FindElement(start.Id) != null)
                        item.Layer.ReplaceElement(TransformedElement(item, start, m, sx, sy));
                }
            }
        }
    }

    public void Dispose() => DisposeCore(null);

    /// <summary>
    /// session 結束時用這個：發布過覆疊的話 render thread 可能還在畫那些影像，
    /// 交給退役佇列延後釋放，不能就地 Dispose。
    /// </summary>
    internal void DisposeDeferred(Compositor compositor) => DisposeCore(compositor);

    private void DisposeCore(Compositor? compositor)
    {
        if (_disposed) return;
        DropStamp();
        _disposed = true;
        _overlay = null;
        _elementPreviews.Release(_overlayEverPublished ? compositor : null);
        foreach (var item in _items)
        {
            // 借來的原始像素屬於圖層的 LayerPixelSource，session 不能釋放它
            if (item.Pixels != null && item.OwnsPixels)
            {
                if (_overlayEverPublished && compositor != null) compositor.Retire(item.Pixels);
                else item.Pixels.Dispose();
            }
            item.Before.Dispose();
        }
        _items.Clear();
    }
}
