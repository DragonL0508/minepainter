using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 換過堆疊、正式結果還沒算好之前先頂著的樣子：只有看得到的那一塊，解析度就是螢幕上看得出來的那一階。
/// 見 <see cref="LayerEffectRenderer.RenderProxy"/>。換掉就收回，不必等畫面那邊用完 —— 它佔著自己那幾格的引用。
/// </summary>
/// <param name="Surface">算好的像素；座標是圖層座標縮小 2^<paramref name="Level"/> 倍。</param>
/// <param name="Window">這一塊（圖層座標）由它說了算：裡面沒有格子就是透明，外面照舊。</param>
/// <param name="Stack">照哪一份堆疊算的。</param>
/// <param name="Edits">照哪一刻的像素算的（<see cref="LayerEffectCache.Edits"/>）。</param>
public sealed record EffectProxy(
    TileSurface Surface, int Level, SKRectI Window, IReadOnlyList<LayerEffect> Stack, int Edits);
