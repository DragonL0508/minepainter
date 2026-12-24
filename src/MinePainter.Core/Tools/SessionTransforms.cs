using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 擁有進行中的變形，集中開始／續接／重設／提交與取消。
/// 浮動內容與把手框仍交由 Session 協調，保留互斥與單一步 Undo 的順序。
/// </summary>
internal sealed class SessionTransforms(EditorSession session)
{
    private Document Document => session.Document;
    private HistoryManager History => session.History;
    private Compositor Compositor => session.Compositor;
    private FloatingSelection? Floating => session.Floating;
    private ITool ActiveTool => session.ActiveTool;
    private MoveTool Move => session.Move;
    private (Guid LayerId, Guid ElementId)? SelectedElement => session.SelectedElement;
    private void CommitFloating() => session.CommitFloating();
    private void Notify(string message) => session.Notify(message);
    private void RefreshSelectionHandles() => session.RefreshSelectionHandles();

    private TransformSession? _transform;

    /// <summary>進行中的變形框 session（移動工具的移動/縮放/旋轉；null = 無）。</summary>
    public TransformSession? Transform
    {
        get => _transform;
        private set
        {
            _transform = value;
            RefreshSelectionHandles();
        }
    }

    /// <summary>
    /// 對作用中圖層／群組開始變形 session（已在變形中則回傳現有的）。
    /// 與浮動選取互斥：先把浮動內容落地。
    /// </summary>
    public TransformSession? BeginTransform()
    {
        if (Transform != null) return Transform;
        CommitFloating();
        if (Document.ActiveLayer is not { } target) return null;

        if (Open(target, out var reason) is not { } session)
        {
            if (reason != null) Notify(reason);
            return null;
        }
        Transform = session;
        return session;
    }

    private TransformSession? Open(LayerNode target, out string? reason)
    {
        // 這些圖層還留著原始高清那份 → 從它續接（縮小落地後再拉大不糊，隔多久都一樣）
        reason = null;
        if (BuildResumeFromLayers(target) is { } resume &&
            TransformSession.Resume(Document, target, resume) is { } resumed) return resumed;
        return TransformSession.Begin(Document, target, out reason);
    }

    /// <summary>
    /// 一次做完的變形（自動對位）：開始、把框照 <paramref name="map"/> 移過去、落地成一步 undo。
    /// 不掛上 <see cref="Transform"/>（畫布上不會閃出變形框），所以背景執行緒也能呼叫；不可握著 Document.SyncRoot。
    /// 選取框在同一步收掉：它還框在舊位置，留著的話接著一拖只會提起落在框裡的那一塊，內容被撕成兩半。
    /// </summary>
    /// <param name="map">文件座標的縮放與平移，不能帶旋轉。</param>
    public bool TransformOnce(LayerNode target, SKMatrix map, string label)
    {
        if (Open(target, out _) is not { } t) return false;
        t.TargetRect = map.MapRect(t.TargetRect);
        Commit(t, label, dropped: session.Selection);
        return true;
    }

    /// <summary>目標底下所有點陣圖層（群組＝所有子孫）。</summary>
    private static List<RasterLayer>? RasterLayersOf(LayerNode target)
    {
        var layers = new List<RasterLayer>();
        switch (target)
        {
            case RasterLayer r: layers.Add(r); break;
            case GroupLayer g: layers.AddRange(DocumentCommands.RasterLayers(g)); break;
            default: return null;
        }
        return layers;
    }

    /// <summary>
    /// <paramref name="target"/> 底下每一層都還留著原始高清那份（<see cref="RasterLayer.ValidPixelSource"/>）
    /// —— 下一輪變形可以從原始重取樣，而不是從已經縮小的像素再放大。
    /// </summary>
    public bool HasResumeFor(LayerNode target) => BuildResumeFromLayers(target) != null;

    /// <summary>
    /// 從各圖層留著的原始高清來源組出續接資料；有一層沒有就整組不續接（回 null）。
    /// 像素的擁有權留在圖層那邊，session 只是借用。
    /// </summary>
    private TransformResume? BuildResumeFromLayers(LayerNode target)
    {
        if (RasterLayersOf(target) is not { Count: > 0 } layers) return null;

        // 映射逐層各算各的：各自變形過、或複製後搬開才編成群組的圖層，來源與位移都不一樣。
        // 以前整組共用第一層的映射，複本就被蓋到原件的位置上（2026-12-19 使用者回報「複製的物件消失」）
        var items = new (RasterLayer, LayerPixelSource, SKMatrix)[layers.Count];
        var samePre = true;
        var sameRotation = true;
        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (layer.ValidPixelSource is not { } src) return null;
            // 來源建立之後圖層被整層平移過：差值疊到映射上（像素還是同一份）
            var d = new SKPointI(layer.Offset.X - src.BaseOffset.X, layer.Offset.Y - src.BaseOffset.Y);
            var pre = d == SKPointI.Empty
                ? src.Matrix
                : SKMatrix.Concat(SKMatrix.CreateTranslation(d.X, d.Y), src.Matrix);
            items[i] = (layer, src, pre);
            if (i == 0) continue;
            samePre &= pre.Values.AsSpan().SequenceEqual(items[0].Item3.Values);
            sameRotation &= src.RotationDeg == items[0].Item2.RotationDeg;
        }

        var first = items[0].Item2;
        var rotation = sameRotation ? first.RotationDeg : 0f;
        // 框一律從「現在這幾層」算，不直接拿來源記的 TargetRect：那是當時一起變形的那一整組的框，
        // 群組成員刪過、或從群組單拉一層出來，框就還停在舊的那一大塊（2026-12-19 使用者回報）。
        // 沒旋轉＝貼著實際內容的框。來源記的是「整張原圖」落在畫布上的位置，素材四周有透明邊、
        // 或去背之後內容縮了，兩個框就不一樣大，一開始縮放會「跳一下」（2026-09-17 使用者回報）。
        var frame = rotation == 0f && VisibleContentRect(layers) is { } visible
            ? visible
            : RotatedFrame(items, rotation);
        if (frame.Width < 0.5f || frame.Height < 0.5f) return null;

        // 「原始尺寸」按框的比例換算，重設與 Shift 等比才對得上；前段各不相同就沒有共同的原始尺寸
        var originalSize = frame.Size;
        var stored = first.TargetRect;
        if (samePre && stored.Width > 0.5f && stored.Height > 0.5f)
        {
            originalSize = new SKSize(
                first.OriginalSize.Width * frame.Width / stored.Width,
                first.OriginalSize.Height * frame.Height / stored.Height);
        }
        return new TransformResume(target, items, samePre, frame, rotation, originalSize);
    }

    /// <summary>
    /// 轉了 <paramref name="rotation"/> 度的框：各層原始像素的框依自己的映射落到畫面上之後，
    /// 在那個角度下的外框；每層再用它自己記的框夾一次（那個框可能貼著內容、比整張原圖小）。
    /// 回傳未旋轉的矩形 —— 框＝它繞自己的中心轉 rotation 度。
    /// </summary>
    private static SKRect RotatedFrame((RasterLayer Layer, LayerPixelSource Source, SKMatrix Pre)[] items, float rotation)
    {
        var unrotate = SKMatrix.CreateRotationDegrees(-rotation);
        SKRect? acc = null;
        foreach (var (layer, src, pre) in items)
        {
            var box = SKMatrix.Concat(unrotate, pre).MapRect(
                new SKRect(src.Bounds.Left, src.Bounds.Top, src.Bounds.Right, src.Bounds.Bottom));
            if (src.RotationDeg == rotation)
            {
                var stored = src.TargetRect;
                var center = unrotate.MapPoint(
                    stored.MidX + layer.Offset.X - src.BaseOffset.X,
                    stored.MidY + layer.Offset.Y - src.BaseOffset.Y);
                var clipped = SKRect.Intersect(box, SKRect.Create(
                    center.X - stored.Width / 2f, center.Y - stored.Height / 2f, stored.Width, stored.Height));
                if (clipped.Width > 0 && clipped.Height > 0) box = clipped;
            }
            acc = acc is { } a
                ? new SKRect(Math.Min(a.Left, box.Left), Math.Min(a.Top, box.Top),
                    Math.Max(a.Right, box.Right), Math.Max(a.Bottom, box.Bottom))
                : box;
        }

        var frame = acc ?? SKRect.Empty;
        var mid = SKMatrix.CreateRotationDegrees(rotation).MapPoint(frame.MidX, frame.MidY);
        frame.Offset(mid.X - frame.MidX, mid.Y - frame.MidY);
        return frame;
    }

    /// <summary>
    /// 這些圖層實際內容的外框（像素 ∪ 物件框，doc 座標，不含效果外擴）——
    /// 與 <see cref="TransformSourceCapture.Begin"/> 第一輪用的框同一個定義。
    /// </summary>
    private SKRect? VisibleContentRect(List<RasterLayer> layers)
    {
        SKRect? acc = null;
        void Add(SKRect r) => acc = acc is { } a
            ? new SKRect(Math.Min(a.Left, r.Left), Math.Min(a.Top, r.Top),
                Math.Max(a.Right, r.Right), Math.Max(a.Bottom, r.Bottom))
            : r;

        lock (Document.SyncRoot)
        {
            foreach (var layer in layers)
            {
                var b = layer.Surface.ExactContentBounds();
                if (b.Width > 0 && b.Height > 0)
                {
                    Add(new SKRect(b.Left + layer.Offset.X, b.Top + layer.Offset.Y,
                        b.Right + layer.Offset.X, b.Bottom + layer.Offset.Y));
                }
                foreach (var el in layer.Elements)
                {
                    var eb = el.FrameBounds;
                    if (!eb.IsEmpty) Add(eb);
                }
            }
        }
        return acc is { Width: >= 1, Height: >= 1 } ? acc : null;
    }

    /// <summary>把變形結果烙進圖層並記單一步 undo；恰好回到原狀時無損還原、不記步驟。</summary>
    public void CommitTransform()
    {
        if (Transform is not { } t) return;
        Commit(t, t.IsGroup ? "變形群組" : "變形圖層");
        RefreshSelectionHandles();
    }

    /// <param name="dropped">要跟著在同一步收掉的選取。</param>
    private void Commit(TransformSession t, string label, SelectionMask? dropped = null)
    {
        // 把手還拖著就落地（Enter、工具快捷鍵、Ctrl+Z）：手勢期間圖層像素是清空的、畫面由預覽圖代替，
        // 不先結束手勢的話 BuildCommit 什麼都蓋不回去，記下來的那一步等於「清空圖層」
        if (t.GestureActive) t.EndGesture();
        t.FinishStamp(); // 先換進圖層再放掉 session：反過來的話，等它算完的那段時間畫面會露出變形前的樣子

        if (t.IsIdentity)
        {
            Transform = null;
            t.RestoreOriginal(); // 蓋章期間的 Low/High 重取樣通通不留下 —— 逐位元回到原狀
        }
        else
        {
            // 最後這一章也可能算不出來（記憶體不夠）：成功了才放掉 session，不然丟出例外時變形就跟著不見
            var entry = t.BuildCommit(label);
            Transform = null;
            var sourcesBefore = t.SourcesBeforeCommit();
            // 把原始高清掛回各圖層：之後對同一目標再變形就從它重取樣（存檔也存這一份）
            t.PublishPixelSources();
            if (entry != null)
            {
                entry = t.WithSourceSwap(entry, sourcesBefore);
                if (dropped != null)
                {
                    session.ApplySelection(null);
                    entry = new CompositeHistoryEntry(label, entry, new ActionHistoryEntry(label, SKRectI.Empty,
                        undo: _ => session.ApplySelection(dropped),
                        redo: _ => session.ApplySelection(null),
                        memoryCost: SelectionCommands.HeldMask(dropped, null)));
                }
                History.Push(entry);
            }
        }
        t.DisposeDeferred(Compositor); // render thread 可能還在畫覆疊影像
    }

    /// <summary>放棄變形，無損還原開始時的像素與文字物件（Esc）。</summary>
    public void CancelTransform()
    {
        var t = Transform;
        if (t == null) return;
        Transform = null;
        t.RestoreOriginal();
        t.DisposeDeferred(Compositor);
        RefreshSelectionHandles();
    }

    /// <summary>
    /// 依模式開始（或切換）變形：Free＝一般變形框；Perspective＝四角模式；Warp＝彎曲模式。
    /// 目標含文字物件時先自動「圖層文字平面化」再框（PS 也是先柵格化；Esc 取消會連平面化一起還原）。
    /// 已在對應模式就回傳現有 session；做不到回 null。
    /// </summary>
    public TransformSession? EnterTransformMode(TransformMode mode)
    {
        var t = Transform ?? BeginTransform();
        if (t == null) return null;
        if (mode == TransformMode.Free) return t;
        if (mode == TransformMode.Perspective && t.Quad != null && t.Warp == null) return t;
        if (mode == TransformMode.Warp && t.Warp != null) return t;

        // 文字物件不必平面化：透視／彎曲疊在文字的輸出端（TextElement.Deform），改字照樣套（使用者明示）
        var ok = mode == TransformMode.Warp ? t.EnterWarpMode() : t.EnterQuadMode();
        if (!ok) Notify("此圖層無法進入這種變形");
        RefreshSelectionHandles();
        return t;
    }

    /// <summary>
    /// 目前框住的東西「可以重設的旋轉角度」：變形 session 的角度、或選中文字物件的 Rotation；
    /// null＝框住的東西沒有角度這回事（純選取範圍、圖層內容框）。
    /// </summary>
    public float? FrameRotation
    {
        get
        {
            if (Transform is { } t) return t.RotationDeg;
            lock (Document.SyncRoot)
            {
                return SelectedTextLocked() is { } sel ? sel.Element.Rotation : null;
            }
        }
    }

    /// <summary>框住的東西有沒有「角度或比例」可以重設（畫布上那顆重置鈕亮不亮）。</summary>
    public bool CanResetTransform
    {
        get
        {
            if (Transform is { } t) return t.CanReset;
            // 沒在變形、但剛落地的變形還能續接（點出去再點回來）：重設要能回到最原始
            if (ActiveTool == Move && Floating == null && Document.ActiveLayer is { } node && HasResumeFor(node))
                return true;
            lock (Document.SyncRoot)
            {
                return SelectedTextLocked() is { } sel && sel.Element.IsTransformed;
            }
        }
    }

    /// <summary>
    /// 把框住的東西轉回 0°、比例回到原始（畫布上選取框旁的重置鈕）。
    /// 變形 session：角度歸零、框回到原始尺寸（維持目前中心；session 仍開著，落地時仍是單一步，
    /// 恰好回到原位就是無損還原）；文字物件：以框中心為軸轉正、ScaleX 回 1、記一步「重設角度與比例」。
    /// 回傳 false＝沒有可重設的東西。
    /// </summary>
    public bool ResetTransform()
    {
        if (Transform is { } t)
        {
            if (!CanResetTransform) return false;
            // 回到「最原始」：退出四角／彎曲、角度 0、尺寸回原始（含續接的上一輪也一起丟掉），位置留在原地
            t.ResetAll();
            t.Apply(preview: false);
            RefreshSelectionHandles();
            return true;
        }

        // 沒在變形、剛落地的變形還能續接：用續接點開一輪、重設、直接落地（單一步 undo）
        if (ActiveTool == Move && Floating == null && Document.ActiveLayer is { } node && HasResumeFor(node))
        {
            var resumed = BeginTransform();
            if (resumed == null) return false;
            resumed.ResetAll();
            resumed.Apply(preview: false);
            CommitTransform();
            RefreshSelectionHandles();
            return true;
        }

        RasterLayer layer;
        TextElement element;
        lock (Document.SyncRoot)
        {
            if (SelectedTextLocked() is not { } sel || !sel.Element.IsTransformed) return false;
            (layer, element) = sel;
        }
        VectorCommands.ReplaceElement(Document, History, layer, element,
            element.WithTransformReset(), "重設角度與比例");
        RefreshSelectionHandles();
        return true;
    }

    /// <summary>選中、且在作用中圖層上的文字物件（須在 SyncRoot 內）。</summary>
    private (RasterLayer Layer, TextElement Element)? SelectedTextLocked()
    {
        if (SelectedElement is not { } sel) return null;
        if (Document.FindLayer(sel.LayerId) is not RasterLayer layer) return null;
        if (!ReferenceEquals(layer, Document.ActiveLayer)) return null;
        if (layer.FindElement(sel.ElementId) is not TextElement element) return null;
        return (layer, element);
    }

    /// <summary>合成器停止後釋放變形，仍沿用延後退役影像的路徑。</summary>
    public void DisposeAfterRenderingStopped()
    {
        Transform?.DisposeDeferred(Compositor);
        Transform = null;
    }
}
