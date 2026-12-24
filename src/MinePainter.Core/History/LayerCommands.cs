using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.History;

/// <summary>
/// 圖層樹操作：執行 + 產生對應 undo entry 一次完成。
/// 所有方法都在 UI thread 呼叫；內部自行取 Document.SyncRoot。
/// </summary>
public static partial class LayerCommands
{
    public static void InsertLayer(Document doc, HistoryManager history,
        GroupLayer parent, int index, LayerNode layer, string label = "新增圖層")
    {
        lock (doc.SyncRoot)
        {
            parent.Insert(index, layer);
        }

        history.Push(new ActionHistoryEntry(label, doc.Bounds,
            undo: d =>
            {
                if (ReferenceEquals(d.ActiveLayer, layer)) d.ActiveLayer = parent;
                parent.Remove(layer);
            },
            redo: _ => parent.Insert(Math.Min(index, parent.Children.Count), layer),
            memoryCost: undone => undone ? ContentDraft.CostOf(layer) : 0,
            onDispose: undone =>
            {
                if (undone && layer.Document == null) DisposeSubtree(layer);
            }));
    }

    public static void RemoveLayer(Document doc, HistoryManager history, LayerNode layer) =>
        history.Push(RemoveEntry(doc, layer, "刪除圖層"));

    /// <summary>執行「移除節點」並回傳對應的 undo 步驟（多選刪除、向下合併把它綑進自己那一步用）。</summary>
    /// <param name="next">移除的剛好是作用中圖層時，換誰當作用中圖層。</param>
    private static IHistoryEntry RemoveEntry(Document doc, LayerNode layer, string label, LayerNode? next = null)
    {
        var parent = layer.Parent
            ?? throw new InvalidOperationException("節點沒有父群組，無法移除。");
        int index;

        lock (doc.SyncRoot)
        {
            index = parent.IndexOf(layer);
            if (ReferenceEquals(doc.ActiveLayer, layer)) doc.ActiveLayer = next;
            parent.RemoveAt(index);
        }

        return new ActionHistoryEntry(label, doc.Bounds,
            undo: _ => parent.Insert(Math.Min(index, parent.Children.Count), layer),
            redo: d =>
            {
                if (ReferenceEquals(d.ActiveLayer, layer)) d.ActiveLayer = next;
                parent.Remove(layer);
            },
            memoryCost: undone => undone ? 0 : ContentDraft.CostOf(layer),
            onDispose: undone =>
            {
                if (!undone && layer.Document == null) DisposeSubtree(layer);
            });
    }

    /// <summary>在樹中搬移節點（同層排序或跨群組）。</summary>
    public static void MoveNode(Document doc, HistoryManager history,
        LayerNode node, GroupLayer newParent, int newIndex, string label = "移動圖層") =>
        history.Push(MoveEntry(doc, node, newParent, newIndex, label));

    /// <summary>執行「搬移節點」並回傳對應的 undo 步驟；索引在執行當下取，綑成一步時反向 undo 才對得上。</summary>
    private static IHistoryEntry MoveEntry(Document doc, LayerNode node, GroupLayer newParent, int newIndex, string label)
    {
        var oldParent = node.Parent
            ?? throw new InvalidOperationException("節點沒有父群組。");
        int oldIndex;

        lock (doc.SyncRoot)
        {
            oldIndex = oldParent.IndexOf(node);
            oldParent.RemoveAt(oldIndex);
            newIndex = Math.Min(newIndex, newParent.Children.Count);
            newParent.Insert(newIndex, node);
        }

        return new ActionHistoryEntry(label, doc.Bounds,
            undo: _ =>
            {
                newParent.Remove(node);
                oldParent.Insert(Math.Min(oldIndex, oldParent.Children.Count), node);
            },
            redo: _ =>
            {
                oldParent.Remove(node);
                newParent.Insert(Math.Min(newIndex, newParent.Children.Count), node);
            });
    }

    // ---- 多選（圖層面板一次選了好幾層） ----

    /// <summary>
    /// 把多選整理成可以操作的清單：去掉沒有父節點的（根）、去掉「祖先也在選取裡」的
    /// （搬群組就等於搬了它的子層，再搬一次子層會把它從群組裡抽出來），並照樹的順序排好
    /// （由下到上、深度優先＝面板由下往上看的順序）。多選的每個操作都先經過這裡。
    /// </summary>
    public static List<LayerNode> NormalizeSelection(Document doc, IEnumerable<LayerNode> selection)
    {
        var picked = new HashSet<LayerNode>(selection.Where(n => n.Parent != null && n.Document == doc));
        var ordered = new List<LayerNode>();
        lock (doc.SyncRoot)
        {
            void Walk(GroupLayer group, bool ancestorPicked)
            {
                foreach (var child in group.Children)
                {
                    var isPicked = picked.Contains(child) && !ancestorPicked;
                    if (isPicked) ordered.Add(child);
                    if (child is GroupLayer g) Walk(g, ancestorPicked || isPicked);
                }
            }
            Walk(doc.Root, false);
        }
        return ordered;
    }

    /// <summary>
    /// 把多個節點包進同一個新群組（一步 undo）。群組落在「最上面那個選取節點」的位置
    /// （Photoshop 也是這樣），選取節點照原本的上下順序進群組；只選一個時等同
    /// <see cref="WrapInGroup"/>。沒有可包的節點回 null。
    /// </summary>
    public static GroupLayer? GroupNodes(Document doc, HistoryManager history, IEnumerable<LayerNode> selection)
    {
        var nodes = NormalizeSelection(doc, selection);
        if (nodes.Count == 0) return null;
        if (nodes.Count == 1) return WrapInGroup(doc, history, nodes[0]);

        var top = nodes[^1];
        var parent = top.Parent!;
        var group = new GroupLayer { Name = "群組" };
        int index;
        lock (doc.SyncRoot)
        {
            index = parent.IndexOf(top) + 1;
            parent.Insert(index, group);
        }

        var entries = new List<IHistoryEntry>
        {
            new ActionHistoryEntry("群組化", doc.Bounds,
                undo: d =>
                {
                    if (ReferenceEquals(d.ActiveLayer, group)) d.ActiveLayer = top;
                    parent.Remove(group);
                },
                redo: _ => parent.Insert(Math.Min(index, parent.Children.Count), group),
                onDispose: undone =>
                {
                    if (undone && group.Document == null && group.Children.Count == 0) group.Dispose();
                }),
        };
        foreach (var node in nodes) // 由下到上依序疊進群組，相對順序不變
            entries.Add(MoveEntry(doc, node, group, group.Children.Count, "群組化"));

        history.Push(new CompositeHistoryEntry("群組化", entries.ToArray()));
        return group;
    }

    /// <summary>
    /// 把多個節點一起搬到 <paramref name="newParent"/> 的 <paramref name="newIndex"/>
    /// （語意與 <see cref="MoveNode"/> 相同：放在目前該位置那個節點的下面；超出範圍＝最上面），
    /// 相對順序不變，一步 undo。目標在任一選取節點裡面、或沒有東西要動時回 false。
    /// </summary>
    public static bool MoveNodes(Document doc, HistoryManager history, IEnumerable<LayerNode> selection,
        GroupLayer newParent, int newIndex, string label = "移動圖層")
    {
        var nodes = NormalizeSelection(doc, selection);
        if (nodes.Count == 0) return false;
        var picked = new HashSet<LayerNode>(nodes);
        for (var g = (GroupLayer?)newParent; g != null; g = g.Parent)
            if (picked.Contains(g)) return false; // 不能放進自己或子孫

        var entries = new List<IHistoryEntry>();
        lock (doc.SyncRoot)
        {
            // 參考點＝目標位置上第一個不在選取裡的節點；整批會依序排在它下面（沒有＝排到最上面）
            LayerNode? anchor = null;
            for (var i = Math.Max(0, newIndex); i < newParent.Children.Count; i++)
            {
                if (picked.Contains(newParent.Children[i])) continue;
                anchor = newParent.Children[i];
                break;
            }

            for (var i = nodes.Count - 1; i >= 0; i--) // 由上到下：每個都貼在前一個的下面
            {
                var node = nodes[i];
                var anchorIndex = anchor == null ? newParent.Children.Count : newParent.IndexOf(anchor);
                var current = ReferenceEquals(node.Parent, newParent) ? newParent.IndexOf(node) : -1;
                if (current >= 0 && current == anchorIndex - 1)
                {
                    anchor = node; // 已經在位子上
                    continue;
                }
                // 先拔再插：自己原本就在 anchor 下方時，拔掉後 anchor 會往下補一格
                var target = anchorIndex - (current >= 0 && current < anchorIndex ? 1 : 0);
                entries.Add(MoveEntry(doc, node, newParent, target, label));
                anchor = node;
            }
        }

        if (entries.Count == 0) return false;
        history.Push(entries.Count == 1 ? entries[0] : new CompositeHistoryEntry(label, entries.ToArray()));
        return true;
    }

    /// <summary>
    /// 多個節點各自在自己的群組裡上移／下移一格（direction：+1 上移、-1 下移），一步 undo。
    /// 已到頂／底、或那一格是另一個選取節點的就留在原位（整批像一塊一樣往那邊擠）。
    /// </summary>
    public static bool ShiftNodes(Document doc, HistoryManager history, IEnumerable<LayerNode> selection, int direction)
    {
        var nodes = NormalizeSelection(doc, selection);
        if (nodes.Count == 0) return false;
        var picked = new HashSet<LayerNode>(nodes);
        var label = direction > 0 ? "圖層上移" : "圖層下移";
        var entries = new List<IHistoryEntry>();
        lock (doc.SyncRoot)
        {
            // 上移先處理最上面的（讓出位子），下移先處理最下面的
            var order = direction > 0 ? nodes.AsEnumerable().Reverse() : nodes;
            foreach (var node in order)
            {
                var parent = node.Parent!;
                var index = parent.IndexOf(node);
                var target = index + direction;
                if (target < 0 || target >= parent.Children.Count) continue;
                if (picked.Contains(parent.Children[target])) continue;
                entries.Add(MoveEntry(doc, node, parent, target, label));
            }
        }
        if (entries.Count == 0) return false;
        history.Push(entries.Count == 1 ? entries[0] : new CompositeHistoryEntry(label, entries.ToArray()));
        return true;
    }

    /// <summary>刪掉多個節點（一步 undo）。回傳實際刪掉的數量。</summary>
    public static int RemoveNodes(Document doc, HistoryManager history, IEnumerable<LayerNode> selection)
    {
        var nodes = NormalizeSelection(doc, selection);
        if (nodes.Count == 0) return 0;
        var entries = new List<IHistoryEntry>();
        for (var i = nodes.Count - 1; i >= 0; i--) entries.Add(RemoveEntry(doc, nodes[i], "刪除圖層"));
        history.Push(entries.Count == 1 ? entries[0] : new CompositeHistoryEntry("刪除圖層", entries.ToArray()));
        return entries.Count;
    }

    /// <summary>把節點包進新群組（原位置替換）。</summary>
    public static GroupLayer WrapInGroup(Document doc, HistoryManager history, LayerNode node)
    {
        var parent = node.Parent
            ?? throw new InvalidOperationException("節點沒有父群組。");
        var group = new GroupLayer { Name = "群組" };
        int index;

        lock (doc.SyncRoot)
        {
            index = parent.IndexOf(node);
            parent.RemoveAt(index);
            parent.Insert(index, group);
            group.Add(node);
        }

        history.Push(new ActionHistoryEntry("群組化", doc.Bounds,
            undo: d =>
            {
                if (ReferenceEquals(d.ActiveLayer, group)) d.ActiveLayer = node;
                group.Remove(node);
                parent.Remove(group);
                parent.Insert(Math.Min(index, parent.Children.Count), node);
            },
            redo: _ =>
            {
                parent.Remove(node);
                parent.Insert(Math.Min(index, parent.Children.Count), group);
                group.Add(node);
            },
            onDispose: undone =>
            {
                if (undone && group.Document == null && group.Children.Count == 0) group.Dispose();
            }));
        return group;
    }

    public static void SetOpacity(Document doc, HistoryManager history, LayerNode node, float value)
    {
        var old = node.Opacity;
        if (Math.Abs(old - value) < 0.001f) return;

        lock (doc.SyncRoot)
        {
            node.Opacity = value;
        }
        node.InvalidateAppearance();

        history.Push(new ActionHistoryEntry("圖層不透明度", doc.Bounds,
            undo: _ => { node.Opacity = old; node.InvalidateAppearance(); },
            redo: _ => { node.Opacity = value; node.InvalidateAppearance(); }));
    }

    public static void SetVisible(Document doc, HistoryManager history, LayerNode node, bool value)
    {
        if (node.IsVisible == value) return;

        lock (doc.SyncRoot)
        {
            node.IsVisible = value;
        }
        node.InvalidateAppearance();

        history.Push(new ActionHistoryEntry(value ? "顯示圖層" : "隱藏圖層", doc.Bounds,
            undo: _ => { node.IsVisible = !value; node.InvalidateAppearance(); },
            redo: _ => { node.IsVisible = value; node.InvalidateAppearance(); }));
    }

    public static void SetBlendMode(Document doc, HistoryManager history, LayerNode node, BlendMode value)
    {
        var old = node.BlendMode;
        if (old == value) return;

        lock (doc.SyncRoot)
        {
            node.BlendMode = value;
        }
        node.InvalidateAppearance();

        history.Push(new ActionHistoryEntry("混合模式", doc.Bounds,
            undo: _ => { node.BlendMode = old; node.InvalidateAppearance(); },
            redo: _ => { node.BlendMode = value; node.InvalidateAppearance(); }));
    }

    /// <summary>換調整圖層參數（值已由 UI 即時套用時，用 pushOnly: true 只補 entry）。</summary>
    public static void SetAdjustment(Document doc, HistoryManager history,
        AdjustmentLayer layer, Adjustments.IAdjustment oldValue, Adjustments.IAdjustment newValue)
    {
        if (ReferenceEquals(oldValue, newValue)) return;

        if (!ReferenceEquals(layer.Adjustment, newValue))
        {
            lock (doc.SyncRoot)
            {
                layer.Adjustment = newValue;
            }
            layer.InvalidateAll();
        }

        history.Push(new ActionHistoryEntry($"調整：{newValue.DisplayName}", doc.Bounds,
            undo: _ => { layer.Adjustment = oldValue; layer.InvalidateAll(); },
            redo: _ => { layer.Adjustment = newValue; layer.InvalidateAll(); }));
    }

    public static void Rename(Document doc, HistoryManager history, LayerNode node, string name)
    {
        var old = node.Name;
        if (old == name) return;

        lock (doc.SyncRoot)
        {
            node.Name = name;
        }

        history.Push(new ActionHistoryEntry("重新命名", SKRectI.Empty,
            undo: _ => node.Name = old,
            redo: _ => node.Name = name));
    }

    /// <summary>複製圖層（含像素、物件與所有合成屬性），插在原圖層上方。</summary>
    public static RasterLayer? DuplicateLayer(Document doc, HistoryManager history, RasterLayer source) =>
        DuplicateNode(doc, history, source) as RasterLayer;

    /// <summary>
    /// 複製任何節點並插在原節點上方、切成作用中圖層：點陣圖層、調整圖層，或整個群組（連同所有子圖層）。
    /// 只有最上層的複本加「複本」字尾，群組裡的子圖層沿用原名（同 Photoshop）。一步 undo。
    /// </summary>
    public static LayerNode? DuplicateNode(Document doc, HistoryManager history, LayerNode source)
    {
        var parent = source.Parent;
        if (parent == null) return null;

        LayerNode copy;
        lock (doc.SyncRoot)
        {
            copy = CloneNode(source);
            copy.Name = $"{source.Name} 複本";
        }

        var index = parent.IndexOf(source) + 1;
        InsertLayer(doc, history, parent, index, copy, source is GroupLayer ? "複製群組" : "複製圖層");
        lock (doc.SyncRoot) doc.ActiveLayer = copy;
        return copy;
    }

    /// <summary>深複製一個節點（呼叫端持有 Document.SyncRoot）。複本還沒掛到任何群組上。</summary>
    private static LayerNode CloneNode(LayerNode source)
    {
        LayerNode copy = source switch
        {
            RasterLayer raster => CloneRaster(raster),
            GroupLayer group => CloneGroup(group),
            // 調整參數是不可變物件，共用同一份即可
            AdjustmentLayer adjustment => new AdjustmentLayer(adjustment.Adjustment),
            _ => throw new NotSupportedException($"未知圖層類型：{source.GetType().Name}"),
        };
        copy.Name = source.Name;
        copy.IsVisible = source.IsVisible;
        copy.Opacity = source.Opacity;
        copy.BlendMode = source.BlendMode; // Pinta 這裡漏了，別跟著漏
        copy.RestrictedChannels = source.RestrictedChannels;
        copy.Mask = source.Mask; // LayerMask 不可變，共用即可

        // 非破壞性效果堆疊也跟著複製（LayerEffect 與 IEffect 都是不可變的，遮罩共用同一份即可）；
        // 群組的效果作用在整組合成結果上，一樣要帶
        if (source.HasEffects)
            copy.SetEffects([.. source.Effects.Select(fx => fx with { Id = Guid.NewGuid() })]);
        return copy;
    }

    private static GroupLayer CloneGroup(GroupLayer source)
    {
        var copy = new GroupLayer { IsPassThrough = source.IsPassThrough };
        foreach (var child in source.Children)
            copy.Add(CloneNode(child));
        return copy;
    }

    private static RasterLayer CloneRaster(RasterLayer source)
    {
        var copy = new RasterLayer { Offset = source.Offset };
        foreach (var (idx, tile) in source.Surface.Tiles) copy.Surface.RestoreTile(idx, tile); // 共用像素，誰先改哪一格才複製
        foreach (var element in source.Elements)
            copy.AddElement(element with { Id = Guid.NewGuid() });

        // 原始高清來源也複製一份（快速模式輸出時複本才能一樣從原圖重畫）
        if (source.ValidPixelSource is { } pixelSource)
        {
            var own = pixelSource.Copy();
            own.Revision = copy.Surface.Revision;
            copy.SetPixelSource(own);
        }
        return copy;
    }

    /// <summary>
    /// 把一個物件複製到「原圖層上面一格」的新圖層並切過去（移動工具 Alt 拖曳）。
    /// 物件自己的座標不變，所以複本就疊在原件上，接著被拖走的是複本。
    /// </summary>
    public static (RasterLayer Layer, VectorElement Element)? DuplicateElementToNewLayer(
        Document doc, HistoryManager history, RasterLayer source, VectorElement element)
    {
        var parent = source.Parent;
        if (parent == null) return null;

        var clone = element with { Id = Guid.NewGuid() };
        var layer = new RasterLayer
        {
            Name = element is TextElement text
                ? VectorCommands.TextLayerNameFor(text.Text)
                : $"{source.Name} 複本",
            Offset = source.Offset,
            Opacity = source.Opacity,
            BlendMode = source.BlendMode,
            RestrictedChannels = source.RestrictedChannels,
            Mask = source.Mask,
        };
        lock (doc.SyncRoot)
        {
            layer.AddElement(clone);
            // 圖層效果（外框、陰影…）是物件外觀的一部分：複本沒帶就「複製到一半」
            // （使用者 2026-09-06 回報 Alt 拖曳複製文字沒複製到特效）
            if (source.HasEffects)
                layer.SetEffects([.. source.Effects.Select(fx => fx with { Id = Guid.NewGuid() })]);
        }

        InsertLayer(doc, history, parent, parent.IndexOf(source) + 1, layer, "複製物件到新圖層");
        lock (doc.SyncRoot) doc.ActiveLayer = layer;
        return (layer, clone);
    }

    private static void DisposeSubtree(LayerNode node)
    {
        if (node is GroupLayer group)
        {
            foreach (var child in group.Children) DisposeSubtree(child);
            group.Dispose();
        }
        else if (node is IDisposable d)
        {
            d.Dispose();
        }
    }
}
