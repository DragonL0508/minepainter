using MinePainter.App.Services;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 選取在畫面上的樣子：螞蟻線、選取類工具下的淡藍底、形狀預覽的裁切。render thread 專用，不取 SyncRoot。
///
/// 邊線先以螢幕解析度算成一張 8-bit 影像（<see cref="SelectionRaster"/>，成本只跟視窗大小有關），
/// 視埠或選取變了才重算；「會動」只是把條紋的相位往前推，每一幀就是貼一張圖（有往「/」走的邊就兩張）。
/// </summary>
public sealed class SelectionOverlay
{
    /// <summary>一截黑、一截白各幾個螢幕像素。</summary>
    public const int Dash = 6;

    // 選取類工具下把選取區填淡藍，讓「正在動框」和「正在動像素」一眼可辨（借鏡 Pinta）
    private static readonly SKColor FillColor = new(0xB3, 0xCC, 0xE6, 0x33);

    private static readonly SKBitmap Stripes = CreateStripes();

    /// <summary>影像是照什麼算出來的；一樣就不必重算。</summary>
    private readonly record struct Input(SelectionMask Mask, SKMatrix ToDevice, SKRectI Device, int Thickness, SKRect? Clip,
        bool Filled);

    private Input? _input;
    private SKImage? _edge, _slash, _inside;

    /// <summary>影像重算過幾次（測試用：畫面沒變就不該增加）。</summary>
    internal int Builds { get; private set; }

    /// <param name="canvas">已經套好視埠變換，座標是 doc 座標。</param>
    /// <param name="session">浮動內容、手勢預覽、選取都從這裡讀。</param>
    /// <param name="view">看得到的範圍（doc 座標）。</param>
    /// <param name="screenPx">螢幕 1px 對應的 doc 長度。</param>
    /// <param name="phase">條紋往前推了多少（doc 長度）。</param>
    /// <param name="highlight">選取區要不要填淡藍；拖著浮動內容時一律不填。</param>
    public void Draw(SKCanvas canvas, EditorSession session, SKRect view, float screenPx, float phase, bool highlight)
    {
        var toView = canvas.TotalMatrix;
        var toDevice = toView;
        SelectionMask? mask;
        SKRect? clip = null;
        if (session.Floating is { } floating) // 框跟著內容一起走
        {
            mask = floating.SourceSelection;
            toDevice = toView.PreConcat(floating.TransformMatrix);
            highlight = false;
        }
        else if (session.SelectionPreview is { } preview) // 放開之後畫布外的會裁掉，拖曳中就照那個樣子畫
        {
            mask = preview.Source;
            toDevice = toView.PreConcat(preview.Matrix);
            clip = toView.MapRect(session.Document.Bounds);
            view = SKRect.Intersect(view, session.Document.Bounds);
        }
        else
        {
            mask = session.Selection; // 要在預覽之後讀：放開的那一刻是先換選取、才收預覽
        }

        var device = mask == null
            ? SKRectI.Empty
            : SKRectI.Intersect(PixelsOf(toView, view), PixelsOf(toDevice, mask.Bounds));
        if (mask == null || device.Width <= 0 || device.Height <= 0)
        {
            Clear();
            return;
        }
        // 條紋往哪邊斜是一格一格決定的：格子釘在螢幕上，選取的範圍變了一點，別處的條紋才不會跟著跳
        const int cell = SelectionRaster.Cell;
        device = new SKRectI(device.Left & -cell, device.Top & -cell, (device.Right + cell - 1) & -cell,
            (device.Bottom + cell - 1) & -cell);

        var dpi = toView.ScaleX * screenPx;
        // 線寬取整數個實際像素；多加的 0.01 是讓 150% 顯示比例不會因為浮點誤差在 1 和 2 之間跳
        var input = new Input(mask, toDevice, device, Math.Max(1, (int)(dpi + 0.51f)), clip, highlight);
        if (_input != input)
        {
            Clear();
            _input = input; // 先記：算壞了就等視埠或選取變了再試，不要每一幀都炸一次
            Rebuild(input);
        }
        if (_edge == null) return;

        canvas.Save();
        canvas.SetMatrix(SKMatrix.CreateTranslation(device.Left, device.Top));
        if (_inside != null)
        {
            using var fill = new SKPaint { Color = FillColor };
            canvas.DrawImage(_inside, 0, 0, fill);
        }
        DrawAnts(_edge, 1);
        if (_slash != null) DrawAnts(_slash, -1);
        canvas.Restore();

        void DrawAnts(SKImage line, int down)
        {
            // 條紋釘在螢幕上，不跟著影像的左上角跑；往「/」走的線跟條紋平行，上下翻過來才會一段黑一段白
            using var stripes = SKShader.CreateBitmap(Stripes, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat,
                SKMatrix.CreateScaleTranslation(dpi, down * dpi, phase / screenPx * dpi - device.Left, -device.Top));
            using var ants = new SKPaint { Shader = stripes };
            canvas.DrawImage(line, 0, 0, ants);
        }
    }

    /// <summary>畫 <paramref name="content"/>，只留在選取範圍內；柔邊的地方照覆蓋度變淡，跟落筆之後同一個樣子。</summary>
    public static void DrawInside(SKCanvas canvas, SelectionMask mask, SKRect view, Action<SKCanvas> content)
    {
        var toDevice = canvas.TotalMatrix;
        // 用有格子的範圍而不是 Bounds：柔邊最外圈的覆蓋度不到一半，不在 Bounds 裡
        var device = SKRectI.Intersect(PixelsOf(toDevice, view), PixelsOf(toDevice, mask.Mask.TileExtent));
        if (device.Width <= 0 || device.Height <= 0) return;

        using var coverage = NewBitmap(device);
        SelectionRaster.Coverage(mask, toDevice, device, coverage.GetPixels());
        using var image = ToImage(coverage);

        // 先鋪覆蓋度，內容再以 SrcIn 疊上去；反過來拿覆蓋度去擦（DstIn），影像以外的地方擦不到
        using var within = new SKPaint { BlendMode = SKBlendMode.SrcIn };
        canvas.SaveLayer();
        canvas.Save();
        canvas.SetMatrix(SKMatrix.CreateTranslation(device.Left, device.Top));
        canvas.DrawImage(image, 0, 0);
        canvas.Restore();
        canvas.SaveLayer(within);
        content(canvas);
        canvas.Restore();
        canvas.Restore();
    }

    private void Rebuild(Input input)
    {
        Builds++;
        try
        {
            using var edge = NewBitmap(input.Device);
            using var slash = NewBitmap(input.Device);
            using var inside = input.Filled ? NewBitmap(input.Device) : null;
            var slanted = SelectionRaster.Edges(input.Mask, input.ToDevice, input.Device, input.Thickness, input.Clip,
                edge.GetPixels(), slash.GetPixels(), inside?.GetPixels() ?? IntPtr.Zero);
            _edge = ToImage(edge);
            if (slanted) _slash = ToImage(slash);
            if (inside != null) _inside = ToImage(inside);
        }
        catch (Exception ex)
        {
            // render thread 上炸掉，Avalonia 會整個停止重繪（畫面凍住、沒有任何錯誤）；少一條線總比凍住好
            CrashLog.Write("選取", ex);
        }
    }

    private void Clear()
    {
        _input = null;
        _edge?.Dispose();
        _slash?.Dispose();
        _inside?.Dispose();
        _edge = _slash = _inside = null;
    }

    /// <summary>一塊範圍蓋到的裝置像素（沾到就算）。</summary>
    private static SKRectI PixelsOf(SKMatrix toDevice, SKRect rect) => SKRectI.Ceiling(toDevice.MapRect(rect), outwards: true);

    private static SKBitmap NewBitmap(SKRectI device) =>
        new(new SKImageInfo(device.Width, device.Height, SKColorType.Alpha8, SKAlphaType.Premul));

    private static SKImage ToImage(SKBitmap bitmap)
    {
        bitmap.SetImmutable(); // 不可變的點陣圖，影像直接共用那塊記憶體、不再複製一份
        return SKImage.FromBitmap(bitmap);
    }

    private static SKBitmap CreateStripes()
    {
        const int period = Dash * 2;
        var bitmap = new SKBitmap(new SKImageInfo(period, period, SKColorType.Bgra8888, SKAlphaType.Opaque));
        for (var y = 0; y < period; y++)
        for (var x = 0; x < period; x++)
            bitmap.SetPixel(x, y, (x + y) % period < Dash ? SKColors.Black : SKColors.White);
        bitmap.SetImmutable();
        return bitmap;
    }
}
