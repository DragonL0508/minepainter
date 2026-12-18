using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Tools;

/// <summary>
/// 開變形時交給 <see cref="TransformSession.Resume"/> 的「續接資料」：各層的原始高清像素
/// ＋累積映射＋目前的框。內容由各圖層的 <see cref="LayerPixelSource"/> 組出來
/// （見 <see cref="EditorSession.BuildResumeFromLayers"/>），像素的擁有權一直在圖層那邊，
/// 本物件只是借過來用。</summary>
public sealed class TransformResume
{
    internal LayerNode Target { get; }
    /// <summary>PreMatrix＝這一層「原始像素 → 目前樣子」的映射（doc 座標，已含圖層之後的平移）。逐層各一份。</summary>
    internal (RasterLayer Layer, LayerPixelSource Source, SKMatrix PreMatrix)[] Items { get; }

    /// <summary>
    /// 每一層的 PreMatrix 都相同（同一次變形留下的）：有共同的原始框，「重設」可以把前段整個丟掉。
    /// false＝各層各自變形／搬動過才編成群組，丟掉前段會讓它們全部疊回各自的原位。
    /// </summary>
    internal bool SamePre { get; }
    internal SKRect TargetRect { get; }
    internal float RotationDeg { get; }
    internal SKSize OriginalSize { get; }

    internal TransformResume(LayerNode target,
        (RasterLayer Layer, LayerPixelSource Source, SKMatrix PreMatrix)[] items,
        bool samePre, SKRect targetRect, float rotationDeg, SKSize originalSize)
    {
        Target = target;
        Items = items;
        SamePre = samePre;
        TargetRect = targetRect;
        RotationDeg = rotationDeg;
        OriginalSize = originalSize;
    }
}
