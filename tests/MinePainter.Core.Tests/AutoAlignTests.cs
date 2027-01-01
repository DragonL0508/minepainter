using MinePainter.Core.Documents;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 自動對位到下方影像：去過背的圖要疊回下面那張（縮放過、可能被蓋住一部分的）同一張圖上；
/// 下面沒有這張圖就老實說找不到，什麼都不動。
/// </summary>
public class AutoAlignTests
{
    private const int W = 1200, H = 750;
    private static readonly SKRectI All = new(0, 0, W, H);
    private static readonly SKBitmap Photo = AlignScene.Photo(W, H, 1);

    public enum Finish { Plain, Covered, Regraded }

    private static void Paste(EditorSession session, SKBitmap cut) =>
        Assert.True(session.PasteImage(SKImage.FromBitmap(cut), new SKPointI(10, 10)));

    private static bool Align(EditorSession session)
    {
        using var align = AutoAlign.Begin(session, out var reason);
        Assert.True(align != null, reason);
        align!.Run();
        return align.Land();
    }

    /// <summary>照片擺在 <paramref name="place"/> 時，照片裡的 <paramref name="box"/> 落在哪。</summary>
    private static SKRect Inside(SKRect place, SKRectI box) => SKRect.Create(
        place.Left + box.Left * place.Width / W, place.Top + box.Top * place.Height / H,
        box.Width * place.Width / W, box.Height * place.Height / H);

    private static void Near(SKRect expected, SKRect actual, double tolerance)
    {
        var off = AlignScene.Off(expected, actual);
        Assert.True(off <= tolerance, $"差 {off:0.00} 像素：應該在 {expected}，得到 {actual}");
    }

    /// <summary>照片縮放到 <paramref name="place"/>，那一層還留著縮放前的原圖。</summary>
    private static EditorSession OpenScaled(SKBitmap photo, SKRect place, int width = W, int height = H)
    {
        var session = new EditorSession(new Document(width, height));
        var layer = AddOnTop(session, photo, SKPointI.Empty);
        session.BeginTransform()!.TargetRect = place;
        session.CommitTransform();
        Assert.True(layer.ValidPixelSource != null, "前提不成立：變形縮放之後那層該留著原圖");
        return session;
    }

    /// <summary>在最上面加一層並切過去；<paramref name="content"/> 省略＝空圖層。</summary>
    private static RasterLayer AddOnTop(EditorSession session, SKBitmap? content = null, SKPointI position = default)
    {
        var document = session.Document;
        var layer = content != null ? AlignScene.AddLayer(document, content, position) : new RasterLayer { Name = "空的" };
        lock (document.SyncRoot)
        {
            if (content == null) document.Root.Add(layer);
            document.ActiveLayer = layer;
        }
        return layer;
    }

    /// <summary>整張照片（含去背挖掉的部分）現在在文件的哪裡。照圖層留著的原圖的矩陣算，不受柔邊與取整影響。</summary>
    /// <param name="photo">縮放之前，照片的左上角在文件的哪裡。</param>
    private static SKRect PlaceOf(RasterLayer layer, SKPointI photo)
    {
        Assert.True(layer.ValidPixelSource != null, "縮小之後原圖沒留著，再放大就糊了");
        var source = layer.ValidPixelSource!;
        var place = source.Matrix.MapRect(SKRect.Create(photo.X, photo.Y, W, H));
        place.Offset(layer.Offset.X - source.BaseOffset.X, layer.Offset.Y - source.BaseOffset.Y);
        return place;
    }

    private static byte[] Pixels(RasterLayer layer, SKRectI area)
    {
        var bytes = new byte[area.Width * area.Height * 4];
        unsafe
        {
            fixed (byte* p = bytes) layer.Surface.CopyTo(area, (IntPtr)p, area.Width * 4);
        }
        return bytes;
    }

    // ---- 準不準 ----

    public static TheoryData<float, Finish, bool> Scenes()
    {
        var scenes = new TheoryData<float, Finish, bool>();
        var trimmed = false;
        foreach (var scale in new[] { 0.15f, 0.37f, 0.8f, 1f, 1.7f })
        foreach (var finish in Enum.GetValues<Finish>())
            scenes.Add(scale, finish, trimmed = !trimmed);
        return scenes;
    }

    /// <param name="trimmed">去背軟體把透明邊裁掉了，圖的尺寸跟原圖不同。</param>
    [Theory]
    [MemberData(nameof(Scenes))]
    public void CutOut_LandsOnTheScaledPhoto(float scale, Finish finish, bool trimmed)
    {
        using var whole = AlignScene.CutOut(Photo, 3, out var box);
        using var cut = AlignScene.Crop(whole, trimmed ? box : All);
        var place = SKRect.Create(37.4f, 21.7f, W * scale, H * scale);
        var subject = Inside(place, box);
        using var plain = AlignScene.Place(Photo, Math.Max(1000, (int)place.Right + 40), Math.Max(700, (int)place.Bottom + 40),
            place, finish == Finish.Plain ? null : canvas => AlignScene.Cover(canvas, subject, 5));
        using var regraded = finish == Finish.Regraded ? AlignScene.Regrade(plain, 0.7f, 0.1f, 60) : null;
        using var session = AlignScene.Open(regraded ?? plain);
        Paste(session, cut);

        Assert.True(Align(session), "下面明明有這張圖");

        Near(trimmed ? subject : place, session.Floating!.TargetRect, 1);
    }

    /// <summary>下面那層還留著縮放前的原圖：答案就是照它的矩陣擺，上面蓋了什麼都不影響。</summary>
    /// <param name="pasted">貼上來縮小之後落地的（最常見的做法），否則是整層自由變形。</param>
    [Theory]
    [InlineData(0.15f, false)]
    [InlineData(0.37f, true)]
    [InlineData(1.7f, false)]
    public void KnownOriginal_IsFollowedExactly(float scale, bool pasted)
    {
        var place = SKRect.Create(37.4f, 21.7f, W * scale, H * scale);
        using var session = pasted
            ? new EditorSession(new Document(W, H))
            : AlignScene.Open(Photo);
        var document = session.Document;
        if (pasted)
        {
            var layer = new RasterLayer { Name = "相片" };
            lock (document.SyncRoot)
            {
                document.Root.Add(layer);
                document.ActiveLayer = layer;
            }
            Paste(session, Photo);
            session.Floating!.TargetRect = place;
            session.CommitFloating();
        }
        else
        {
            session.BeginTransform()!.TargetRect = place;
            session.CommitTransform();
        }
        var note = new RasterLayer { Name = "蓋住主體的色塊" };
        lock (document.SyncRoot)
        {
            document.Root.Add(note);
            note.Surface.Fill(SKRectI.Round(Inside(place, new SKRectI(300, 200, 700, 400))), SKColors.Orange);
            document.ActiveLayer = note;
        }
        using var cut = AlignScene.CutOut(Photo, 3, out _);
        Paste(session, cut);

        Assert.True(Align(session), "下面明明有這張圖");

        Near(place, session.Floating!.TargetRect, 0.05);
    }

    /// <summary>沒縮放過的，落在整數像素上：逐位元搬移，不會因為差 0.01 個像素就重取樣變糊。</summary>
    [Fact]
    public void UnscaledPhoto_LandsOnWholePixels()
    {
        using var below = AlignScene.Place(Photo, 1300, 800, SKRect.Create(43, 21, W, H));
        using var whole = AlignScene.CutOut(Photo, 3, out var box);
        using var cut = AlignScene.Crop(whole, box);
        using var session = AlignScene.Open(below);
        Paste(session, cut);

        Assert.True(Align(session), "下面明明有這張圖");

        Assert.Equal(SKRect.Create(43 + box.Left, 21 + box.Top, box.Width, box.Height), session.Floating!.TargetRect);
    }

    /// <summary>照片收在半透明的群組裡、圖層又搬過，看得到的位置才算數。</summary>
    /// <param name="backed">底下墊著不透明的白底；沒有的話，照片在畫面上就是半透明的。</param>
    [Theory]
    [InlineData(true, 0.6f)]
    [InlineData(false, 0.6f)]
    [InlineData(false, 0.3f)]
    public void PhotoInsideAGroup_IsFoundWhereItShows(bool backed, float opacity)
    {
        using var session = new EditorSession(backed
            ? ImageCodec.CreateBlankDocument(1000, 700, SKColors.White)
            : new Document(1000, 700));
        var document = session.Document;
        using var scaled = AlignScene.Place(Photo, 700, 450, SKRect.Create(10.3f, 5.6f, W * 0.5f, H * 0.5f));
        var layer = AlignScene.AddLayer(document, scaled, SKPointI.Empty);
        var front = new RasterLayer { Name = "上層" };
        lock (document.SyncRoot)
        {
            document.Root.Remove(layer);
            var group = new GroupLayer { Name = "群組", Opacity = opacity };
            document.Root.Add(group);
            group.Add(layer);
            layer.Offset = new SKPointI(120, 70);
            document.Root.Add(front);
            document.ActiveLayer = front;
        }
        using var cut = AlignScene.CutOut(Photo, 3, out _);
        Paste(session, cut);

        Assert.True(Align(session), "下面明明有這張圖，只是半透明");

        Near(SKRect.Create(130.3f, 75.6f, W * 0.5f, H * 0.5f), session.Floating!.TargetRect, 1);
    }

    /// <summary>
    /// 同一張照片下面有兩份：放大墊底的那份留著原圖，疊在它上面、原尺寸的那份沒有。要對到上面那份 ——
    /// 認出原圖就收工的話會疊到背後去，跟使用者看著的那張完全對不上。
    /// </summary>
    [Theory]
    [InlineData(180, 120)]  // 背後那份的主體被上面那份擋住
    [InlineData(1000, 300)] // 背後那份的主體也看得見
    public void SamePhotoTwice_TheUpperOneCounts(int x, int y)
    {
        using var session = OpenScaled(Photo, SKRect.Create(-20, -10, W * 1.3f, H * 1.3f), 2200, 1100);
        AddOnTop(session, Photo, new SKPointI(x, y));
        using var cut = AlignScene.CutOut(Photo, 3, out _);
        Paste(session, cut);

        Assert.True(Align(session), "下面明明有這張圖");

        Assert.Equal(SKRect.Create(x, y, W, H), session.Floating!.TargetRect);
    }

    /// <summary>
    /// 下面那層留著原圖，上面這張卻不知道原本整張多大（已經是圖層，或去背軟體裁掉了透明邊）：
    /// 照樣要用得上原圖。縮得很小、主體又被蓋掉大半的時候，看得見的部分根本認不出來，只剩原圖可以比。
    /// </summary>
    [Theory]
    [InlineData(0.15f, true, true)]
    [InlineData(0.15f, true, false)]
    [InlineData(0.37f, false, true)]
    [InlineData(1.7f, false, false)]
    public void KnownOriginal_HelpsWithoutTheFullSize(float scale, bool covered, bool layer)
    {
        var place = SKRect.Create(37.4f, 21.7f, W * scale, H * scale);
        using var session = OpenScaled(Photo, place);
        using var whole = AlignScene.CutOut(Photo, 3, out var box);
        if (covered)
        {
            var hidden = new SKRectI(box.Left - 20, box.Top + box.Height / 4, box.Right + 20, box.Bottom + 20);
            var note = AddOnTop(session);
            lock (session.Document.SyncRoot) note.Surface.Fill(SKRectI.Round(Inside(place, hidden)), SKColors.Orange);
        }

        if (layer)
        {
            var photo = new SKPointI(15, 8);
            var subject = AddOnTop(session, whole, photo);
            Assert.True(Align(session), "下面那層留著的原圖明明是同一張");
            Near(place, PlaceOf(subject, photo), 0.5);
        }
        else
        {
            using var cut = AlignScene.Crop(whole, box);
            Paste(session, cut);
            Assert.True(Align(session), "下面那層留著的原圖明明是同一張");
            Near(Inside(place, box), session.Floating!.TargetRect, 0.5);
        }
    }

    // ---- 找不到就不動 ----

    /// <param name="original">下面那層留著縮放前的原圖：最後會連原圖也找一遍，一樣不能亂認。</param>
    [Theory]
    [InlineData(11, false)]
    [InlineData(12, false)]
    [InlineData(13, true)]
    [InlineData(14, true)]
    public void UnrelatedPhoto_IsReportedAndNothingMoves(int seed, bool original)
    {
        using var other = AlignScene.Photo(W, H, seed);
        using var cut = AlignScene.CutOut(Photo, seed, out _);
        using var session = original
            ? OpenScaled(other, SKRect.Create(40, 30, W * 0.6f, H * 0.6f))
            : AlignScene.Open(other);
        Paste(session, cut);
        var before = session.Floating!.TargetRect;

        Assert.False(Align(session));

        Assert.Equal(before, session.Floating!.TargetRect);
    }

    /// <summary>平塗、條紋、格子：答案不存在或不只一個，算得完、不亂放到天邊就好。</summary>
    [Fact]
    public void DegenerateImages_AreHandled()
    {
        using var flat = new SKBitmap(new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul));
        flat.Erase(SKColors.SteelBlue);
        using var stripes = flat.Copy();
        using var checks = flat.Copy();
        using (SKCanvas onStripes = new(stripes), onChecks = new(checks))
        using (var paint = new SKPaint { Color = SKColors.Bisque })
        {
            for (var x = 0; x < W; x += 40) onStripes.DrawRect(x, 0, 20, H, paint);
            for (var y = 0; y < H; y += 20)
            for (var x = y / 20 % 2 * 20; x < W; x += 40) onChecks.DrawRect(x, y, 20, 20, paint);
        }

        foreach (var top in new[] { flat, stripes, checks })
        {
            using var cut = AlignScene.CutOut(top, 3, out _);
            foreach (var below in new[] { stripes, checks, Photo })
            {
                using var session = AlignScene.Open(below);
                Paste(session, cut);
                var before = session.Floating!.TargetRect;
                var found = Align(session);
                var after = session.Floating!.TargetRect;
                if (ReferenceEquals(top, flat)) Assert.False(found);
                if (!found) Assert.Equal(before, after);
                else Assert.True(after is { Width: > 10, Height: > 10 } && after.IntersectsWith(All), $"放到 {after} 去了");
            }
        }
    }

    // ---- 編輯流程 ----

    [Fact]
    public void Floating_OnlyItsPlaceChanges()
    {
        using var below = AlignScene.Place(Photo, 1000, 700, SKRect.Create(80.5f, 40.2f, W * 0.6f, H * 0.6f));
        using var cut = AlignScene.CutOut(Photo, 3, out _);
        using var session = AlignScene.Open(below);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        var area = session.Document.Bounds;
        var pixels = Pixels(layer, area);
        Paste(session, cut);
        var floating = session.Floating;

        Assert.True(AutoAlign.CanAlignPasted(session));
        Assert.True(Align(session));

        Assert.Same(floating, session.Floating); // 還浮動著：可以微調，也可以 Esc
        Assert.Empty(session.History.UndoStack);
        session.CancelFloating();
        Assert.Equal(pixels, Pixels(layer, area));
    }

    /// <summary>還在算就按了 Esc：像素的主人已經放手，背景仍要讀得到，算完也不能再動任何東西。</summary>
    [Fact]
    public void CancelledWhileRunning_IsHarmless()
    {
        using var below = AlignScene.Place(Photo, 1000, 700, SKRect.Create(80.5f, 40.2f, W * 0.6f, H * 0.6f));
        using var cut = AlignScene.CutOut(Photo, 3, out _);
        using var session = AlignScene.Open(below);
        Paste(session, cut);
        using var align = AutoAlign.Begin(session, out _);

        session.CancelFloating();
        align!.Run();

        Assert.False(align.Land());
        Assert.Null(session.Floating);
        Assert.Empty(session.History.UndoStack);
    }

    [Fact]
    public void Layer_IsAlignedInOneUndoStep_AndKeepsItsFullResolution()
    {
        var place = SKRect.Create(80.5f, 40.2f, W * 0.3f, H * 0.3f);
        using var below = AlignScene.Place(Photo, 1000, 700, place);
        using var cut = AlignScene.CutOut(Photo, 3, out var box);
        using var session = AlignScene.Open(below);
        var document = session.Document;
        var layer = AlignScene.AddLayer(document, cut, new SKPointI(15, 8));
        lock (document.SyncRoot) document.ActiveLayer = layer;
        var area = new SKRectI(0, 0, W + 20, H + 20);
        var pixels = Pixels(layer, area);

        Assert.True(Align(session));

        Assert.Equal("自動對位", session.History.UndoLabel);
        Assert.Single(session.History.UndoStack);
        Assert.Null(session.Transform);
        Near(Inside(place, box), Shown(), 3); // 看得見的邊：柔邊與取整各差一點
        Near(place, PlaceOf(layer, new SKPointI(15, 8)), 1);
        Assert.True(layer.ValidPixelSource!.Pixels.Width >= box.Width - 10, "留著的不是縮小之前的原圖");

        Assert.True(session.Undo());
        Assert.Equal(pixels, Pixels(layer, area));
        Assert.Equal(SKPointI.Empty, layer.Offset);
        Assert.True(session.Redo());
        Near(Inside(place, box), Shown(), 3);

        SKRect Shown()
        {
            var bounds = layer.Surface.ExactContentBounds();
            bounds.Offset(layer.Offset);
            return bounds;
        }
    }

    /// <summary>
    /// 圖層版最常見的順序：貼上、自己縮小試著對、落地，對不準才用選單。要從圖層留著的原圖重新取樣；
    /// 圖層上還有選取框的話（貼上後按過複製）要在同一步收掉，不然接著一動就只提起落在舊框裡的那一塊，主體被撕成兩半。
    /// </summary>
    [Fact]
    public void LayerShrunkByHand_IsAlignedFromItsOriginal_AndStaysInOnePiece()
    {
        var place = SKRect.Create(80.5f, 40.2f, W * 0.45f, H * 0.45f);
        using var session = OpenScaled(Photo, place);
        var layer = AddOnTop(session);
        using var cut = AlignScene.CutOut(Photo, 3, out _);
        Paste(session, cut);
        var photo = new SKPointI(10, 10); // 貼在這裡
        session.Floating!.TargetRect = SKRect.Create(300, 200, W * 0.3f, H * 0.3f);
        session.CommitFloating(keepPastedSelection: true);
        lock (session.Document.SyncRoot) layer.Offset = new SKPointI(-60, 35);
        var start = PlaceOf(layer, photo);
        var pixels = Pixels(layer, All);
        var selection = session.Selection;
        Assert.True(selection != null, "前提不成立：選取框該留著");
        var steps = session.History.UndoStack.Count;

        Assert.True(Align(session), "下面明明有這張圖");

        Assert.Equal(steps + 1, session.History.UndoStack.Count);
        Near(place, PlaceOf(layer, photo), 0.05);
        Assert.Null(session.Selection);
        Assert.True(MoveTool.Nudge(session, 7, -3));
        Assert.True(session.Floating == null, "只提起了一塊，不是整層一起動");
        Near(SKRect.Create(place.Left + 7, place.Top - 3, place.Width, place.Height), PlaceOf(layer, photo), 0.05);

        Assert.True(session.Undo()); // 微調
        Assert.True(session.Undo()); // 自動對位
        Near(start, PlaceOf(layer, photo), 0);
        Assert.Equal(pixels, Pixels(layer, All));
        Assert.Same(selection, session.Selection);
        Assert.True(session.Redo());
        Near(place, PlaceOf(layer, photo), 0.05);
        Assert.Null(session.Selection);
    }

    [Fact]
    public void WhatCannotBeAligned_IsRefusedWithAReason()
    {
        static void Refused(EditorSession session)
        {
            Assert.Null(AutoAlign.Begin(session, out var reason));
            Assert.NotEmpty(reason);
            Assert.False(AutoAlign.CanAlignPasted(session));
        }

        using var session = AlignScene.Open(Photo);
        var document = session.Document;
        Refused(session); // 下面什麼都沒有

        var text = new RasterLayer { Name = "文字" };
        var group = new GroupLayer { Name = "群組" };
        var empty = new RasterLayer { Name = "空的" };
        lock (document.SyncRoot)
        {
            foreach (LayerNode node in new LayerNode[] { text, group, empty }) document.Root.Add(node);
            text.AddElement(new TextElement { Text = "字", Position = new SKPoint(100, 100), FontSize = 40 });
        }
        foreach (LayerNode node in new LayerNode[] { text, group, empty })
        {
            lock (document.SyncRoot) document.ActiveLayer = node;
            Refused(session);
        }

        using var cut = AlignScene.CutOut(Photo, 3, out _);
        lock (document.SyncRoot)
        {
            document.ActiveLayer = empty;
            document.Root.Children[0].IsVisible = false;
        }
        Paste(session, cut);
        Refused(session); // 照片那層看不見

        using var blank = new EditorSession(ImageCodec.CreateBlankDocument(1000, 700, SKColors.White));
        Paste(blank, cut);
        Refused(blank); // 空白畫布不算影像
    }

    // ---- 底層的運算 ----

    [Fact]
    public void Fft_MatchesTheDefinition()
    {
        const int N = 16, Columns = 8;
        var random = new Random(4);
        float[] re = new float[N * N], im = new float[N * N];
        for (var y = 0; y < N; y++)
        for (var x = 0; x < Columns; x++)
            (re[y * N + x], im[y * N + x]) = (random.NextSingle(), random.NextSingle());

        var expected = new System.Numerics.Complex[N * N];
        for (var v = 0; v < N; v++)
        for (var u = 0; u < N; u++)
        for (var y = 0; y < N; y++)
        for (var x = 0; x < Columns; x++)
            expected[v * N + u] += new System.Numerics.Complex(re[y * N + x], im[y * N + x]) *
                                   System.Numerics.Complex.FromPolarCoordinates(1, -2 * Math.PI * (u * x + v * y) / N);
        float[] startRe = [.. re], startIm = [.. im];

        AutoAlignFft.Transform(re, im, N, Columns, inverse: false);
        for (var v = 0; v < N; v++)
        for (var u = 0; u < N; u++) // 輸出的列與行是對調的
        {
            Assert.Equal(expected[v * N + u].Real, re[u * N + v], 1e-3);
            Assert.Equal(expected[v * N + u].Imaginary, im[u * N + v], 1e-3);
        }

        AutoAlignFft.Transform(re, im, N, N, inverse: true);
        for (var i = 0; i < N * N; i++)
        {
            Assert.Equal(startRe[i] * N * N, re[i], 1e-2);
            Assert.Equal(startIm[i] * N * N, im[i], 1e-2);
        }
    }

    /// <summary>直接從 tile 縮小＝每 factor×factor 個像素的平均；範圍外當透明。</summary>
    [Fact]
    public void ShrinkingTiles_IsTheBlockAverage()
    {
        const int Factor = 3;
        using var surface = new TileSurface();
        using (var pixels = Photo.PeekPixels()) surface.CopyFrom(pixels, new SKPointI(-40, 90));
        using var tiles = surface.Snapshot();
        var offset = new SKPointI(7, -13);
        var area = new SKRectI(-50, 60, 350, 361);

        using var small = AlignImage.Shrink(AlignImage.Rows(tiles, offset), area, Factor);

        for (var y = 0; y < small.Height; y += 7)
        for (var x = 0; x < small.Width; x++)
        {
            double b = 0, g = 0, r = 0, a = 0;
            for (var j = 0; j < Factor; j++)
            for (var i = 0; i < Factor; i++)
            {
                int docX = area.Left + x * Factor + i, docY = area.Top + y * Factor + j;
                int px = docX - offset.X + 40, py = docY - offset.Y - 90;
                if (docX >= area.Right || docY >= area.Bottom || !All.Contains(px, py)) continue;
                var c = Photo.GetPixel(px, py); // 照片不透明，premul 與否都一樣
                (b, g, r, a) = (b + c.Blue, g + c.Green, r + c.Red, a + c.Alpha);
            }
            var actual = small.GetPixel(x, y);
            if (actual.Alpha == 255) Assert.InRange(Math.Abs(g / (Factor * Factor) - actual.Green), 0, 0.51);
            Assert.InRange(Math.Abs(a / (Factor * Factor) - actual.Alpha), 0, 0.51);
        }
    }
}
