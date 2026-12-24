using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 有效果的群組裡有東西在搬。整組重算追不上手，只看子層的話，整組的外框、陰影一拖就不見、放開才回來。
/// 整組一起搬的，算好的那份平移過去就還是對的（<see cref="LayerEffectCache.Shift"/>）；
/// 只搬其中一部分的，邊搬邊看預覽（<see cref="LayerEffectCache.IsFollowed"/>）。
/// </summary>
internal static class GroupMotion
{
    /// <summary>
    /// 把 <paramref name="moved"/>（圖層，與遮色片跟著走的節點）一起平移 <paramref name="by"/>，搬與標髒都在
    /// <paramref name="move"/> 裡做。全程一把鎖：分幾次的話，中間那一幀會看到有的層先走了一步。
    /// </summary>
    internal static void Together(Document doc, IReadOnlyCollection<LayerNode> moved, SKPointI by, Action move)
    {
        lock (doc.SyncRoot)
        {
            var whole = Whole(moved);
            move();
            foreach (var group in whole) group.FxCache.ShiftBy(by);
            Follow(doc, moved, whole);
        }
    }

    /// <summary><paramref name="moved"/> 剛動過、也標好髒了：包著它們的群組改看預覽。在 Document.SyncRoot 內呼叫。</summary>
    /// <param name="right">已經是對的那幾組，不必。</param>
    internal static void Follow(Document doc, IEnumerable<LayerNode> moved, IEnumerable<GroupLayer>? right = null)
    {
        var around = Around(moved);
        var late = around.Except(right ?? []).Where(group => group.FxCache.IsBehind).ToList();
        // 一層包一層都有效果的不行：外面的要等裡面的算好才有來源，預覽永遠慢一步
        foreach (var group in late) group.FxCache.IsFollowed = around.Count == 1;
        if (late.Count > 0) doc.NotifyEffectsStale();
    }

    /// <summary>
    /// 包著 <paramref name="moved"/>、看得到的內容又全在裡面的群組，而且算好的那份現在就是對的、搬到哪裡都一樣。
    /// 在 Document.SyncRoot 內呼叫。
    /// </summary>
    internal static List<GroupLayer> Whole(IReadOnlyCollection<LayerNode> moved)
    {
        var set = moved.ToHashSet();
        return [.. Around(moved).Where(group =>
            group.FxCache is { IsRight: true, LastClipped: false } cache &&
            cache.Stack.All(e => e.Mask == null && e.Effect.IsPositionIndependent) &&
            Document.WithDescendants(group.Children).All(node => set.Contains(node) || !node.IsVisible ||
                (node.Mask == null && (node is not RasterLayer || node.ContentBounds.IsEmpty))))];
    }

    /// <summary>在有效果的群組裡（不限層數）。</summary>
    internal static bool IsInside(LayerNode node) => Around([node]).Count > 0;

    /// <summary>包著這些節點、自己有效果的群組。</summary>
    private static HashSet<GroupLayer> Around(IEnumerable<LayerNode> nodes)
    {
        var groups = new HashSet<GroupLayer>();
        foreach (var node in nodes)
            for (var group = node.Parent; group != null; group = group.Parent)
                if (group.HasActiveEffects) groups.Add(group);
        return groups;
    }
}
