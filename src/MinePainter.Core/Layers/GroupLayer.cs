using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using SkiaSharp;

namespace MinePainter.Core.Layers;

/// <summary>
/// 圖層群組：預設先合成到透明底；PSD 直通群組可使用外部背景。
/// 隔離群組持有 tile 級合成快取；遮色片作用在整組合成結果。
/// </summary>
public sealed class GroupLayer : LayerNode, IDisposable
{
    private readonly List<LayerNode> _children = new();

    public GroupLayer() => FxCache.IsGroup = true;

    /// <summary>由下而上排序（index 0 = 最底層）。</summary>
    public IReadOnlyList<LayerNode> Children => _children;

    public bool IsPassThrough { get; set; }

    /// <summary>此群組內容（未套群組 opacity/blend）的合成快取；compositor 專用。</summary>
    internal GroupCache Cache { get; } = new();

    public override SKRectI ContentBounds
    {
        get
        {
            var bounds = SKRectI.Empty;
            foreach (var child in _children)
            {
                var b = child.ContentBounds;
                if (b.IsEmpty) continue;
                bounds = bounds.IsEmpty ? b : SKRectI.Union(bounds, b);
            }
            return bounds;
        }
    }

    public void Insert(int index, LayerNode child)
    {
        if (child.Parent != null)
            throw new InvalidOperationException("節點已有父節點，先 Remove。");
        _children.Insert(index, child);
        child.Parent = this;
        child.AttachToDocument(Document);
        Cache.MarkAllDirty();
        child.InvalidateAppearance(); // 換了位置，內容沒變（新圖層的效果快取本來就是髒的）
    }

    public void Add(LayerNode child) => Insert(_children.Count, child);

    public void Remove(LayerNode child)
    {
        var index = _children.IndexOf(child);
        if (index < 0) throw new InvalidOperationException("不是此群組的子節點。");
        RemoveAt(index);
    }

    public void RemoveAt(int index)
    {
        var child = _children[index];
        Cache.MarkAllDirty();
        child.InvalidateAppearance(); // 先失效（此時還在樹上，祖先快取會被標髒）
        _children.RemoveAt(index);
        child.Parent = null;
        child.AttachToDocument(null);
    }

    public int IndexOf(LayerNode child) => _children.IndexOf(child);

    internal override void AttachToDocument(Document? doc)
    {
        base.AttachToDocument(doc);
        Cache.Release(); // 同 RasterLayer：離開文件就不佔著合成快取
        foreach (var child in _children) child.AttachToDocument(doc);
    }

    public void Dispose()
    {
        Cache.Dispose();
        FxCache.Dispose(); // 群組也有效果堆疊（見 LayerNode）
    }
}
