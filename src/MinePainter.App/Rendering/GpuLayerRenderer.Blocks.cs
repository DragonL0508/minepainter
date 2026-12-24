using MinePainter.Core.Compositing;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using SkiaSharp;

namespace MinePainter.App.Rendering;

/// <summary>
/// 貼圖以「塊」為單位：一張 256×256 的貼圖是第 L 階的一塊，涵蓋 2^L×2^L 格 tile（第 0 階就是一格原寸）。
/// 縮小檢視貼粗的階（GEGL／GIMP 的 mipmap 金字塔在這裡的對應物）：一塊在螢幕上恆為 128～256 px，
/// draw call 與縮放比無關，也不會因為跳著取樣而滿是鋸齒。
///
/// 塊認的是**內容版本**，不認哪個圖層、哪個位置：複製圖層、復原重做、搬動圖層、切分頁再切回來都直接命中。
/// 一幀的順序是 挑階與排定（鎖內，佔住來源格）→ 縮小與上傳 → 畫（都在鎖外），見 Frame 與 Scene。
/// </summary>
public sealed unsafe partial class GpuLayerRenderer
{
    private const int TileShift = 8; // Tile.Size ＝ 1 << 8

    /// <summary>縮小檢視要不要走 LOD（設定選單可關；關掉＝照原寸逐格畫，貼圖裝不進預算時才改用粗的）。</summary>
    public static bool LodEnabled { get; set; } = true;

    /// <summary>LOD 最粗的一階：一張貼圖涵蓋 8×8 格（2048×2048 文件像素），再粗就沒有現成的縮小版可以拼了。</summary>
    public const int MaxLodLevel = TileMip.MaxLevel;

    /// <summary>一塊貼圖的內容。Version 是 Tile.Version（0 階）或 <see cref="LodVersion"/>，0＝沒有東西；Image≠0＝那張影像的一塊。</summary>
    private readonly record struct BlockKey(int Level, long Version, uint Image = 0);

    /// <summary>塊從哪裡來：一張 tile 表面，或一張連續的大影像（見 Overlays）。兩個都有＝整張表面當成影像，跟著手勢的矩陣走。</summary>
    private readonly record struct BlockSource(TileSurface? Surface, SceneImage? Image = null)
    {
        public BlockKey KeyAt(int level, int x, int y) =>
            Surface == null ? Image!.KeyAt(level, x, y)
            : level > 0 ? new BlockKey(level, LodVersion(Surface, level, x, y))
            : new BlockKey(0, Surface.GetTileForRead(new TileIndex(x, y))?.Version ?? 0);
    }

    /// <summary>
    /// 要貼的一片：貼圖的 <paramref name="From"/>（貼圖像素）貼到 <paramref name="To"/>（以該用的那一階的塊計，
    /// 第 (x,y) 塊就是 x,y,1,1）。Key 的階跟該用的不同＝先頂著的。
    /// </summary>
    private readonly record struct BlockPart(BlockKey Key, SKRect From, SKRect To);

    /// <summary>同一個來源這一幀要貼的塊。</summary>
    private sealed class BlockSet(BlockSource source, SKPointI offset = default, int shrink = 0)
    {
        public readonly BlockSource Source = source;
        public readonly SKPointI Offset = offset; // 表面在文件裡的位移
        public SKRectI Visible;                   // 表面：看得到哪一段（文件座標）
        public readonly int Shrink = shrink;      // 表面本身就是縮小 2^Shrink 倍算的（效果的代理）
        public int Level;                         // 該用第幾階
        public SKRectI Part;                      // 影像：看得到哪一段（那一階的貼圖像素）
        public readonly List<(BlockKey Key, int X, int Y)> Wanted = new(); // 看得到、有內容的塊
        public readonly List<BlockPart> Parts = new();                     // 實際貼什麼
    }

    /// <summary>一塊要做的貼圖。</summary>
    private sealed record BlockJob(BlockSource Source, BlockKey Key, int X, int Y)
    {
        /// <summary>來源格（左上起一列接一列），排進來時就佔住引用：不會被改寫也不會被收走，鎖外才能放心讀。</summary>
        public readonly Tile?[] Tiles = new Tile?[Source.Surface == null ? 0 : 1 << (2 * Key.Level)];

        /// <summary>拼好的像素；原寸的一格直接拿 tile 上傳，不必拼。</summary>
        public Tile? Buffer;

        public void Assemble()
        {
            if (Buffer == null) return;
            if (Source.Surface == null) TileMip.AssembleBlock(Source.Image!.Pixels!, Key.Level, X, Y, Buffer.Pixels);
            else TileMip.AssembleBlock(Tiles, Key.Level, Buffer.Pixels);
        }
    }

    // 內容 → 貼圖；_recent 由最久沒用排到剛用過，超出預算從前面丟
    private readonly Dictionary<BlockKey, LinkedListNode<(BlockKey Key, SKImage Image)>> _blocks = new();
    private readonly LinkedList<(BlockKey Key, SKImage Image)> _recent = new();

    private readonly List<BlockSet> _sets = new();
    private readonly HashSet<BlockKey> _working = new(); // 這一幀用到的內容（去重＝工作集大小）
    private readonly List<BlockJob> _jobs = new();
    private readonly HashSet<BlockKey> _coming = new();  // 排進 _jobs 的：畫的時候一定會有

    /// <summary>診斷／測試：這一幀畫了幾塊原寸貼圖（一塊一格 tile）。</summary>
    public int LastTiles { get; private set; }

    /// <summary>診斷／測試：這一幀畫了幾塊縮小過的貼圖（一塊抵 2^L×2^L 格），含先頂著用的。</summary>
    public int LastLodTiles { get; private set; }

    /// <summary>診斷／測試：這一幀上傳了幾張貼圖。內容沒變、搬動圖層、復原重做都應該是 0。</summary>
    public int LastUploads { get; private set; }

    /// <summary>診斷／測試：這一幀重算了幾格 tile 的縮小版（只該是改過的那幾格）。</summary>
    public int LastMipBuilds { get; private set; }

    /// <summary>診斷／測試：這一幀拼了幾塊縮小過的貼圖。</summary>
    public int LastLodBuilds { get; private set; }

    /// <summary>
    /// 依檢視縮放比選 LOD 階：scale ≤ 1/2^L 就用第 L 階，最高 <see cref="MaxLodLevel"/> 階。
    ///
    /// 選出來的階數保證「貼圖比目的地大一點點」（texel:螢幕像素落在 0.5～1 之間），
    /// 也就是永遠是降取樣、不會把低解析度的東西放大回去糊掉 —— 縮小檢視原本就該是這個方向。
    /// </summary>
    public static int LodLevelFor(double scale)
    {
        if (!LodEnabled) return 0;
        if (!double.IsFinite(scale) || scale <= 0) return 0; // 算不出縮放比就照舊逐格畫
        var level = 0;
        while (level < MaxLodLevel && scale <= 1.0 / (1 << (level + 1))) level++;
        return level;
    }

    /// <summary>
    /// 一塊縮小版的內容版本：把它涵蓋的每一格 <see cref="Tile.Version"/> 依固定順序混成一個數；整塊都沒有內容是 0。
    ///
    /// 缺的格子算 0 而不是跳過 —— 不然「某格被畫出來／被擦掉整格」會混出同一個數，
    /// 貼圖就停在上一份（這正是逐格路徑當年踩過的坑，見 Tile.Version 的註解）。
    /// </summary>
    public static long LodVersion(TileSurface surface, int level, int blockX, int blockY)
    {
        var span = 1 << level;
        var h = unchecked((long)14695981039346656037UL); // FNV-1a
        var any = false;
        for (var ty = 0; ty < span; ty++)
        for (var tx = 0; tx < span; tx++)
        {
            var tile = surface.GetTileForRead(new TileIndex(blockX * span + tx, blockY * span + ty));
            any |= tile != null;
            h = unchecked((h ^ (tile?.Version ?? 0)) * 1099511628211L);
        }
        return any ? h : 0;
    }

    // ---- 挑階與排定（鎖內；只查快取、佔引用，不碰像素）----

    /// <summary>這一幀要貼這張表面；貼哪幾塊等整棵樹走完再一起決定。</summary>
    private BlockSet Want(TileSurface surface, SKPointI offset, int shrink = 0)
    {
        var set = new BlockSet(new BlockSource(surface), offset, shrink) { Visible = _visible };
        _sets.Add(set);
        return set;
    }

    /// <summary>
    /// 決定每一組用第幾階、看得到哪些塊。圖層多到工作集裝不進預算就全部改用粗一階 ——
    /// 硬要用原本那階的話，畫到後面的會把前面的擠掉，每一幀都在丟掉重傳。
    /// </summary>
    private void ChooseLevels(int finest)
    {
        for (var coarser = 0; ; coarser++)
        {
            _working.Clear();
            var level = Math.Min(finest + coarser, MaxLodLevel);
            foreach (var set in _sets)
            {
                SKRectI blocks;
                if (set.Source.Image is { } image)
                {
                    (set.Level, set.Part) = Locate(image, coarser);
                    var part = set.Part;
                    if (!part.IsEmpty) part.Offset(image.Origin.X >> set.Level, image.Origin.Y >> set.Level);
                    blocks = BlocksIn(part, TileShift);
                }
                else
                {
                    set.Level = Math.Max(0, level - set.Shrink);
                    blocks = BlocksIn(new SKRectI(
                        set.Visible.Left - set.Offset.X, set.Visible.Top - set.Offset.Y,
                        set.Visible.Right - set.Offset.X, set.Visible.Bottom - set.Offset.Y), TileShift + set.Level + set.Shrink);
                }
                set.Wanted.Clear();
                set.Wanted.EnsureCapacity(blocks.Width * blocks.Height); // 每一幀都重來一次，別邊加邊搬
                for (var y = blocks.Top; y < blocks.Bottom; y++)
                for (var x = blocks.Left; x < blocks.Right; x++)
                {
                    var key = set.Source.KeyAt(set.Level, x, y);
                    if (key.Version == 0) continue;
                    set.Wanted.Add((key, x, y));
                    _working.Add(key);
                }
            }
            var fits = _working.Count * (long)Tile.BytesPerTile <= ImageCacheBudgetBytes;
            if (fits || level == MaxLodLevel) return;
        }
    }

    /// <summary>範圍碰到哪些塊；一塊的邊長是 1 &lt;&lt; <paramref name="shift"/>。右移是往下取整，負座標也對。</summary>
    private static SKRectI BlocksIn(SKRectI rect, int shift) => new(rect.Left >> shift, rect.Top >> shift,
        ((rect.Right - 1) >> shift) + 1, ((rect.Bottom - 1) >> shift) + 1);

    /// <summary>
    /// 每一塊貼什麼、這一幀要補哪幾塊：預算之內直接補該用的那一階；超出的用別階的同一份內容先頂著，留到之後的幀；
    /// 沒有東西可以頂的一定要補一塊粗的。**預算只能延後變清楚，不能延後變正確** —— 舊內容絕不上屏。
    /// 回傳是不是每一塊都會是該用的那一階。
    /// </summary>
    private bool Plan(long budget)
    {
        var complete = true;
        _coming.Clear();
        foreach (var set in _sets)
        {
            set.Parts.EnsureCapacity(set.Wanted.Count);
            foreach (var (key, x, y) in set.Wanted)
            {
                if (!IsReady(key))
                {
                    if (_jobs.Count >= budget && key.Level < MaxLodLevel)
                    {
                        complete = false;
                        if (StandIn(set, x, y)) continue;
                        var up = Math.Min(2, MaxLodLevel - key.Level);
                        AddJob(set.Source, set.Source.KeyAt(key.Level + up, x >> up, y >> up), x >> up, y >> up);
                        StandIn(set, x, y);
                        continue;
                    }
                    AddJob(set.Source, key, x, y);
                }
                set.Parts.Add(new BlockPart(key, SKRect.Create(Tile.Size, Tile.Size), SKRect.Create(x, y, 1, 1)));
            }
        }
        return complete;
    }

    /// <summary>
    /// 那一塊還沒有時，拿別階的同一份內容頂著：細一階的四塊，或更粗那塊的一角。沒有可以頂的回 false。
    /// </summary>
    private bool StandIn(BlockSet set, int x, int y)
    {
        if (set.Level > 0)
        {
            var finer = new List<BlockPart>(4);
            var ready = true;
            for (var i = 0; i < 4 && ready; i++)
            {
                int right = i % 2, down = i / 2;
                var key = set.Source.KeyAt(set.Level - 1, 2 * x + right, 2 * y + down);
                if (key.Version == 0) continue; // 這一角本來就沒有內容
                ready = IsReady(key);
                finer.Add(new BlockPart(key, SKRect.Create(Tile.Size, Tile.Size), SKRect.Create(x + right * .5f, y + down * .5f, .5f, .5f)));
            }
            if (ready)
            {
                set.Parts.AddRange(finer);
                return true;
            }
        }
        for (var up = 1; set.Level + up <= MaxLodLevel; up++)
        {
            var key = set.Source.KeyAt(set.Level + up, x >> up, y >> up);
            if (!IsReady(key)) continue;
            var size = Tile.Size >> up;
            var inside = (1 << up) - 1;
            set.Parts.Add(new BlockPart(key, SKRect.Create((x & inside) * size, (y & inside) * size, size, size), SKRect.Create(x, y, 1, 1)));
            return true;
        }
        return false;
    }

    /// <summary>畫的時候會不會有這個內容的貼圖。在快取裡的順便記成剛用過，排到最後面才丟。</summary>
    private bool IsReady(BlockKey key)
    {
        if (!_blocks.TryGetValue(key, out var node)) return _coming.Contains(key);
        _recent.Remove(node);
        _recent.AddLast(node);
        return true;
    }

    private void AddJob(BlockSource source, BlockKey key, int x, int y)
    {
        var job = new BlockJob(source, key, x, y);
        _jobs.Add(job); // 先排進去再逐格佔引用：中途丟例外，已經佔到的才還得掉
        _coming.Add(key);
        var span = 1 << key.Level;
        for (var i = 0; i < job.Tiles.Length; i++)
        {
            var tile = source.Surface!.GetTileForRead(new TileIndex(x * span + i % span, y * span + i / span));
            tile?.AddRef();
            job.Tiles[i] = tile;
        }
    }

    // ---- 縮小與上傳（鎖外）----

    /// <summary>把排定的塊做成貼圖放進快取。來源格排定時就佔住了，所以不必握著鎖。</summary>
    private void BuildJobs()
    {
        if (_jobs.Count == 0) return;
        var sources = new HashSet<Tile>(); // 純色的底整層共用同一格，去重才不會重算幾百次
        foreach (var job in _jobs)
        {
            if (job.Key is { Level: 0, Image: 0 }) continue;
            job.Buffer = Tile.Rent(TilePool.Shared, zeroed: false);
            foreach (var tile in job.Tiles)
                if (tile != null) sources.Add(tile);
        }
        LastMipBuilds += TileMip.EnsureMany(sources.ToList());
        CompositeWorkers.Run(_jobs.Count, i => _jobs[i].Assemble());
        foreach (var job in _jobs)
        {
            using var pixels = (job.Buffer ?? job.Tiles[0]!).AsPixmap();
            _blocks[job.Key] = _recent.AddLast((job.Key, Upload(pixels)));
            if (job.Key.Level > 0) LastLodBuilds++;
        }
        ReleaseJobs(); // 早一步還：手上還佔著的話，介面執行緒寫到同一格就得多複製一份
    }

    /// <summary>
    /// 做成貼圖。有 GPU 就當場讀完送上去，沒有就複製一份 —— 兩種都是因為來源的記憶體馬上會被重複使用。
    /// </summary>
    private SKImage Upload(SKPixmap pixels)
    {
        LastUploads++;
        if (_gpuContext == null) return SKImage.FromPixelCopy(pixels) ?? throw new InvalidOperationException("影像配置失敗");
        using var image = SKImage.FromPixels(pixels);
        return image?.ToTextureImage(_gpuContext) ?? throw new InvalidOperationException("貼圖配置失敗");
    }

    private void ReleaseJobs()
    {
        foreach (var job in _jobs)
        {
            foreach (var tile in job.Tiles) tile?.Release();
            job.Buffer?.Release();
        }
        _jobs.Clear();
    }

    // ---- 畫（鎖外）----

    /// <summary>把一張 tile 表面畫上去（只畫看得到的那幾塊）。</summary>
    /// <param name="within">
    /// 這張表面只管這一塊（格線對齊），以外沒有內容。縮小檢視時一塊貼圖蓋好幾格，它的邊會落在貼圖中間：
    /// 不說的話，邊上那排會混到外面的透明，底下就漏出一條細線。
    /// </param>
    private void DrawSurface(SKCanvas canvas, BlockSet set, float opacity = 1f, BlendMode blend = BlendMode.Normal,
        SKRectI? within = null)
    {
        using var paint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, (byte)(opacity * 255)),
            BlendMode = blend.ToSkia(),
            // 縮小過的貼上去大約是 1:1（0.5～1 倍），不是整倍時靠雙線性把鋸齒吃掉
            FilterQuality = set.Level + set.Shrink > 0 ? SKFilterQuality.Low : SKFilterQuality.None,
        };
        DrawBlocks(canvas, set, new SKPoint(set.Offset.X, set.Offset.Y), Tile.Size << (set.Level + set.Shrink),
            within is { } window ? SKRectI.Intersect(window, _docBounds) : _docBounds, paint);
    }

    /// <summary>
    /// 貼一組塊：第 (0,0) 塊的左上角在 <paramref name="origin"/>，一塊畫成 <paramref name="size"/> 見方，
    /// 只畫 <paramref name="bounds"/> 以內。
    /// </summary>
    private void DrawBlocks(SKCanvas canvas, BlockSet set, SKPoint origin, float size, SKRect bounds, SKPaint paint)
    {
        var quality = paint.FilterQuality;
        foreach (var (key, from, to) in set.Parts)
        {
            var standIn = key.Level != set.Level;
            if (standIn) paint.FilterQuality = SKFilterQuality.Low; // 頂著的一定要縮放
            DrawWithin(canvas, _blocks[key].Value.Image, from, SKRect.Create(
                origin.X + to.Left * size, origin.Y + to.Top * size, to.Width * size, to.Height * size), bounds, paint);
            if (standIn) paint.FilterQuality = quality;
            if (standIn || key.Level > 0) LastLodTiles++;
            else LastTiles++;
        }
    }

    /// <summary>
    /// 把貼圖的 <paramref name="source"/> 畫到 <paramref name="target"/>，但只取 <paramref name="bounds"/>（畫布）以內的那一段。
    ///
    /// 文件尺寸不是 256 的倍數時，最右／最下那塊貼圖有一截是「畫布外」的透明區。縮小檢視用雙線性
    /// 取樣，畫布最後一排像素會混到旁邊的透明 —— 底下的白色棋盤格透出來，就是使用者 2026-09-06
    /// 說的「畫布縮小時底邊、右邊有一條很細的白線」。左上邊剛好是貼圖邊緣，Skia 對邊緣是夾住取樣
    /// 所以沒事；這裡把來源框限制在畫布內（Skia 的 strict src rect 同樣夾住框的邊緣），右下就跟左上一樣了。
    /// 縮小過的塊還多一種：畫布的邊切在一個像素中間（4501 縮四倍），那個像素建的時候就混進透明了，退到整個像素為止。
    /// </summary>
    private static void DrawWithin(SKCanvas canvas, SKImage image, SKRect source, SKRect target, SKRect bounds, SKPaint paint)
    {
        if (bounds.Contains(target))
        {
            if (source.Width < Tile.Size) canvas.DrawImage(image, source, target, paint);
            else canvas.DrawImage(image, target, paint); // 整塊都在裡面就整張貼，不必付 strict 的成本
            return;
        }
        var inside = SKRect.Intersect(target, bounds);
        if (inside.Width <= 0 || inside.Height <= 0) return;
        var sx = source.Width / target.Width;
        var sy = source.Height / target.Height;
        source = new SKRect(
            source.Left + (inside.Left - target.Left) * sx, source.Top + (inside.Top - target.Top) * sy,
            source.Left + (inside.Right - target.Left) * sx, source.Top + (inside.Bottom - target.Top) * sy);
        var whole = new SKRect(MathF.Ceiling(source.Left), MathF.Ceiling(source.Top),
            MathF.Floor(source.Right), MathF.Floor(source.Bottom));
        canvas.DrawImage(image, whole.Width > 0 && whole.Height > 0 ? whole : source, inside, paint);
    }

    private void RemoveBlock(LinkedListNode<(BlockKey Key, SKImage Image)> node)
    {
        _recent.Remove(node);
        _blocks.Remove(node.Value.Key);
        node.Value.Image.Dispose();
    }
}
