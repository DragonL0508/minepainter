using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Tests;

/// <summary>測試多半只關心「複製到什麼」：拍快照、畫成影像兩步併成一步。</summary>
internal static class CopyTestExtensions
{
    public static SKImage? CopyToImage(this EditorSession session) => session.CopyToImage(out _);

    public static SKImage? CopyToImage(this EditorSession session, out SKPointI origin)
    {
        using var snapshot = CopySnapshot.OfActiveLayer(session);
        origin = snapshot?.Origin ?? default;
        using var pixels = snapshot?.Render();
        return pixels == null ? null : SKImage.FromBitmap(pixels);
    }
}
