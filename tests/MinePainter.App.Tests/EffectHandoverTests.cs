using Avalonia.Input;
using MinePainter.App.Rendering;
using MinePainter.App.Views;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 圖層（或它的群組）有外框、陰影時改內容：效果在背景重算，算好之前套過效果的那一份還是舊的，中間還會先來一張預覽。
/// 不論算到哪裡，畫面上的內容都要剛好一份、在對的地方 —— 少了是整塊不見，多了是舊的還留著。
/// 合成器的 worker 停掉了，效果什麼時候算好由測試決定。
/// </summary>
public sealed class EffectHandoverTests : IDisposable
{
    private static readonly SKRectI Home = new(100, 100, 160, 160);
    private static readonly SKRectI Midway = new(200, 170, 260, 230);
    private static readonly SKRectI Away = new(300, 240, 360, 300);
    private static readonly SKRectI Blind = new(330, 250, 350, 270); // 在 Away 裡，被上面那一層擋住

    /// <summary>手勢的途中，背景剛好做到哪裡。</summary>
    public enum Background { 還沒動, 預覽到了, 算好了 }

    private readonly FrameStage _stage = new();

    public void Dispose() => _stage.Dispose();

    /// <summary>
    /// 白底上一個群組，裡面一層紅方塊。黑外框掛在群組（<paramref name="onGroup"/>）或那一層上；
    /// <paramref name="covered"/>＝上面還有一層，擋住目的地的一小塊。
    /// </summary>
    private static EditorSession Open(bool onGroup, bool covered, bool element = false, bool empty = false, byte alpha = 255)
    {
        var red = SKColors.Red.WithAlpha(alpha);
        var doc = ImageCodec.CreateBlankDocument(FrameStage.Width, FrameStage.Height, SKColors.White);
        var group = new GroupLayer();
        var layer = new RasterLayer();
        if (element) layer.AddElement(Square(Home, red));
        else if (!empty) layer.Surface.Fill(Home, red);
        LayerNode framed = onGroup ? group : layer;
        framed.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 6 })]);
        lock (doc.SyncRoot)
        {
            doc.Root.Add(group);
            group.Add(layer);
            if (covered)
            {
                var above = new RasterLayer();
                above.Surface.Fill(Blind, SKColors.Blue);
                doc.Root.Add(above);
            }
            doc.ActiveLayer = layer;
        }
        var session = FrameStage.Open(doc);
        session.ActiveTool = session.Move;
        LayerEffectRenderer.RenderAllNow(doc);
        return session;
    }

    private static PathElement Square(SKRectI at, SKColor color)
    {
        using var path = new SKPath();
        path.AddRect(at);
        return new PathElement { Color = color, Contours = PathElement.ContoursFrom(path, p => p) };
    }

    private static SKPoint Center(SKRectI rect) => new(rect.MidX, rect.MidY);

    private static void Select(EditorSession session, SKRectI rect)
    {
        using var path = new SKPath();
        path.AddRect(rect);
        SelectionCommands.SetSelection(session, SelectionMask.FromPath(path, session.Document.Bounds), "選取");
    }

    private static void Press(EditorSession session, SKPoint at) => session.Move.OnPointerDown(new ToolPointerEvent(at, 1f), session);
    private static void Drag(EditorSession session, SKPoint at) => session.Move.OnPointerMove(new ToolPointerEvent(at, 1f), session);
    private static void Release(EditorSession session, SKPoint at) => session.Move.OnPointerUp(new ToolPointerEvent(at, 1f), session);

    /// <summary>介面的一輪：收殘影、畫一幀。</summary>
    private uint[] Frame(EditorSession session)
    {
        session.CollectOverlayGhost();
        return _stage.Frame(session, ViewportTransform.Identity);
    }

    private static void CatchUp(EditorSession session, Background background)
    {
        if (background == Background.預覽到了)
        {
            foreach (var layer in session.Document.Descendants()) layer.FxCache.Speed = (15, 0); // 一律畫原寸的，不看機器快慢
            while (LayerEffectRenderer.RenderProxy(session.Document, session.Document.Bounds, 0)) { }
        }
        if (background == Background.算好了) LayerEffectRenderer.RenderAllNow(session.Document);
    }

    /// <summary>畫面上的紅色剛好就是 <paramref name="places"/>，扣掉被上面擋住的。</summary>
    private void Shows(EditorSession session, string when, params SKRectI[] places)
    {
        var frame = Frame(session);
        var covered = session.Document.Root.Children.Count > 2;
        int missing = 0, extra = 0;
        for (var i = 0; i < frame.Length; i++)
        {
            int x = i % FrameStage.Width, y = i / FrameStage.Width;
            var wanted = false;
            foreach (var place in places) wanted |= place.Contains(x, y);
            wanted &= !(covered && Blind.Contains(x, y));
            var shown = FrameStage.Difference(frame[i], (uint)SKColors.Red) <= 8;
            if (wanted && !shown) missing++;
            if (shown && !wanted) extra++;
        }
        Assert.True(missing + extra == 0, $"{when}：該有的少了 {missing} 個像素，不該有的多了 {extra} 個");
    }

    /// <summary>手勢中的一刻；背景剛好在這時追上來（<paramref name="background"/>）的話，追上前後都要對。</summary>
    private void During(EditorSession session, Background background, string when, SKRectI place)
    {
        Shows(session, when, place);
        if (background == Background.還沒動) return;
        CatchUp(session, background);
        Shows(session, $"{when}，{background}", place);
    }

    /// <summary>放下之後先來預覽、再算好：東西一直在那裡，算好了殘影收掉、外框也回來了。</summary>
    private void Settles(EditorSession session, params SKRectI[] places)
    {
        CatchUp(session, Background.預覽到了);
        Shows(session, "放下之後預覽先到", places);
        CatchUp(session, Background.算好了);
        Shows(session, "放下之後效果算好了", places);
        Assert.Null(session.Ghost);
        var frame = _stage.Frame(session, ViewportTransform.Identity);
        foreach (var place in places)
            Assert.Equal((uint)SKColors.Black, frame[place.MidY * FrameStage.Width + place.Left - 3]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void 搬動選取的內容_放下或取消都剛好一份(bool onGroup, bool covered)
    {
        foreach (var background in Enum.GetValues<Background>())
        foreach (var land in new[] { false, true })
        {
            using var session = Open(onGroup, covered);
            Select(session, Home);
            Assert.NotNull(session.LiftSelection());
            During(session, background, "剛提起", Home);
            session.Floating!.TargetRect = Away;
            During(session, background, "搬動中", Away);
            if (land) session.CommitFloating();
            else session.CancelFloating();
            var place = land ? Away : Home;
            Shows(session, land ? "剛落地" : "剛取消", place);
            Settles(session, place);
        }
    }

    [Fact]
    public void 只提起一半_另一半留在原處()
    {
        SKRectI left = new(100, 100, 130, 160), right = new(130, 100, 160, 160), moved = new(300, 240, 330, 300);
        using var session = Open(onGroup: false, covered: false);
        Select(session, left);
        Assert.NotNull(session.LiftSelection());
        session.Floating!.TargetRect = moved;
        Shows(session, "搬動中", right, moved);
        session.CommitFloating();
        Shows(session, "剛落地", right, moved);
        Settles(session, right, moved);
    }

    [Theory]
    [InlineData(false, Background.還沒動)]
    [InlineData(false, Background.預覽到了)]
    [InlineData(true, Background.還沒動)]
    [InlineData(true, Background.預覽到了)]
    public void 剛落地就接著搬_一樣剛好一份(bool wholeLayer, Background background)
    {
        using var session = Open(onGroup: false, covered: true);
        Select(session, Home);
        Assert.NotNull(session.LiftSelection());
        session.Floating!.TargetRect = Midway;
        session.CommitFloating();
        During(session, background, "剛落地", Midway);
        if (wholeLayer)
        {
            SelectionCommands.SetSelection(session, null, "取消選取");
            Press(session, Center(Midway));
            Drag(session, Center(Away));
        }
        else
        {
            Assert.NotNull(session.LiftSelection());
            session.Floating!.TargetRect = Away;
        }
        Shows(session, "接著搬", Away);
        if (wholeLayer) Release(session, Center(Away));
        else session.CommitFloating();
        Shows(session, "又落地", Away);
        Settles(session, Away);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void 貼上的內容_搬動中與落地後都看得到(bool onGroup, bool covered)
    {
        foreach (var background in Enum.GetValues<Background>())
        {
            using var session = Open(onGroup, covered, empty: true);
            using var bitmap = new SKBitmap(new SKImageInfo(Home.Width, Home.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            bitmap.Erase(SKColors.Red);
            Assert.True(session.PasteImage(SKImage.FromBitmap(bitmap), new SKPointI(Home.Left, Home.Top)));
            During(session, background, "剛貼上", Home);
            session.Floating!.TargetRect = Away;
            During(session, background, "搬動中", Away);
            session.CommitFloating();
            Shows(session, "剛落地", Away);
            Settles(session, Away);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void 拖曳物件_過程中與放開後都剛好一份(bool onGroup, bool covered)
    {
        foreach (var background in Enum.GetValues<Background>())
        {
            using var session = Open(onGroup, covered, element: true);
            var layer = (RasterLayer)session.Document.ActiveLayer!;
            session.SelectedElement = (layer.Id, layer.Elements[0].Id);
            Press(session, Center(Home));
            Assert.NotNull(session.ElementOverlay);
            During(session, background, "按下", Home);
            Drag(session, Center(Away));
            During(session, background, "拖曳中", Away);
            Release(session, Center(Away));
            Shows(session, "剛放開", Away);
            Settles(session, Away);
        }
    }

    [Theory]
    [InlineData("像素圖層")]
    [InlineData("物件圖層")]
    [InlineData("群組")]
    [InlineData("變形框")]
    public void 拖整層_過程中與放開後都剛好一份(string what)
    {
        foreach (var onGroup in new[] { false, true })
        foreach (var covered in new[] { false, true })
        foreach (var background in Enum.GetValues<Background>())
        {
            using var session = Open(onGroup, covered, element: what == "物件圖層");
            var doc = session.Document;
            if (what == "變形框") Assert.NotNull(session.BeginTransform());
            if (what == "群組")
            {
                lock (doc.SyncRoot)
                {
                    var group = doc.ActiveLayer!.Parent!;
                    group.Add(new RasterLayer()); // 不只一層就沒有單層的快路徑
                    doc.ActiveLayer = group;
                }
                LayerEffectRenderer.RenderAllNow(doc);
            }
            // 點在物件上會變成拖那個物件，所以物件圖層從空白處拖
            var grab = what == "物件圖層" ? new SKPoint(420, 60) : Center(Home);
            SKPoint At(SKRectI place) => new(grab.X + place.Left - Home.Left, grab.Y + place.Top - Home.Top);

            Press(session, At(Home));
            During(session, background, $"{what}：按下", Home);
            Drag(session, At(Midway));
            During(session, background, $"{what}：拖到一半", Midway);
            Drag(session, At(Away));
            During(session, background, $"{what}：拖到定位", Away);
            Release(session, At(Away));
            During(session, background, $"{what}：剛放開", Away);
            session.CommitTransform();
            Shows(session, $"{what}：落地", Away);
            Settles(session, Away);
        }
    }

    /// <summary>覆疊要頂到每一層的效果都算好才整批收掉。先算好的那一層不能又退回覆疊裡沒有外框的樣子。</summary>
    [Fact]
    public void 兩層一起放大_先算好的那層外框就留著()
    {
        using var session = Open(onGroup: false, covered: false);
        var doc = session.Document;
        var first = (RasterLayer)doc.ActiveLayer!;
        var second = new RasterLayer();
        second.Surface.Fill(Midway, SKColors.Blue);
        second.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 6 })]);
        lock (doc.SyncRoot)
        {
            first.Parent!.Add(second);
            doc.ActiveLayer = first.Parent;
        }
        LayerEffectRenderer.RenderAllNow(doc);

        var transform = session.BeginTransform()!;
        var from = transform.SourceRect;
        transform.BeginGesturePreview(session.LiveElementRendering);
        transform.TargetRect = SKRect.Create(from.Left, from.Top, from.Width * 1.5f, from.Height * 1.5f);
        transform.Apply(preview: true);
        transform.EndGesture();
        var edge = (int)(from.Left + (Home.Left - from.Left) * 1.5f) - 3; // 外框那一圈的中間
        Assert.Equal((uint)SKColors.White, Edge());

        LayerEffectRenderer.RenderLayerNow(doc, first);
        Assert.False(second.FxCache.UpToDate, "前提：另一層還在算");
        Assert.Equal((uint)SKColors.Black, Edge());
        LayerEffectRenderer.RenderAllNow(doc);
        Assert.Equal((uint)SKColors.Black, Edge());

        uint Edge() => Frame(session)[Home.MidY * FrameStage.Width + edge];
    }

    /// <summary>只點一下的照舊等整組算好，外框才不會閃一下；按著不放的追不上，跟拖曳一樣逐層畫。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 在有效果的群組裡按住方向鍵_東西跟著走(bool box)
    {
        using var session = Open(onGroup: true, covered: false);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        if (box) Assert.NotNull(session.BeginTransform());
        var before = Frame(session);
        var nudge = new CanvasNudgeController();
        nudge.Begin(session, Key.Right, shift: false);
        nudge.Step(session, .016, () => { });
        Assert.Equal(1, layer.Offset.X);
        FrameStage.Same(before, Frame(session));

        nudge.Step(session, .4, () => { });
        Assert.True(layer.Offset.X > 10, "前提：滑行了一段");
        Shows(session, "滑行中", Moved());
        CatchUp(session, Background.算好了);
        Shows(session, "滑行中，剛好算好", Moved());
        nudge.Step(session, .1, () => { });
        Shows(session, "繼續滑行", Moved());
        nudge.End(Key.Right);
        nudge.Step(session, .016, () => { });
        Assert.Empty(session.DraggedLayers);
        Shows(session, "剛放開", Moved());
        Settles(session, Moved());

        SKRectI Moved() => SKRectI.Create(Home.Left + layer.Offset.X, Home.Top, Home.Width, Home.Height);
    }

    /// <summary>選中的文字就是整層：按住方向鍵是搬整層，外框原封不動地跟著走，不必每一步重算。</summary>
    [Fact]
    public void 按住方向鍵搬有外框的物件_外框不重算()
    {
        using var session = Open(onGroup: false, covered: false, element: true);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        session.SelectedElement = (layer.Id, layer.Elements[0].Id);
        var nudge = new CanvasNudgeController();
        nudge.Begin(session, Key.Right, shift: false);
        nudge.Step(session, .4, () => { });
        Assert.True(layer.Offset.X > 10, "前提：滑行了一段");
        Assert.True(layer.FxCache.UpToDate, "外框又要重算");
        nudge.End(Key.Right);
        nudge.Step(session, .016, () => { });
        Settles(session, SKRectI.Create(Home.Left + layer.Offset.X, Home.Top, Home.Width, Home.Height));
        Assert.Single(session.History.UndoStack);
        session.Undo();
        Settles(session, Home);
    }

    /// <summary>
    /// 復原之後同一條調色會有兩份一樣的參數（效果快取裡的、圖層上的），畫筆劃的那一幀兩份都會問到：
    /// 後問的那次不能把前面已經交給畫面的濾鏡收掉。
    /// </summary>
    [Fact]
    public void 同一條調色有兩份一樣的參數_畫一筆別的地方不變色()
    {
        using var session = Open(onGroup: false, covered: false);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        var hue = LayerEffect.Create(new AdjustmentEffect(new HueSaturationAdjustment(Hue: 100)));
        lock (session.Document.SyncRoot)
        {
            layer.SetEffects([.. layer.Effects, hue]);
            layer.SetEffects([layer.Effects[0], hue with { Effect = new AdjustmentEffect(new HueSaturationAdjustment(Hue: 100)) }]);
        }
        Assert.NotNull(layer.FxCache.PendingAdjustment);
        var before = Frame(session);
        Draw(session, session.Brush, 400);
        FrameStage.Same(before, Frame(session), 1, i => Math.Abs(i / FrameStage.Width - 400) > 20);
        Lift(session, session.Brush, 400);
    }

    /// <summary>外框、模糊可以等放下再說；調過的顏色一拖就跳回原本的、放下又變回來，就很醒目。</summary>
    [Theory]
    [InlineData("變形", false)]
    [InlineData("變形", true)]
    [InlineData("搬動選取", false)]
    [InlineData("搬動選取", true)]
    [InlineData("筆刷", false)]
    [InlineData("筆刷", true)]
    public void 調過色的圖層與群組_手勢中與剛放開都是調過的顏色(string what, bool onGroup)
    {
        using var session = Open(onGroup, covered: false);
        var layer = session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot)
            (onGroup ? layer.Parent! : layer).SetEffects(
            [
                LayerEffect.Create(new AdjustmentEffect(new InvertAdjustment())),
                LayerEffect.Create(new ObjectOutlineEffect { Width = 6 }),
                LayerEffect.Create(new AdjustmentEffect(new HueSaturationAdjustment(Hue: 100))),
            ]);
        LayerEffectRenderer.RenderAllNow(session.Document);
        var color = At(Center(Home));
        Assert.True(FrameStage.Difference(color, (uint)SKColors.Red) > 100, "前提：調過色的看得出來");

        var spot = Center(Away);
        switch (what)
        {
            case "變形":
                var transform = session.BeginTransform()!;
                transform.BeginGesturePreview(session.LiveElementRendering);
                transform.TargetRect = new SKRect(Away.Left, Away.Top, Away.Right + 30, Away.Bottom + 30);
                transform.Apply(preview: true);
                Stays("拖曳中");
                transform.EndGesture();
                Stays("剛放開");
                session.CommitTransform();
                break;
            case "搬動選取":
                Select(session, Home);
                Assert.NotNull(session.LiftSelection());
                session.Floating!.TargetRect = Away;
                Stays("搬動中");
                session.CommitFloating();
                break;
            case "筆刷":
                spot = new SKPoint(150, Away.MidY);
                session.Foreground = SKColors.Red;
                Draw(session, session.Brush, spot.Y, opacity: 1);
                Stays("畫到一半");
                Lift(session, session.Brush, spot.Y);
                break;
        }
        Stays("落地");
        CatchUp(session, Background.預覽到了);
        Stays("預覽到了");
        CatchUp(session, Background.算好了);
        Stays("算好了");

        uint At(SKPoint point) => Frame(session)[(int)point.Y * FrameStage.Width + (int)point.X];
        void Stays(string when) =>
            Assert.True(FrameStage.Difference(color, At(spot)) <= 3, $"{when}：該是 {color:X8}，實際 {At(spot):X8}");
    }

    /// <summary>
    /// 文字圖層上補過幾筆：變形中像素是一張跟著走的圖，物件另外畫在它上面，兩樣都要在、都是調過的顏色。
    /// 連同一層只有物件的（<paramref name="withAnother"/>）：那一層由快照代表，不能害這一層的物件留在原地。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 像素跟物件在同一層又有效果_變形中物件也跟著走(bool withAnother)
    {
        using var session = Open(onGroup: false, covered: false);
        var doc = session.Document;
        var layer = (RasterLayer)doc.ActiveLayer!;
        var inner = SKRectI.Create(Home.Left + 20, Home.Top + 20, 20, 20);
        lock (doc.SyncRoot)
        {
            layer.SetEffects([LayerEffect.Create(new AdjustmentEffect(new InvertAdjustment())), .. layer.Effects]);
            layer.AddElement(Square(inner, SKColors.Yellow));
            if (withAnother)
            {
                var other = new RasterLayer();
                other.AddElement(Square(Midway, SKColors.Blue));
                layer.Parent!.Add(other);
                doc.ActiveLayer = layer.Parent;
            }
        }
        LayerEffectRenderer.RenderAllNow(doc);
        SKPoint onElement = Center(inner), onPixels = new(Home.Left + 10, Home.MidY);
        var (element, pixels) = (At(onElement), At(onPixels));
        Assert.True(FrameStage.Difference(element, pixels) > 100, "前提：兩樣分得出來");

        var transform = session.BeginTransform()!;
        var from = transform.SourceRect;
        transform.BeginGesturePreview(session.LiveElementRendering);
        transform.TargetRect = SKRect.Create(from.Left + 90, from.Top + 60, from.Width * 1.5f, from.Height * 1.5f);
        transform.Apply(preview: true);
        Follows("拖曳中");
        transform.EndGesture();
        Follows("剛放開");
        CatchUp(session, Background.預覽到了);
        Follows("預覽到了");
        CatchUp(session, Background.算好了);
        Follows("算好了");

        uint At(SKPoint point) => Frame(session)[(int)point.Y * FrameStage.Width + (int)point.X];
        SKPoint Moved(SKPoint p) => new(from.Left + 90 + (p.X - from.Left) * 1.5f, from.Top + 60 + (p.Y - from.Top) * 1.5f);
        void Follows(string when)
        {
            Assert.True(FrameStage.Difference(element, At(Moved(onElement))) <= 3, $"{when}：物件不在該在的地方");
            Assert.True(FrameStage.Difference(pixels, At(Moved(onPixels))) <= 3, $"{when}：像素不在該在的地方");
        }
    }

    /// <summary>沿著 y 畫半透明的一劃，畫到一半就停。</summary>
    private static void Draw(EditorSession session, BrushTool brush, float y, float opacity = .5f)
    {
        brush.Settings.Radius = 12;
        brush.Settings.Opacity = opacity;
        brush.OnPointerDown(new ToolPointerEvent(new SKPoint(60, y), 1f), session);
        for (var x = 80; x <= 240; x += 20) brush.OnPointerMove(new ToolPointerEvent(new SKPoint(x, y), 1f), session);
    }

    private static void Lift(EditorSession session, BrushTool brush, float y) =>
        brush.OnPointerUp(new ToolPointerEvent(new SKPoint(240, y), 1f), session);

    /// <summary>
    /// 半透明的內容最看得出疊了兩份：預覽裡已經有剛放回去的東西，殘影、筆劃還墊著就深一倍。
    /// 預覽是原寸的，跟算好的要一模一樣。
    /// </summary>
    [Theory]
    [InlineData("筆刷")]
    [InlineData("橡皮擦")]
    [InlineData("搬動選取")]
    [InlineData("拖曳物件")]
    [InlineData("變形")]
    public void 半透明的內容_預覽到了就是算好的樣子(string what)
    {
        using var session = Open(onGroup: false, covered: false, element: what == "拖曳物件", alpha: 128);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        switch (what)
        {
            case "筆刷" or "橡皮擦":
                var brush = what == "筆刷" ? session.Brush : session.Eraser;
                Draw(session, brush, 130);
                var drawing = Frame(session);
                Lift(session, brush, 130);
                FrameStage.Same(drawing, Frame(session), 1, i => i % FrameStage.Width < 150); // 放開才補上最後一段
                break;
            case "搬動選取":
                Select(session, Home);
                Assert.NotNull(session.LiftSelection());
                session.Floating!.TargetRect = Away;
                session.CommitFloating();
                break;
            case "拖曳物件":
                session.SelectedElement = (layer.Id, layer.Elements[0].Id);
                Press(session, Center(Home));
                Drag(session, Center(Away));
                Release(session, Center(Away));
                break;
            case "變形":
                session.BeginTransform()!.TargetRect = new SKRect(Away.Left, Away.Top, Away.Right + 30, Away.Bottom + 30);
                session.CommitTransform();
                break;
        }
        Assert.False(layer.FxCache.UpToDate, "前提：效果還沒追上");

        CatchUp(session, Background.預覽到了);
        Assert.NotNull(layer.FxCache.Proxy);
        var preview = Frame(session);
        CatchUp(session, Background.算好了);
        FrameStage.Same(Frame(session), preview, 1);
    }

    /// <summary>
    /// 預覽剛到就接著畫：上一筆還沒進到任何一份算好的結果裡，下一筆要用遮罩了，上一筆得留在畫面上。
    /// 收掉整張預覽的話，再之前改的那一塊也會跟著閃回去。
    /// </summary>
    [Fact]
    public void 看著預覽接連畫兩筆_前面改過的都還在()
    {
        using var session = Open(onGroup: false, covered: false);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot)
        {
            layer.Surface.Fill(Midway, SKColors.Red);
            layer.Invalidate(Midway);
        }
        CatchUp(session, Background.預覽到了);
        Draw(session, session.Brush, 130);
        Lift(session, session.Brush, 130);
        var landed = Frame(session);
        Assert.Equal((uint)SKColors.Red, landed[Midway.MidY * FrameStage.Width + Midway.MidX]);

        Draw(session, session.Brush, 400); // 第二筆在別的地方
        Assert.False(layer.FxCache.HasCurrentProxy, "前提：預覽還沒跟上第一筆");
        FrameStage.Same(landed, Frame(session), 3, i => Math.Abs(i / FrameStage.Width - 400) > 20);
        Lift(session, session.Brush, 400);
    }

    /// <summary>
    /// 調過色的圖層接連畫兩筆：上一筆先補進算好的那份裡，補的要是調過的顏色。剛加完調色（<paramref name="pending"/>）
    /// 那份還沒調過、由畫面套濾鏡，這時補的就不能先調，不然調兩次。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 調過色的圖層接連畫兩筆_上一筆的顏色不變(bool pending)
    {
        using var session = Open(onGroup: false, covered: false);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot)
            layer.SetEffects([.. layer.Effects, LayerEffect.Create(new AdjustmentEffect(new HueSaturationAdjustment(Hue: 100)))]);
        if (!pending) LayerEffectRenderer.RenderAllNow(session.Document);
        session.Foreground = SKColors.Red;
        Draw(session, session.Brush, 220, opacity: 1);
        Lift(session, session.Brush, 220);
        var landed = Frame(session);
        Assert.True(FrameStage.Difference(landed[220 * FrameStage.Width + 150], (uint)SKColors.Red) > 100, "前提：調過色的看得出來");
        Draw(session, session.Brush, 400);
        FrameStage.Same(landed, Frame(session), 3, i => Math.Abs(i / FrameStage.Width - 400) > 20);
        Lift(session, session.Brush, 400);
    }

    [Fact]
    public void 在有效果的群組裡點一下物件_畫面不變()
    {
        using var session = Open(onGroup: true, covered: false, element: true);
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        session.SelectedElement = (layer.Id, layer.Elements[0].Id);
        var before = _stage.Frame(session, ViewportTransform.Identity);
        Press(session, Center(Home));
        FrameStage.Same(before, _stage.Frame(session, ViewportTransform.Identity)); // 外框一閃都不閃
        Release(session, Center(Home));
        FrameStage.Same(before, _stage.Frame(session, ViewportTransform.Identity));
        Settles(session, Home);
    }
}
