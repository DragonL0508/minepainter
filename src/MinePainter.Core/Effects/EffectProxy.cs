using MinePainter.Core.Compositing;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 正式結果還沒跟上之前先頂著的樣子：只有看得到、又還不對的那一塊，解析度夠螢幕看就好。
/// 見 <see cref="LayerEffectRenderer.RenderProxy"/>。換掉就收回，不必等畫面那邊用完 —— 它佔著自己那幾格的引用。
/// </summary>
/// <param name="Surface">算好的像素；座標是圖層座標縮小 2^<paramref name="Level"/> 倍。</param>
/// <param name="Window">這一塊（圖層座標）由它說了算：裡面沒有格子就是透明，外面照舊。</param>
/// <param name="Stack">照哪一份堆疊算的。</param>
/// <param name="Edits">照哪一刻的像素算的（<see cref="LayerEffectCache.Mark"/>）。</param>
public sealed record EffectProxy(
    TileSurface Surface, int Level, SKRectI Window, IReadOnlyList<LayerEffect> Stack, int Edits)
{
    /// <summary>來源是幾點讀的（Environment.TickCount64）。</summary>
    internal long TakenAt { get; } = Environment.TickCount64;

    /// <summary>群組才有：這一張的來源。拖滑桿時組裡沒有變，下一張接著用。</summary>
    internal GroupSource? Source { get; init; }
}

/// <summary>
/// 整組疊起來、縮小 2^<paramref name="Level"/> 倍之後的像素。<paramref name="Rect"/>（縮小後的座標）的四邊
/// 對齊到格線，再縮一階也除得盡。
/// </summary>
internal sealed record GroupSource(uint[] Pixels, SKRectI Rect, int Level)
{
    /// <summary>讀其中一塊。一定是新的一份：效果堆疊會把拿到的還給 <see cref="ScratchArrays"/>。</summary>
    public uint[] Read(SKRectI part)
    {
        var pixels = ScratchArrays.Rent<uint>(part.Width * part.Height);
        Parallel.For(0, part.Height, BackgroundCores.Options(), y => Pixels
            .AsSpan((part.Top + y - Rect.Top) * Rect.Width + part.Left - Rect.Left, part.Width)
            .CopyTo(pixels.AsSpan(y * part.Width)));
        return pixels;
    }

    /// <summary>再縮小到第 <paramref name="level"/> 階。</summary>
    public GroupSource Shrink(int level)
    {
        if (level == Level) return this;
        var rect = TileMip.Shrink(Rect, level - Level);
        var pixels = ScratchArrays.Rent<uint>(rect.Width * rect.Height);
        TileMip.Shrink(Pixels, Rect.Width, level - Level, pixels);
        return new GroupSource(pixels, rect, level);
    }
}
