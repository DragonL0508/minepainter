using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using MinePainter.Core.Compositing;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 走 ISkiaSharpApiLeaseFeature 直接拿 GPU-backed SKCanvas：文件內容交給 <see cref="GpuLayerRenderer.DrawFrame"/>，
/// 這裡每幀在上面疊畫格線、選取螞蟻線與工具幾何預覽。在 Avalonia render thread 執行。
/// </summary>
public sealed class CanvasDrawOperation : ICustomDrawOperation
{
    private readonly EditorSession _session;
    private readonly Compositor _compositor;
    private readonly int _docWidth;
    private readonly int _docHeight;
    private readonly ViewportTransform _viewport;
    private readonly FrameStats _stats;
    private readonly GpuLayerRenderer _gpuRenderer;
    private readonly long _contentSerial;

    private readonly bool _highlightSelection;
    private readonly bool _showPixelGrid;
    private readonly bool _showPrintGuides;
    private readonly Core.Documents.PrintSpec? _printSpec;
    private readonly double _printDpi;
    private readonly float _contentFade;

    private readonly bool _smoothZoom;

    public CanvasDrawOperation(Rect bounds, EditorSession session, ViewportTransform viewport,
        FrameStats stats, GpuLayerRenderer gpuRenderer, long contentSerial, bool showPixelGrid = false,
        float contentFade = 1f, bool smoothZoom = false, bool showPrintGuides = true)
    {
        _contentSerial = contentSerial;
        _showPrintGuides = showPrintGuides;
        _printSpec = session.Document.Print;
        _printDpi = session.Document.CanvasDpi;
        _gpuRenderer = gpuRenderer;
        _smoothZoom = smoothZoom;
        _contentFade = Math.Clamp(contentFade, 0f, 1f);
        _showPixelGrid = showPixelGrid;
        Bounds = bounds;
        _session = session;
        _compositor = session.Compositor;
        _docWidth = session.Document.Width;
        _docHeight = session.Document.Height;
        _viewport = viewport;
        _stats = stats;
        _highlightSelection = session.ActiveTool == session.RectSelect ||
                              session.ActiveTool == session.EllipseSelect ||
                              session.ActiveTool == session.Lasso ||
                              session.ActiveTool == session.Wand ||
                              session.ActiveTool == session.MoveSelection;
        _showPenPath = session.ActiveTool == session.Pen;
    }

    private readonly bool _showPenPath;

    public Rect Bounds { get; }

    // 螞蟻線的影像留到選取或視埠變了才重算（render thread 專用）
    private static readonly SelectionOverlay Selection = new();

    public bool HitTest(Point p) => Bounds.Contains(p);

    public bool Equals(ICustomDrawOperation? other) => false;

    public void Render(ImmediateDrawingContext context)
    {
        var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (leaseFeature is null)
        {
            // 軟體渲染 fallback（WriteableBitmap 路徑）之後里程碑再補。
            return;
        }

        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; // 上屏執行緒是 Avalonia 開的，只有在這裡碰得到（見 Program）
        using var lease = leaseFeature.Lease();
        var canvas = lease.SkCanvas;

        _compositor.CollectRetired();
        Compositor.CollectGlobalRetired(); // 背景分頁交出來的影像（它們自己沒有幀可以收）
        _stats.OnFrame();
        if (TextBench.Enabled) TextBench.Run(canvas);

        var frameClock = System.Diagnostics.Stopwatch.StartNew();

        canvas.Save();
        canvas.ClipRect(SKRect.Create(0, 0, (float)Bounds.Width, (float)Bounds.Height));
        canvas.Clear(AppTheme.CanvasSurround);
        DrawBackdrop(canvas);

        // 分頁切換的 fade 由 CanvasView.ContentFade 帶進來（不動 Visual.Opacity ——
        // Opacity=0 時 Avalonia 會把整個子樹剔除不畫，畫面直接變窗底黑色「閃一下」；
        // lease.CurrentOpacity 也未必反映祖先的動畫值）。
        // 只淡文件內容（棋盤格/tiles/覆疊），外圍底色與背景圖維持不動，淡出時工作區不會閃黑。
        var opacity = Math.Min(lease.CurrentOpacity, _contentFade);
        var hasAlphaLayer = opacity < 1;
        if (hasAlphaLayer)
        {
            using var alphaPaint = new SKPaint
            {
                Color = SKColors.White.WithAlpha((byte)Math.Clamp(opacity * 255, 0, 255)),
            };
            canvas.SaveLayer(alphaPaint);
        }

        if (VisibleTiles() is { } tiles) // 不看合成結果也要報：效果先算看得到的，預覽算到看得出來的解析度就好
            _compositor.SetVisibleTiles(tiles, GpuLayerRenderer.LodLevelFor(_viewport.Scale * canvas.TotalMatrix.ScaleX));
        // 棋盤格、圖層，以及所有會跟圖層交接的覆疊；內容沒變的話只是把上一幀再貼一次
        _gpuRenderer.DrawFrame(canvas, _session, new SKSize((float)Bounds.Width, (float)Bounds.Height), _viewport,
            _contentSerial, lease.GrContext, DrawTiles,
            lease.GrContext == null ? long.MaxValue : GpuLayerRenderer.UploadBudgetBytes);

        canvas.Save();
        canvas.Translate((float)_viewport.OffsetX, (float)_viewport.OffsetY);
        var s = (float)_viewport.Scale;
        canvas.Scale(s, s);

        // 只有格線夾到文件範圍；選取框與把手要畫在畫布外（見下）
        canvas.Save();
        canvas.ClipRect(SKRect.Create(0, 0, _docWidth, _docHeight));
        DrawPixelGrid(canvas);
        canvas.Restore();

        // 覆疊（螞蟻線／選取框／把手）不裁切：物件或選取被拉到畫布外時，
        // 把手還是要看得見才拉得回來（Pinta 把「把手在畫布外就不畫」列為 bug #1955）。
        DrawSelectionAndPreview(canvas);
        DrawPrintGuides(canvas);
        canvas.Restore();                       // viewport 變換
        if (hasAlphaLayer) canvas.Restore();    // 合成 alpha layer（fade）
        canvas.Restore();                       // 最外層 clip

        _stats.PendingTiles = _gpuRenderer.PendingTiles;
        _stats.RecordFrameCost(_gpuRenderer.LastLockWaitMs, frameClock.Elapsed.TotalMilliseconds, _gpuRenderer.LastFrameOnGpu);
    }

    /// <summary>看得到的 tile 範圍（含兩端）；整份都在檢視區外就是 null。</summary>
    private SKRectI? VisibleTiles()
    {
        var invS = 1.0 / _viewport.Scale;
        var docL = Math.Max(0, (0 - _viewport.OffsetX) * invS);
        var docT = Math.Max(0, (0 - _viewport.OffsetY) * invS);
        var docR = Math.Min(_docWidth, (Bounds.Width - _viewport.OffsetX) * invS);
        var docB = Math.Min(_docHeight, (Bounds.Height - _viewport.OffsetY) * invS);
        if (docR <= docL || docB <= docT) return null;

        return new SKRectI(
            Math.Clamp((int)(docL / Tile.Size), 0, _compositor.TileCols - 1),
            Math.Clamp((int)(docT / Tile.Size), 0, _compositor.TileRows - 1),
            Math.Clamp((int)((docR - 1) / Tile.Size), 0, _compositor.TileCols - 1),
            Math.Clamp((int)((docB - 1) / Tile.Size), 0, _compositor.TileRows - 1));
    }

    /// <summary>
    /// 退路：GPU 路徑畫到一半出錯時，貼合成器的 tile，再補上合成器交給這裡畫的覆疊。
    /// canvas 在文件座標、已經夾在畫布範圍內；回傳還有幾格沒合成好。
    /// </summary>
    private int DrawTiles(SKCanvas canvas)
    {
        if (VisibleTiles() is not { } tiles) return 0;
        int c0 = tiles.Left, r0 = tiles.Top, c1 = tiles.Right, r1 = tiles.Bottom;
        var pending = 0;
        var quality = QualityFor(_viewport.Scale);
        using var tilePaint = new SKPaint { FilterQuality = quality };

        // 拖曳中被拆下來的整個圖層：合成結果裡沒有它，由這裡補上。
        // 只有轉場中（剛拆下來、或正在交還）才需要逐格判斷歸誰畫；
        // 拖曳穩定期間可見範圍全是乾淨的，整片畫一次就好。
        var visibleRect = new SKRectI(c0 * Tile.Size, r0 * Tile.Size,
            (c1 + 1) * Tile.Size, (r1 + 1) * Tile.Size);
        var layerOverlay = _session.LayerOverlay;
        var overlayInTransition = layerOverlay != null && !_compositor.IsRegionClean(visibleRect);

        for (var cy = r0; cy <= r1; cy++)
        for (var cx = c0; cx <= c1; cx++)
        {
            var idx = new TileIndex(cx, cy);
            if (_compositor.TryGetTile(idx, out var img))
            {
                if (img != null)
                {
                    // 最右／最下那格只取畫布內的那一段（見 GpuLayerRenderer.DrawWithin：
                    // 不然縮小檢視時邊緣會混到格子裡「畫布外」的透明，透出一條白線）
                    var dst = SKRect.Create(cx * Tile.Size, cy * Tile.Size, Tile.Size, Tile.Size);
                    var inter = SKRect.Intersect(dst, SKRect.Create(0, 0, _docWidth, _docHeight));
                    if (inter == dst) canvas.DrawImage(img, dst.Left, dst.Top, tilePaint);
                    else if (inter.Width > 0 && inter.Height > 0)
                        canvas.DrawImage(img, SKRect.Create(0, 0, inter.Width, inter.Height), inter, tilePaint);
                }
            }
            else
            {
                pending++;
            }

            if (overlayInTransition && layerOverlay!.ShouldDraw(_compositor.IsTileClean(idx)))
            {
                var tileRect = idx.ToPixelRect();
                canvas.Save();
                canvas.ClipRect(new SKRect(tileRect.Left, tileRect.Top, tileRect.Right, tileRect.Bottom));
                layerOverlay.Draw(canvas, tileRect, quality);
                canvas.Restore();
            }
        }

        if (layerOverlay != null && !overlayInTransition && layerOverlay.ShouldDraw(tileIsClean: true))
            layerOverlay.Draw(canvas, visibleRect, quality);

        // 拖曳中的浮動內容、物件、變形手勢不進合成器：逐格重合成的成本正比於面積，大片內容會看到一格一格追上來。
        // 改成一張圖上屏，成本與面積無關；FloatingOverlay 只有在結果完全相同時才非 null（見 FloatingSelection.CanOverlay）。
        // Ghost 與交接中的變形＝已經落地、但合成器還沒重畫完的殘影，少了它畫面會閃一下。
        if (_session.Ghost is { } ghost) PlacedImage.Of(ghost, quality).Draw(canvas);
        if (_session.ElementOverlay is { Image: not null } element) PlacedImage.Of(element, quality).Draw(canvas);
        if (_session.FloatingOverlay is { } floating) PlacedImage.Of(floating, quality).Draw(canvas);
        if (_session.Transform?.Overlay is { } gesture)
            foreach (var item in gesture.Items)
                if (item.Image != null) PlacedImage.Of(item, gesture.Warp).Draw(canvas);
        return pending;
    }

    /// <summary>
    /// 畫布外圍的背景圖（使用者自選）：以「填滿」方式鋪滿整個檢視區、置中裁切，
    /// 疊在外圍底色上（預設 10% 不透明度）。畫布本身之後會被棋盤格＋內容蓋掉。
    /// </summary>
    private void DrawBackdrop(SKCanvas canvas)
    {
        var image = CanvasBackdrop.Image;
        var alpha = CanvasBackdrop.Alpha;
        if (image == null || alpha == 0) return;

        var bw = (float)Bounds.Width;
        var bh = (float)Bounds.Height;
        if (bw <= 0 || bh <= 0) return;

        var scale = Math.Max(bw / image.Width, bh / image.Height);
        var w = image.Width * scale;
        var h = image.Height * scale;
        var dst = SKRect.Create((bw - w) / 2, (bh - h) / 2, w, h);

        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha(alpha),
            FilterQuality = SKFilterQuality.Medium,
        };
        canvas.DrawImage(image, dst, paint);
    }

    /// <summary>在 doc 座標系（canvas 已套 viewport 變換）畫螞蟻線與工具預覽。</summary>
    /// <summary>
    /// 上屏取樣：縮小 → Medium（linear+mipmap）；放大（含非整數倍）→ nearest。
    /// 像素創作是核心：64×64 的圖放到 12.3 倍時用 bilinear 會整張糊掉，硬邊比階梯抖動重要（與 paint.net 一致）。
    /// </summary>
    private SKFilterQuality QualityFor(double scale) =>
        scale < 1 ? SKFilterQuality.Medium
        : _smoothZoom ? SKFilterQuality.Low // 檢視 → 放大時平滑取樣（雙線性）
        : SKFilterQuality.None;

    // 出血紅、安全框洋紅（InDesign 的慣例：bleed guide 紅、margin guide 洋紅）
    private static readonly SKColor TrimGuideColor = new(0xE0, 0x30, 0x30);
    private static readonly SKColor SafeGuideColor = new(0xD0, 0x40, 0xD0);

    /// <summary>
    /// 出血與安全框：裁切線＝畫布往內縮一個出血，安全框＝裁切線再往內縮安全距離。
    /// 畫在文件範圍 clip 之外（線就壓在畫布邊界上，裁掉會只剩半條）。
    /// **永遠只存在於畫面上** —— 匯出走的是合成結果，輔助線不在裡面。
    /// </summary>
    private void DrawPrintGuides(SKCanvas canvas)
    {
        if (!_showPrintGuides || _printSpec is not { } spec) return;
        if (spec.BleedMm <= 0 && spec.SafeMm <= 0) return;

        var screenPx = (float)(1.0 / _viewport.Scale); // 線寬在螢幕上恆為 1px
        using var paint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = screenPx };
        var trim = spec.TrimRect(_docWidth, _docHeight, _printDpi);

        if (spec.BleedMm > 0)
        {
            paint.Color = TrimGuideColor;
            canvas.DrawRect(trim, paint);
        }

        if (spec.SafeMm > 0)
        {
            var safe = spec.SafeRect(_docWidth, _docHeight, _printDpi);
            var dash = 4f * screenPx;
            using var effect = SKPathEffect.CreateDash([dash, dash], 0);
            paint.Color = SafeGuideColor;
            paint.PathEffect = effect;
            canvas.DrawRect(safe, paint);
            paint.PathEffect = null;
        }
    }

    /// <summary>
    /// 像素格線（對像素創作是核心功能）。線寬用 1/zoom 讓螢幕上恆為 1px，
    /// 並用同尺度的虛線讓格線夠淡不蓋住內容。放大不到 300% 時不畫。
    /// </summary>
    private void DrawPixelGrid(SKCanvas canvas)
    {
        if (!_showPixelGrid) return;
        var scale = _viewport.Scale;
        if (scale < 3) return; // 放大不到 300%（一格不足 3 螢幕像素）就沒有意義

        var screenPx = (float)(1.0 / scale);
        using var dash = SKPathEffect.CreateDash([screenPx, screenPx], 0);
        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = screenPx,
            Color = new SKColor(0, 0, 0, 0x80),
            PathEffect = dash,
        };

        // 只畫可見範圍內的格線
        var invS = 1.0 / scale;
        var l = Math.Max(0, (int)((0 - _viewport.OffsetX) * invS));
        var t = Math.Max(0, (int)((0 - _viewport.OffsetY) * invS));
        var r = Math.Min(_docWidth, (int)Math.Ceiling((Bounds.Width - _viewport.OffsetX) * invS));
        var b = Math.Min(_docHeight, (int)Math.Ceiling((Bounds.Height - _viewport.OffsetY) * invS));
        if (r <= l || b <= t) return;

        for (var y = t; y <= b; y++) canvas.DrawLine(l, y, r, y, paint);
        for (var x = l; x <= r; x++) canvas.DrawLine(x, t, x, b, paint);
    }

    private void DrawSelectionAndPreview(SKCanvas canvas)
    {
        var screenPx = (float)(1.0 / _viewport.Scale); // 螢幕 1px 對應的 doc 長度
        var dash = SelectionOverlay.Dash * screenPx;
        var phase = Environment.TickCount % 1000 / 1000f * dash * 2;
        var view = SKRect.Create((float)(-_viewport.OffsetX / _viewport.Scale), (float)(-_viewport.OffsetY / _viewport.Scale),
            (float)(Bounds.Width / _viewport.Scale), (float)(Bounds.Height / _viewport.Scale));

        // 螞蟻線圈的是「實際選到的像素」（套索／魔術棒的不規則形狀照著走），
        // 藍框與把手圈的是「可以拖的東西」—— 兩者各答一個問題，不是同一條線。
        Selection.Draw(canvas, _session, view, screenPx, phase, _highlightSelection);

        // 彎曲模式（扭曲）的把手框：3×3 貝茲網格線＋16 個控制點（角＝方塊、切線把手＝圓、內點＝小方塊）
        if (_session.SelectionHandlesWarp is { } warp)
        {
            var accent = new SKColor(0x2A, 0x9D, 0xF4);
            using var gridPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke, StrokeWidth = screenPx,
                Color = accent.WithAlpha(0xB0), IsAntialias = true,
            };
            using var grid = warp.GridPath();
            canvas.DrawPath(grid, gridPaint);

            using var wfill = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var wstroke = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = screenPx, Color = accent, IsAntialias = true };
            using var tangent = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = screenPx, Color = accent.WithAlpha(0x90), IsAntialias = true };
            var pts = warp.Points;
            // 角點到切線把手的連線
            foreach (var corner in new[] { 0, 3, 12, 15 })
            {
                var (a, b) = Core.Tools.WarpMesh.CornerHandles(corner);
                canvas.DrawLine(pts[corner], pts[a], tangent);
                canvas.DrawLine(pts[corner], pts[b], tangent);
            }
            var ws = 4f * screenPx;
            for (var i = 0; i < 16; i++)
            {
                var p = pts[i];
                var r = i / 4; var c = i % 4;
                var isCorner = Core.Tools.WarpMesh.IsCorner(i);
                var isInner = r is 1 or 2 && c is 1 or 2;
                if (isCorner)
                {
                    var box = SKRect.Create(p.X - ws, p.Y - ws, ws * 2, ws * 2);
                    canvas.DrawRect(box, wfill);
                    canvas.DrawRect(box, wstroke);
                }
                else if (isInner)
                {
                    var s = ws * 0.7f;
                    var box = SKRect.Create(p.X - s, p.Y - s, s * 2, s * 2);
                    canvas.DrawRect(box, wfill);
                    canvas.DrawRect(box, wstroke);
                }
                else
                {
                    canvas.DrawCircle(p, ws * 0.8f, wfill);
                    canvas.DrawCircle(p, ws * 0.8f, wstroke);
                }
            }
        }
        // 四角模式（透視）的把手框：畫四邊形本身＋四個角把手
        else if (_session.SelectionHandlesQuad is { Length: 4 } quad)
        {
            using var qframe = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = screenPx,
                Color = new SKColor(0x2A, 0x9D, 0xF4),
                IsAntialias = true,
            };
            using var qpath = new SKPath();
            qpath.MoveTo(quad[0]);
            for (var i = 1; i < 4; i++) qpath.LineTo(quad[i]);
            qpath.Close();
            canvas.DrawPath(qpath, qframe);

            using var qfill = new SKPaint { Color = SKColors.White, IsAntialias = true };
            var qs = 4f * screenPx;
            var handles = Core.Tools.QuadGeometry.HandlePoints(quad);
            for (var i = 0; i < 4; i++)
            {
                var box = SKRect.Create(handles[i].X - qs, handles[i].Y - qs, qs * 2, qs * 2);
                canvas.DrawRect(box, qfill);
                canvas.DrawRect(box, qframe);
            }
        }
        // 向量元素選取把手（變形 session 旋轉時整個框跟著轉）
        else if (_session.SelectionHandles is { } hr)
        {
            var frameRotation = _session.SelectionHandlesRotation;
            var rotated = Math.Abs(frameRotation) > 0.01f;
            if (rotated)
            {
                canvas.Save();
                canvas.RotateDegrees(frameRotation, hr.MidX, hr.MidY);
            }

            using var frame = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = screenPx,
                Color = new SKColor(0x2A, 0x9D, 0xF4),
                IsAntialias = true,
            };
            // 框住的是像素選取時不描這圈藍線：螞蟻線已經圈出邊界了，矩形選取下兩者
            // 位置完全重合，描了只是同一條線畫兩次（看起來像沒對齊的雙線）。只留把手。
            if (_session.SelectionHandlesKind != Core.Tools.HandleDragController.TargetKind.Selection)
                canvas.DrawRect(hr, frame);

            using var handleFill = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var handleStroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = screenPx,
                Color = new SKColor(0x2A, 0x9D, 0xF4),
                IsAntialias = true,
            };
            var hs = 4f * screenPx;
            // 四角＋四邊中點（與 MoveTool.HitCorner 同一份位置）
            foreach (var c in Core.Tools.MoveTool.HandlePoints(hr))
            {
                var box = SKRect.Create(c.X - hs, c.Y - hs, hs * 2, hs * 2);
                canvas.DrawRect(box, handleFill);
                canvas.DrawRect(box, handleStroke);
            }

            if (rotated) canvas.Restore();
        }

        // 對齊模式吸附中的導線（畫布中線/邊；吸到哪條畫哪條）
        if (_session.SnapGuides is { } snapGuides)
        {
            var doc = _session.Document;
            using var guidePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = screenPx,
                Color = new SKColor(0x2A, 0x9D, 0xF4, 0xD0),
                IsAntialias = true,
            };
            // 線段只畫在「參與對齊的兩個框」之間（各端外伸一小截，看得出是同一條線）；
            // 長度未知（NaN）時退回整條畫布
            var overhang = 12f * screenPx;
            foreach (var g in snapGuides.XLines)
            {
                var (a, b) = float.IsNaN(g.Start) ? (0f, (float)doc.Height) : (g.Start - overhang, g.End + overhang);
                canvas.DrawLine(g.Position, a, g.Position, b, guidePaint);
            }
            foreach (var g in snapGuides.YLines)
            {
                var (a, b) = float.IsNaN(g.Start) ? (0f, (float)doc.Width) : (g.Start - overhang, g.End + overhang);
                canvas.DrawLine(a, g.Position, b, g.Position, guidePaint);
            }
        }

        // 工具幾何預覽：形狀工具用元素本身真正渲染（所見即所得），其餘畫折線（選取框/套索軌跡）
        var preview = _session.Preview;
        if (preview?.Element is { } element)
        {
            var docSize = _session.Document;
            canvas.Save();
            canvas.ClipRect(SKRect.Create(0, 0, docSize.Width, docSize.Height));
            if (_session.Selection is { IsEmpty: false } mask) SelectionOverlay.DrawInside(canvas, mask, view, element.Render);
            else element.Render(canvas);
            canvas.Restore();
        }
        else if (preview is { Points.Count: > 1 })
        {
            using var path = new SKPath();
            path.MoveTo(preview.Points[0]);
            for (var i = 1; i < preview.Points.Count; i++) path.LineTo(preview.Points[i]);
            if (preview.Closed) path.Close();

            using var dashEffect = SKPathEffect.CreateDash([dash, dash], phase);
            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = screenPx,
                Color = new SKColor(0x2A, 0x9D, 0xF4),
                PathEffect = dashEffect,
                IsAntialias = true,
            };
            canvas.DrawPath(path, paint);
        }

        if (_showPenPath && _session.PenPath is { IsEmpty: false } pen)
            DrawPenPath(canvas, pen, screenPx, neighborHandles: true);

        if (_session.NodeEdit is { } node)
            DrawNodeEdit(canvas, node, screenPx);
    }

    /// <summary>節點工具：每條輪廓照鋼筆路徑的樣子畫（選中的錨點實心），再疊上框選矩形。</summary>
    private static void DrawNodeEdit(SKCanvas canvas, Core.Tools.NodeEdit node, float screenPx)
    {
        for (var c = 0; c < node.Element.Contours.Length; c++)
        {
            var index = c;
            var contour = node.Element.Contours[c];
            if (node.Active is { } active && active.Contour == c) contour = contour.WithActive(active.Anchor);
            DrawPenPath(canvas, contour, screenPx, i => node.Selected.Contains((index, i)));
        }

        if (node.Marquee is { } marquee)
        {
            using var dash = SKPathEffect.CreateDash([4f * screenPx, 4f * screenPx], 0);
            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke, StrokeWidth = screenPx,
                Color = new SKColor(0x2A, 0x9D, 0xF4), PathEffect = dash, IsAntialias = true,
            };
            canvas.DrawRect(marquee, paint);
        }
    }

    /// <summary>
    /// 鋼筆工作路徑：曲線（白底＋主題藍雙層，任何底色都看得見）、錨點方塊（選中＝實心）、
    /// 選中錨點的把手（細線＋小圓）。全部維持螢幕固定大小。
    /// </summary>
    private static void DrawPenPath(SKCanvas canvas, Core.Vectors.PenPath pen, float screenPx,
        Func<int, bool>? selected = null, bool neighborHandles = false)
    {
        var accent = new SKColor(0x2A, 0x9D, 0xF4);
        using var curve = pen.ToSKPath();
        using var under = new SKPaint
        {
            Style = SKPaintStyle.Stroke, StrokeWidth = 3f * screenPx,
            Color = new SKColor(0xFF, 0xFF, 0xFF, 0xB0), IsAntialias = true,
        };
        using var over = new SKPaint
        {
            Style = SKPaintStyle.Stroke, StrokeWidth = screenPx, Color = accent, IsAntialias = true,
        };
        canvas.DrawPath(curve, under);
        canvas.DrawPath(curve, over);

        using var fill = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var fillActive = new SKPaint { Color = accent, IsAntialias = true };
        using var handleLine = new SKPaint
        {
            Style = SKPaintStyle.Stroke, StrokeWidth = screenPx,
            Color = new SKColor(0x2A, 0x9D, 0xF4, 0xC0), IsAntialias = true,
        };
        var hs = 3.5f * screenPx;
        var r = 3f * screenPx;

        // 選中錨點的把手先畫（在錨點底下）
        foreach (var (index, isOut) in neighborHandles
                     ? pen.VisibleHandles()
                     : pen.VisibleHandles().Where(h => h.Anchor == pen.Active))
        {
            var a = pen.Anchors[index];
            var h = isOut ? a.HandleOut : a.HandleIn;
            canvas.DrawLine(a.Point, h, handleLine);
            canvas.DrawCircle(h, r, fill);
            canvas.DrawCircle(h, r, over);
        }

        for (var i = 0; i < pen.Count; i++)
        {
            var p = pen.Anchors[i].Point;
            var box = SKRect.Create(p.X - hs, p.Y - hs, hs * 2, hs * 2);
            canvas.DrawRect(box, i == pen.Active || selected?.Invoke(i) == true ? fillActive : fill);
            canvas.DrawRect(box, over);
        }

        // 起點可封閉時（接著畫、≥2 點）給一個提示圈
        if (pen.IsAppendable && pen.Count >= 2)
        {
            var p0 = pen.Anchors[0].Point;
            canvas.DrawCircle(p0, hs * 2f, handleLine);
        }
    }

    public void Dispose()
    {
    }
}
