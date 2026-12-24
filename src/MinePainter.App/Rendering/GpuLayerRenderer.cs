using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 直接在 GPU 上把圖層樹畫出來（不經過 CPU 合成器）。
///
/// **現有路徑**：合成器 worker 在 CPU 把所有圖層混成一張張 tile、效果堆疊也在 CPU 逐像素算，
/// 算完才上傳成貼圖給 GPU 貼上去。GPU 幾乎閒著（實測一幀 0.6 ms），CPU 那邊一次上百毫秒 ——
/// 「手勢中畫面跟不上」的根就在這裡。
///
/// **這條路徑**：每幀直接走圖層樹，把每層的 tile 當貼圖畫上去，混合／不透明度交給 GPU。
/// 效果堆疊仍舊由 CPU 算（DisplaySurface）—— 畫面看到的與匯出得到的因此是同一份；
/// 只有剛改過、那份還沒跟上時先看預覽（見 ShootPixels）。
/// CPU 合成器仍然是匯出與離線路徑的唯一真相，也是這條路出錯時的退路。
///
/// **一律啟用**，什麼文件都畫得出來；只有畫到一半出錯，那一幀才整份改畫合成器的 tile。
///
/// 一幀怎麼排見 Frame，鎖內記下什麼見 Scene，貼圖怎麼來見 Blocks 與 Overlays、留多久見 Cache；
/// 這個檔只管照記下來的樹畫。
/// </summary>
public sealed unsafe partial class GpuLayerRenderer : IDisposable
{
    private readonly RotatedTextCache _rotatedText = new();

    /// <summary>這一幀的 GPU context；null＝沒有（軟體渲染、測試），離屏與貼圖都改放在一般記憶體。</summary>
    private GRContext? _gpuContext;

    private long _frame; // 畫過幾次內容；閒置的快取靠它判斷多久沒用

    /// <summary>
    /// 把圖層樹直接畫到 canvas 上（文件座標），不經過畫面快取、不分幾幀補 —— 測試與基準對照用，上屏走
    /// <see cref="DrawFrame"/>。回傳 false＝畫到一半出錯。必須在 Document.SyncRoot 內呼叫。
    /// </summary>
    /// <param name="viewScale">文件像素→螢幕像素的實際比例（含顯示器 DPI 縮放），用來選 LOD 階。</param>
    public bool TryDraw(SKCanvas canvas, EditorSession session, SKRectI visibleDoc,
        double viewScale = 1.0, GRContext? gpuContext = null)
    {
        SetGpuContext(gpuContext);
        ResetCounters();
        _frame++;
        try
        {
            var scene = Shoot(session, visibleDoc, viewScale, canvas.TotalMatrix, canvas.DeviceClipBounds, long.MaxValue);
            BuildJobs();
            if (!DrawContent(canvas, scene)) return false;
            SweepCaches();
            return true;
        }
        catch (Exception ex)
        {
            Fail(ex);
            return false;
        }
        finally
        {
            EndScene();
        }
    }

    private void ResetCounters()
    {
        LastTiles = LastLodTiles = LastUploads = LastMipBuilds = LastLodBuilds = 0;
        LastLockMs = LastLockWaitMs = 0;
    }

    private void Fail(Exception ex)
    {
        LastError = ex.ToString();
        DrawFailed?.Invoke(ex);
    }

    /// <summary>GPU 路徑上一次炸掉的例外（診斷用；null＝沒炸過）。</summary>
    public string? LastError { get; private set; }

    /// <summary>GPU 路徑炸掉時發出（App 記 error.log）。render thread 上發出。</summary>
    public static event Action<Exception>? DrawFailed;

    // ---- 以下在鎖外：只看 Scene，不碰文件 ----

    private bool DrawContent(SKCanvas canvas, Scene scene)
    {
        if (scene.NeedsPsdComposite) return TryDrawPsdComposite(canvas, scene.Root);
        DrawGroup(canvas, scene.Root);
        return true;
    }

    private void DrawGroup(SKCanvas canvas, SceneGroup group)
    {
        if (group.Children.Exists(child => child is SceneAdjustment)) DrawAdjustedGroup(canvas, group);
        else foreach (var child in group.Children) DrawNode(canvas, child);
    }

    private void DrawNode(SKCanvas canvas, SceneNode node)
    {
        if (node is SceneLayer layer) DrawLayer(canvas, layer);
        else if (node is SceneGroup group) DrawNestedGroup(canvas, group);
    }

    private void DrawNestedGroup(SKCanvas canvas, SceneGroup group)
    {
        if (group.Moving is { } moving)
        {
            using var whole = LayerPaint(group);
            canvas.SaveLayer(whole);
            DrawPlaced(canvas, moving);
            canvas.Restore();
            return;
        }
        if (group is { Rendered: { } rendered, Proxy: null, Strokes.Count: 0 })
        {
            DrawSurface(canvas, rendered, group.Opacity, group.BlendMode);
            return;
        }

        var isolate = group.Rendered != null || group.Proxy != null || !group.IsPassThrough || group.Opacity < 1f ||
                      group.BlendMode != BlendMode.Normal;
        if (isolate)
        {
            using var paint = LayerPaint(group);
            canvas.SaveLayer(paint);
        }
        if (group.Rendered is { } behind) DrawSurface(canvas, behind);
        else if (group.Strokes.Count == 0) DrawGroup(canvas, group); // 有筆跡的話，子層是留給筆跡底下的
        DrawGroupPreview(canvas, group);
        if (group.Strokes.Count > 0)
        {
            DrawTouched(canvas, group.Strokes, SKBlendMode.DstOut);
            canvas.SaveLayer();
            DrawGroup(canvas, group);
            KeepTouched(canvas, group.Strokes);
            canvas.Restore();
        }
        if (isolate) canvas.Restore();
    }

    /// <summary>預覽蓋得到的地方整塊換成預覽。canvas 這一層上只有這個群組。</summary>
    private void DrawGroupPreview(SKCanvas canvas, SceneGroup group)
    {
        if (group.Proxy is not { } proxy) return;
        using var clear = new SKPaint { BlendMode = SKBlendMode.Clear };
        canvas.DrawRect(group.Window, clear);
        DrawSurface(canvas, proxy, within: group.Window);
    }

    /// <summary>筆跡蓋到就算，不管多淡。</summary>
    private static readonly SKColorFilter Touched = SKColorFilter.CreateColorMatrix(
        [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 255, 0]);

    /// <summary>
    /// 筆跡蓋到的每一點都當成滿的：筆尖再淡的邊也要整個換成子層的樣子，照覆蓋度混的話新舊會疊成兩份。
    /// </summary>
    private static void DrawTouched(SKCanvas canvas, List<(SKImage Image, SKRectI At)> strokes, SKBlendMode blend)
    {
        using var paint = new SKPaint { Color = SKColors.White, ColorFilter = Touched, BlendMode = blend };
        foreach (var (image, at) in strokes) canvas.DrawImage(image, at.Left, at.Top, paint);
    }

    /// <summary>canvas 這一層只留筆跡蓋到的地方。</summary>
    private static void KeepTouched(SKCanvas canvas, List<(SKImage Image, SKRectI At)> strokes)
    {
        using var keep = new SKPaint { BlendMode = SKBlendMode.DstIn };
        canvas.SaveLayer(keep);
        DrawTouched(canvas, strokes, SKBlendMode.SrcOver);
        canvas.Restore();
    }

    /// <param name="plain">畫成「不透明度 1、一般混合」的隔離內容（自訂混合模式的來源；疊上去的那一步另外做）。</param>
    private void DrawLayer(SKCanvas canvas, SceneLayer layer, bool plain = false)
    {
        // 橡皮擦的 DstOut 一定要在隔離層裡擦，否則會擦穿到下方圖層
        var isolate = (!plain && (layer.Opacity < 1f || layer.BlendMode != BlendMode.Normal)) ||
                      layer.Stroke is { IsEraser: true };
        if (isolate)
        {
            using var paint = plain ? new SKPaint() : LayerPaint(layer);
            canvas.SaveLayer(paint);
        }

        var preview = layer.Filter != null || layer.Proxy != null;
        if (preview) DrawPreview(canvas, layer);
        else
        {
            DrawPixels(canvas, layer);
            DrawLanded(canvas, layer, Missing.Pixels);
        }
        foreach (var image in layer.Images) DrawPlaced(canvas, image);
        if (!preview) DrawElements(canvas, layer);

        if (isolate) canvas.Restore();
    }

    /// <summary>剛改過、正式結果還沒跟上：代理蓋得到的地方看代理，其餘照舊。</summary>
    private void DrawPreview(SKCanvas canvas, SceneLayer layer)
    {
        canvas.Save();
        if (layer.Proxy != null) canvas.ClipRect(layer.Window, SKClipOperation.Difference);
        DrawPixelsAndElements(canvas, layer);
        DrawLanded(canvas, layer, Missing.Pixels);
        canvas.Restore();
        if (layer.Proxy is not { } proxy) return;
        DrawSurface(canvas, proxy, within: layer.Window);
        canvas.Save();
        canvas.ClipRect(layer.Window);
        DrawLanded(canvas, layer, Missing.Proxy);
        canvas.Restore();
    }

    /// <summary>效果吃的是「像素＋物件」，所以兩樣一起過濾鏡，而且要在不透明度與混合模式的隔離層裡面做。</summary>
    private void DrawPixelsAndElements(SKCanvas canvas, SceneLayer layer)
    {
        using var paint = layer.Filter == null ? null : new SKPaint { ColorFilter = layer.Filter };
        if (paint != null) canvas.SaveLayer(paint);
        DrawPixels(canvas, layer);
        DrawElements(canvas, layer);
        if (paint != null) canvas.Restore();
    }

    private void DrawPixels(SKCanvas canvas, SceneLayer layer)
    {
        if (layer.Pixels is { } pixels) DrawSurface(canvas, pixels);
        if (layer.Moving is { } moving) DrawPlaced(canvas, moving);
    }

    /// <summary>落地殘影與筆劃：只疊在 <paramref name="where"/> 那一份上，而且是那一份裡還沒有的。</summary>
    private void DrawLanded(SKCanvas canvas, SceneLayer layer, Missing where)
    {
        if (layer.Cover is { } cover && (layer.CoverOn & where) != 0) DrawPlaced(canvas, cover);
        if (layer.Stroke is { } stroke && (layer.StrokeOn & where) != 0) DrawStroke(canvas, stroke);
    }

    private void DrawElements(SKCanvas canvas, SceneLayer layer)
    {
        foreach (var element in layer.Elements)
        {
            // 變形手勢進行中：文字物件每幀都被換成新角度的實例（TransformSession.UpdateElements），
            // 每幀因此都要重排版、重描邊、重模糊一次 —— 走快照那條路（見 RotatedTextCache）。
            if (layer.IsTransforming && element is TextElement text && _rotatedText.TryDraw(canvas, text)) continue;
            element.Render(canvas);
        }
    }

    private static void DrawStroke(SKCanvas canvas, SceneStroke stroke)
    {
        using var paint = new SKPaint { Color = stroke.Ink.Color, BlendMode = stroke.Ink.Blend, ColorFilter = stroke.Colors };
        foreach (var (image, at) in stroke.Tiles) canvas.DrawImage(image, at.Left, at.Top, paint);
    }

    private static SKPaint LayerPaint(SceneNode node) => new()
    {
        Color = new SKColor(255, 255, 255, (byte)(node.Opacity * 255)),
        BlendMode = node.BlendMode.ToSkia(),
    };
}
