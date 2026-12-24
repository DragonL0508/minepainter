using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.Core.Effects;

/// <summary>
/// 效果對話框對「圖層效果堆疊」的即時預覽：參數一動就換掉堆疊裡的那一筆，
/// 畫面先看預覽，全解析度的等確定了才在背景算（見 <see cref="LayerEffectCache.IsHeld"/>）。
/// 確定 → 一步 history；取消 → 堆疊還原。新增時建構即先把條目放進堆疊，讓預設參數立刻看得到。
/// </summary>
public sealed class LayerEffectPreview : IEffectPreviewTarget, IDisposable
{
    private readonly EditorSession _session;
    private readonly LayerNode _layer;
    private readonly IReadOnlyList<LayerEffect> _original;
    private readonly bool _isNew;
    private EffectSession? _source; // 直方圖／縮圖用（基底像素）
    private LayerEffect _entry;

    public LayerEffect Entry => _entry;
    public LayerNode Layer => _layer;

    public LayerEffectPreview(EditorSession session, LayerNode layer, LayerEffect entry, bool isNew)
    {
        _session = session;
        _layer = layer;
        _entry = entry;
        _isNew = isNew;
        lock (session.Document.SyncRoot)
        {
            _original = layer.Effects;
            if (!isNew) return;
            layer.FxCache.Preview = this;
            layer.SetEffects(_original.Append(entry).ToList());
        }
    }

    public void Preview(IEffect effect, CancellationToken ct)
    {
        lock (_session.Document.SyncRoot)
        {
            var list = _layer.Effects.ToList();
            var index = list.FindIndex(e => e.Id == _entry.Id);
            if (index < 0) return;
            _entry = _entry with { Effect = effect };
            list[index] = _entry;
            _layer.FxCache.Preview = this;
            _layer.SetEffects(list);
        }
    }

    public long[] Histogram() =>
        Source is { } s ? s.Histogram() : EffectSession.HistogramOf(GroupPixels(out _));

    public SKBitmap RenderThumbnail(int maxSize) =>
        Source is { } s ? s.RenderThumbnail(maxSize) : EffectSession.ThumbnailOf(GroupPixels(out var r), r, maxSize);

    /// <summary>破壞性預覽的來源（直方圖／縮圖用）；群組沒有自己的像素表面，回 null 走下面那條。</summary>
    private EffectSession? Source =>
        _layer is RasterLayer raster ? _source ??= new EffectSession(_session, raster) : null;

    /// <summary>
    /// 群組的來源像素：整組合成起來的樣子（限縮到選取範圍，與點陣圖層的取樣範圍同一套規則）。
    /// </summary>
    private uint[] GroupPixels(out SKRectI region)
    {
        var doc = _session.Document;
        region = SKRectI.Empty;
        if (_layer is not GroupLayer group) return [];
        lock (doc.SyncRoot)
        {
            var selection = _session.Selection is { IsEmpty: false } sel ? sel : null;
            region = SKRectI.Intersect(selection?.Bounds ?? doc.Bounds, doc.Bounds);
        }
        if (region.Width <= 0 || region.Height <= 0) region = SKRectI.Empty;
        return region.IsEmpty ? [] : LayerEffectRenderer.ReadGroupSource(doc, group, region, null, default);
    }

    /// <summary>確定：以「原清單 → 目前清單」記一步。</summary>
    public void Commit(IEffect finalEffect)
    {
        Preview(finalEffect, CancellationToken.None);
        var after = _layer.Effects;
        var label = _isNew ? $"效果：{_entry.Name}" : $"調整效果：{_entry.Name}";
        LayerEffectCommands.SetEffects(_session.Document, _session.History, _layer, _original, after, label);
        Release();
    }

    public void Cancel()
    {
        lock (_session.Document.SyncRoot)
        {
            _layer.SetEffects(_original);
        }
        Release();
    }

    /// <summary>不看了：全解析度的馬上開工，不等效果執行緒自己醒來。</summary>
    private void Release()
    {
        lock (_session.Document.SyncRoot) _layer.FxCache.EndPreview(this);
        _session.Compositor.WakeEffects();
    }

    public void Dispose()
    {
        Release();
        _source?.Dispose();
    }
}
