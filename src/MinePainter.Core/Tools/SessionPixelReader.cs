using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>滴管用的畫面像素讀取；不擁有編輯狀態。</summary>
internal static class SessionPixelReader
{
    /// <summary>
    /// 取畫面上該點的顏色（滴管用）。
    ///
    /// 合成快取在覆疊路徑下不含浮動內容（那是 render thread 才疊上去的），
    /// 所以要自己把浮動內容那一層補回來 —— 否則滴管會滴到浮動內容「底下」的顏色。
    /// </summary>
    public static unsafe SKColor SampleComposite(EditorSession session, int x, int y)
    {
        var below = session.Compositor.SamplePixel(x, y);
        if (session.FloatingOverlay is not { } floating) return below;

        var rect = floating.TargetRect;
        var px = x + 0.5f;
        var py = y + 0.5f;
        if (rect.Width <= 0 || rect.Height <= 0 || !rect.Contains(px, py)) return below;

        // 目前位置 → 提起時的影像座標（縮放中也對得上）
        var sx = (int)((px - rect.Left) / rect.Width * floating.SourceBounds.Width);
        var sy = (int)((py - rect.Top) / rect.Height * floating.SourceBounds.Height);
        sx = Math.Clamp(sx, 0, floating.Pixels.Width - 1);
        sy = Math.Clamp(sy, 0, floating.Pixels.Height - 1);

        var info = new SKImageInfo(1, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        Span<byte> pixel = stackalloc byte[4];
        fixed (byte* ptr = pixel)
        {
            if (!floating.Pixels.ReadPixels(info, (IntPtr)ptr, 4, sx, sy)) return below;
        }

        var top = new SKColor(pixel[2], pixel[1], pixel[0], pixel[3]);
        if (top.Alpha == 0) return below;
        if (top.Alpha == 255) return top;

        // SrcOver（滴管只在乎 RGB，取回不透明色）
        var a = top.Alpha / 255f;
        return new SKColor(
            (byte)(top.Red * a + below.Red * (1 - a)),
            (byte)(top.Green * a + below.Green * (1 - a)),
            (byte)(top.Blue * a + below.Blue * (1 - a)),
            Math.Max(top.Alpha, below.Alpha));
    }

}
