using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.Compositing;

/// <summary>
/// 一張縮圖要畫的東西：握著文件鎖時只抄引用（共用中的 tile 沒人會改寫、向量物件不可變），鎖外才慢慢畫。
/// 抄下來的清單同時回答「內容變了沒」—— 每一筆都跟上次一樣，畫出來就一定是同一張，不必再畫。
/// </summary>
public sealed class LayerThumbnailScene : IDisposable
{
    /// <summary>由下而上的一筆：一張像素圖（連同寫入版本與位置）、一個向量物件；兩個都空＝調整圖層的示意圖。</summary>
    private readonly record struct Item(TileSurface? Surface, int Revision, SKPointI Offset, VectorElement? Element);

    private readonly List<Item> _items = new();
    private readonly List<TileSurface?> _held = new(); // 跟 _items 對齊：那張圖此刻的 tile，Dispose 就放掉
    private readonly int _fonts = ExtraFonts.Revision; // 新字型裝好之後，同一個文字物件會畫出不同的字

    public int Width { get; }
    public int Height { get; }

    private LayerThumbnailScene(Document doc) => (Width, Height) = (doc.Width, doc.Height);

    /// <summary>抄下節點這一刻的內容；跟 <paramref name="previous"/> 一樣就回 null。自己取文件鎖，只握到抄完引用。</summary>
    public static LayerThumbnailScene? Capture(Document doc, LayerNode node, LayerThumbnailScene? previous = null)
    {
        lock (doc.SyncRoot)
        {
            var scene = new LayerThumbnailScene(doc);
            scene.Collect(node);
            if (previous != null && (scene.Width, scene.Height, scene._fonts) == (previous.Width, previous.Height, previous._fonts) &&
                scene._items.SequenceEqual(previous._items)) return null;
            scene.Hold();
            return scene;
        }
    }

    private void Collect(LayerNode node)
    {
        switch (node)
        {
            case RasterLayer raster:
                AddSurface(raster.DisplaySurface, raster.Offset);
                // 效果堆疊作用中時物件已經併進效果快取（外框／漸層都在裡面），再畫一次原件會把效果蓋掉
                if (raster.EffectsRendered) break;
                foreach (var element in raster.Elements) _items.Add(new Item(null, 0, default, element));
                break;

            // 群組有效果堆疊且已算好：縮圖就是「整組套過效果」的那份（面板上看得到效果的樣子）
            case GroupLayer { EffectsRendered: true }:
                AddSurface(node.FxCache.Surface, node.EffectOffset);
                break;

            // 群組縮圖 = 子節點由下而上疊合。只求可辨識，不重現群組的隔離合成語意。
            case GroupLayer group:
                foreach (var child in group.Children)
                    if (child.IsVisible && child.Opacity > 0) Collect(child);
                break;

            case AdjustmentLayer:
                _items.Add(default);
                break;
        }
    }

    private void AddSurface(TileSurface surface, SKPointI offset) => _items.Add(new Item(surface, surface.Revision, offset, null));

    /// <summary>每張圖的 tile 各加一份引用：之後誰要改寫都會先複製，鎖外讀到的就是這一刻。畫布外的格看不到，不拿。</summary>
    private void Hold()
    {
        foreach (var item in _items)
        {
            TileSurface? held = null;
            if (item.Surface is { } surface)
            {
                held = new TileSurface();
                foreach (var idx in TileIndex.CoveringRect(SKRectI.Create(-item.Offset.X, -item.Offset.Y, Width, Height)))
                    if (surface.GetTileForRead(idx) is { } tile) held.RestoreTile(idx, tile);
            }
            _held.Add(held);
        }
    }

    /// <summary>畫內容，不取文件鎖。canvas 已縮放到文件座標，一個文件像素佔 <paramref name="scale"/> 個縮圖像素。</summary>
    internal void Draw(SKCanvas canvas, float scale)
    {
        // 縮得越小就讀越小的那一階：36 MP 一層要讀的從 144 MB 變成 2 MB
        var level = Math.Clamp((int)MathF.Log2(1 / scale), 0, TileMip.MaxLevel);
        for (var i = 0; i < _items.Count; i++)
        {
            if (_held[i] is { } tiles) DrawTiles(canvas, tiles, _items[i].Offset, level);
            else if (_items[i].Element is { } element) element.Render(canvas);
            else DrawAdjustmentIcon(canvas);
        }
    }

    private static void DrawTiles(SKCanvas canvas, TileSurface tiles, SKPointI offset, int level)
    {
        if (tiles.TileCount == 0) return;
        if (level > 0) TileMip.EnsureMany(tiles.Tiles.Values.ToArray());

        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        using var block = new SKBitmap(Tile.Info);
        using var pixels = block.PeekPixels();
        var bounds = tiles.ContentBounds;
        var first = TileIndex.FromPixel(bounds.Left, bounds.Top);
        var last = TileIndex.FromPixel(bounds.Right - 1, bounds.Bottom - 1);
        var size = Tile.Size << level; // 一塊蓋住幾個文件像素
        for (var y = first.Y >> level; y <= last.Y >> level; y++)
        for (var x = first.X >> level; x <= last.X >> level; x++)
        {
            if (!TileMip.AssembleBlock(tiles, level, x, y, pixels.GetPixels())) continue;
            using var image = SKImage.FromPixels(pixels); // 零拷貝：下一塊會蓋掉它，所以只能畫在立即執行的點陣 canvas 上
            canvas.DrawImage(image, SKRect.Create(x * size + offset.X, y * size + offset.Y, size, size), paint);
        }
    }

    /// <summary>調整圖層沒有自己的像素，畫個半亮/半暗圓示意。</summary>
    private void DrawAdjustmentIcon(SKCanvas canvas)
    {
        var cx = Width / 2f;
        var cy = Height / 2f;
        var r = Math.Min(Width, Height) * 0.3f;
        using var fill = new SKPaint { Color = new SKColor(0x40, 0x40, 0x48), IsAntialias = true };
        using var stroke = new SKPaint
        {
            Color = new SKColor(0x40, 0x40, 0x48),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1, r * 0.12f),
            IsAntialias = true,
        };
        canvas.DrawCircle(cx, cy, r, stroke);
        using var path = new SKPath();
        path.AddArc(SKRect.Create(cx - r, cy - r, r * 2, r * 2), 90, 180);
        path.Close();
        canvas.DrawPath(path, fill);
    }

    /// <summary>放掉 tile；清單留著，還能當下一次 <see cref="Capture"/> 的比對對象。</summary>
    public void Dispose()
    {
        foreach (var held in _held) held?.Dispose();
        _held.Clear();
    }
}
