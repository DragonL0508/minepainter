using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 疊在圖層上的影像（浮動內容、變形手勢、物件快照、落地殘影）。一張可以到 144 MB：整張當貼圖的話，
/// 貼上的第一幀光上傳就是上百毫秒。所以大張的跟圖層一樣分塊，只做看得到的、剛好那麼細的那幾塊；
/// 再拼進一張離屏的紙整張貼一次 —— 一塊一塊直接貼的話，旋轉、彎曲時塊與塊之間會露出接縫。
/// 這裡只管預覽，落地蓋章用的仍是原圖。
/// </summary>
public sealed unsafe partial class GpuLayerRenderer
{
    private const int SmallImagePixels = 1 << 20; // 這麼小的整張上傳也不到一毫秒，照原樣畫
    private const int MaxSheetPixels = 1 << 24;   // 紙最多 64 MB，放不下就用粗一階
    private const int OverlayKeepMs = 2000;       // 最後一次用到之後，分塊與紙再留多久

    /// <summary>這一幀要疊上去的一張影像。</summary>
    private sealed class SceneImage : IDisposable
    {
        // 自己佔住一份：放掉文件鎖之後才畫，介面執行緒可能正好把這張影像放掉
        private readonly SKShader? _hold;
        public readonly PlacedImage Placed;
        public readonly uint Id;
        public readonly int Width, Height;

        /// <summary>分塊用的像素；null＝小張的，或讀不到像素的（已經是貼圖、別的格式），照原樣整張畫。</summary>
        public readonly SKPixmap? Pixels;
        public readonly BlockSet? Blocks;

        /// <summary>來源是 tile 表面時，影像的左上角在表面的哪裡（對齊 tile）。</summary>
        public readonly SKPointI Origin;

        /// <summary>這張是還沒套過效果的原始像素，畫的時候補上那一層的調色（見 <see cref="ColorsOf"/>）。</summary>
        public SKColorFilter? Colors;

        public SceneImage(PlacedImage placed)
        {
            Placed = placed;
            var image = placed.Image;
            if (image.Handle == IntPtr.Zero) return; // 已經放掉的，碰它的屬性會直接當掉
            _hold = image.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal);
            Id = image.UniqueId;
            (Width, Height) = (image.Width, image.Height);
            if ((long)Width * Height <= SmallImagePixels) return;
            var pixels = image.PeekPixels();
            if (pixels is { ColorType: SKColorType.Bgra8888, AlphaType: SKAlphaType.Premul or SKAlphaType.Opaque })
            {
                Pixels = pixels;
                Blocks = new BlockSet(new BlockSource(null, this));
            }
            else pixels?.Dispose();
        }

        /// <summary>
        /// 整張 tile 表面當成一張影像，內容填滿 <paramref name="target"/>。貼圖跟圖層平常畫的是同一批，
        /// 手勢的第一幀不必上傳任何東西。
        /// </summary>
        public SceneImage(TileSurface surface, SKRectI target, SKMatrix matrix, WarpMesh? warp)
        {
            var bounds = surface.ContentBounds;
            Origin = bounds.Location;
            (Width, Height) = (bounds.Width, bounds.Height);
            Placed = new PlacedImage(null!, target, matrix, warp, SKFilterQuality.Low, true);
            Blocks = new BlockSet(new BlockSource(surface, this));
        }

        /// <summary>影像不會被改寫，所以「哪張影像的第幾塊」就是內容版本；影像以外沒有東西。</summary>
        public BlockKey KeyAt(int level, int x, int y)
        {
            var size = (long)Tile.Size << level;
            return x < 0 || y < 0 || x * size >= Width || y * size >= Height
                ? default
                : new BlockKey(level, ((long)y << 32 | (uint)x) + 1, Id);
        }

        /// <summary>
        /// 不分塊，照原樣整張畫。畫到一半影像才被放掉的話，一般的畫法 Skia 會略過，彎曲的卻會直接當掉 ——
        /// 所以彎曲的用自己佔住的那份。
        /// </summary>
        public void Draw(SKCanvas canvas)
        {
            if (Placed.Warp is not { } warp) Placed.Draw(canvas);
            else if (_hold != null) warp.Draw(canvas, _hold, SKRectI.Round(Placed.Target), Placed.Matrix, Placed.Quality);
        }

        public void Dispose()
        {
            Pixels?.Dispose();
            _hold?.Dispose();
        }
    }

    // 只活一幀：影像是別人的，一直佔著會拖住它的記憶體
    private readonly List<SceneImage> _images = new();

    // 拼好的紙，同一時間只有一張影像的內容；_sheetContent 是「哪張影像、第幾階、哪一段」
    private SKSurface? _sheet;
    private SKSizeI _sheetSize;
    private SKImage? _sheetImage;
    private (uint Image, TileSurface? Surface, int Level, SKRectI Part) _sheetContent;
    private long _overlayUsedMs; // 0＝沒有東西要收

    /// <summary>這一幀要疊上這張影像（鎖內）；大張的貼哪幾塊等整棵樹走完再一起決定。</summary>
    private SceneImage Place(PlacedImage placed, SKColorFilter? colors = null) => Place(new SceneImage(placed) { Colors = colors });

    private SceneImage Place(TransformSession.GestureItem item, WarpMesh? warp) => Place(item.Styled is { } styled
        ? new SceneImage(styled, item.SrcBounds, item.Matrix, warp)
        : new SceneImage(PlacedImage.Of(item, warp)));

    private SceneImage Place(SceneImage image)
    {
        _images.Add(image);
        if (image.Blocks is { } blocks)
        {
            _overlayUsedMs = Environment.TickCount64;
            _sets.Add(blocks);
        }
        return image;
    }

    /// <summary>
    /// 看得到影像的哪一段、該用第幾階：切成 16×16 格，逐格看落在螢幕的哪裡、縮了幾倍
    /// （彎曲時各處不同，照最大的那格挑才不會糊）。範圍以那一階的貼圖像素計；整張都在畫面外就是空的。
    /// </summary>
    private (int Level, SKRectI Part) Locate(SceneImage image, int coarser)
    {
        const int Cells = 16;
        var placed = image.Placed;
        var at = new SKPoint[(Cells + 1) * (Cells + 1)];
        for (var i = 0; i < at.Length; i++)
        {
            var point = placed.Matrix.MapPoint(
                placed.Target.Left + placed.Target.Width * (i % (Cells + 1)) / Cells,
                placed.Target.Top + placed.Target.Height * (i / (Cells + 1)) / Cells);
            at[i] = _toDevice.MapPoint(placed.Warp?.MapPoint(point) ?? point);
        }

        int left = Cells, top = Cells, right = 0, bottom = 0;
        var scale = 0f;
        for (var y = 0; y < Cells; y++)
        for (var x = 0; x < Cells; x++)
        {
            var i = y * (Cells + 1) + x;
            SKPoint a = at[i], b = at[i + 1], c = at[i + Cells + 1], d = at[i + Cells + 2];
            var x0 = MathF.Min(MathF.Min(a.X, b.X), MathF.Min(c.X, d.X));
            var x1 = MathF.Max(MathF.Max(a.X, b.X), MathF.Max(c.X, d.X));
            var y0 = MathF.Min(MathF.Min(a.Y, b.Y), MathF.Min(c.Y, d.Y));
            var y1 = MathF.Max(MathF.Max(a.Y, b.Y), MathF.Max(c.Y, d.Y));
            // 彎的邊會鼓出四個角的外框，多留四分之一格。確定在外面才跳過：座標拉爆成 NaN 的當成看得到
            float marginX = (x1 - x0) / 4 + 2, marginY = (y1 - y0) / 4 + 2;
            if (x1 + marginX < _deviceClip.Left || x0 - marginX > _deviceClip.Right ||
                y1 + marginY < _deviceClip.Top || y0 - marginY > _deviceClip.Bottom) continue;
            (left, top) = (Math.Min(left, x), Math.Min(top, y));
            (right, bottom) = (Math.Max(right, x + 1), Math.Max(bottom, y + 1));
            var across = MathF.Max(SKPoint.Distance(a, b), SKPoint.Distance(c, d)) * Cells / image.Width;
            var down = MathF.Max(SKPoint.Distance(a, c), SKPoint.Distance(b, d)) * Cells / image.Height;
            scale = MathF.Max(scale, MathF.Max(across, down));
        }
        if (right == 0) return default;

        for (var level = Math.Min(LodLevelFor(scale) + coarser, MaxLodLevel); ; level++)
        {
            // 四周多帶兩個像素給雙線性取樣，邊界才不會落在看得到的地方
            var part = new SKRectI(
                Math.Max(0, (int)((long)image.Width * left / Cells >> level) - 2),
                Math.Max(0, (int)((long)image.Height * top / Cells >> level) - 2),
                Math.Min(((image.Width - 1) >> level) + 1, (int)((long)image.Width * right / Cells >> level) + 3),
                Math.Min(((image.Height - 1) >> level) + 1, (int)((long)image.Height * bottom / Cells >> level) + 3));
            if (level >= MaxLodLevel || (long)part.Width * part.Height <= MaxSheetPixels) return (level, part);
        }
    }

    private void DrawPlaced(SKCanvas canvas, SceneImage image)
    {
        if (image.Colors is { } colors)
        {
            using var paint = new SKPaint { ColorFilter = colors };
            canvas.SaveLayer(paint);
            DrawOriginal(canvas, image);
            canvas.Restore();
        }
        else DrawOriginal(canvas, image);
    }

    private void DrawOriginal(SKCanvas canvas, SceneImage image)
    {
        if (image.Blocks is not { } blocks)
        {
            image.Draw(canvas);
            return;
        }
        var placed = image.Placed;
        var (level, part) = (blocks.Level, blocks.Part);
        if (part.IsEmpty) return;
        if (Stitch(image, blocks) is not { } sheet)
        {
            // 配不出離屏：慢，或塊與塊之間看得到接縫，但東西還在
            if (blocks.Source.Surface == null) image.Draw(canvas);
            else DrawLoose(canvas, image, blocks);
            return;
        }

        // 紙上的一個像素是影像的 unit 個；這一段在影像裡的位置換算回它在文件裡的位置
        var unit = 1 << level;
        var inside = SKRectI.Intersect(SKRectI.Create(image.Width, image.Height),
            new SKRectI(part.Left * unit, part.Top * unit, part.Right * unit, part.Bottom * unit));
        float scaleX = placed.Target.Width / image.Width, scaleY = placed.Target.Height / image.Height;
        float left = placed.Target.Left + inside.Left * scaleX, top = placed.Target.Top + inside.Top * scaleY;
        var piece = placed with
        {
            Image = sheet,
            Quality = level == 0 && placed.Quality == SKFilterQuality.None ? SKFilterQuality.None : SKFilterQuality.Low,
        };
        piece = placed.Warp != null
            ? piece with
            {
                // 網格是拿矩陣反推貼圖座標的，所以換算放進矩陣裡
                Target = SKRect.Create(part.Width, part.Height),
                Matrix = placed.Matrix.PreConcat(SKMatrix.CreateScaleTranslation(scaleX * unit, scaleY * unit, left, top)),
            }
            : piece with
            {
                Source = SKRect.Create((float)inside.Width / unit, (float)inside.Height / unit),
                Target = SKRect.Create(left, top, inside.Width * scaleX, inside.Height * scaleY),
            };
        piece.Draw(canvas);
    }

    /// <summary>不拼，一塊一塊直接照矩陣貼。</summary>
    private void DrawLoose(SKCanvas canvas, SceneImage image, BlockSet blocks)
    {
        var (target, matrix) = (image.Placed.Target, image.Placed.Matrix);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low };
        canvas.Save();
        canvas.Concat(ref matrix);
        DrawBlocks(canvas, blocks, new SKPoint(target.Left - image.Origin.X, target.Top - image.Origin.Y),
            Tile.Size << blocks.Level, target, paint);
        canvas.Restore();
    }

    /// <summary>把看得到的那幾塊拼到紙上，左上角對齊那一段的左上角；跟上次一樣就直接用上次的。</summary>
    private SKImage? Stitch(SceneImage image, BlockSet blocks)
    {
        var part = blocks.Part;
        var content = (image.Id, blocks.Source.Surface, blocks.Level, part);
        if (_sheetImage != null && _sheetContent == content) return _sheetImage;
        _sheetImage?.Dispose(); // 重畫之前先放掉，Skia 才不會為了保住它把整張紙複製一份
        _sheetImage = null;
        if (_sheet == null || _sheetSize.Width < part.Width || _sheetSize.Height < part.Height)
        {
            _sheet?.Dispose();
            // 只增不減、一次多給一點：平移時看得到的範圍每一幀都差幾個像素
            _sheetSize = new SKSizeI(Math.Max(_sheetSize.Width, (part.Width + 255) & ~255),
                Math.Max(_sheetSize.Height, (part.Height + 255) & ~255));
            _sheet = CreateSurface(new SKImageInfo(_sheetSize.Width, _sheetSize.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (_sheet == null)
            {
                _sheetSize = default;
                return null;
            }
        }
        PrepareSurface(_sheet);
        using var paint = new SKPaint();
        var origin = new SKPoint(-part.Left - (image.Origin.X >> blocks.Level), -part.Top - (image.Origin.Y >> blocks.Level));
        DrawBlocks(_sheet.Canvas, blocks, origin, Tile.Size, SKRect.Create(part.Width, part.Height), paint);
        // 有的塊還是別階頂著的，補齊之後要重拼
        _sheetContent = blocks.Parts.TrueForAll(p => p.Key.Level == blocks.Level) ? content : default;
        return _sheetImage = _sheet.Snapshot();
    }

    /// <summary>手勢結束一陣子就把分塊與紙放掉：來源影像多半已經不在了。</summary>
    private void SweepOverlays()
    {
        if (_overlayUsedMs != 0 && Environment.TickCount64 - _overlayUsedMs > OverlayKeepMs) ReleaseOverlays();
    }

    private void ReleaseOverlays()
    {
        _overlayUsedMs = 0;
        for (var node = _recent.First; node != null;)
        {
            var next = node.Next;
            if (node.Value.Key.Image != 0) RemoveBlock(node);
            node = next;
        }
        _sheetImage?.Dispose();
        _sheetImage = null;
        _sheet?.Dispose();
        _sheet = null;
        _sheetSize = default;
    }
}
