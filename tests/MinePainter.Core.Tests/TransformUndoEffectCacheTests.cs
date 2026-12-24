using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>變形 → 復原／重做之後，效果快取要跟整份重算一樣（不能留下被切掉的外框）。</summary>
public class TransformUndoEffectCacheTests
{
    private static unsafe uint CachePixel(RasterLayer layer, int lx, int ly)
    {
        var tile = layer.FxCache.Surface.GetTileForRead(TileIndex.FromPixel(lx, ly));
        if (tile == null) return 0;
        return ((uint*)tile.Pixels)[(ly & 255) * Tile.Size + (lx & 255)];
    }

    private static (EditorSession Session, RasterLayer Layer) NewTransparentSession(int size = 256)
    {
        var doc = ImageCodec.CreateBlankDocument(size, size, SKColors.Transparent);
        var session = new EditorSession(doc);
        return (session, (RasterLayer)doc.ActiveLayer!);
    }

    private static void FillSquare(RasterLayer layer, SKRectI rect, SKColor color)
    {
        lock (layer.Document!.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(rect.Left - layer.Offset.X, rect.Top - layer.Offset.Y,
                rect.Right - layer.Offset.X, rect.Bottom - layer.Offset.Y), color);
        }
        layer.Invalidate(rect);
    }

    /// <summary>
    /// 使用者 2026-12-23：物件加了邊框，亂拉變形後 Ctrl+Z，「可能會出現物件消失或被切掉」。
    /// 復原後的效果快取要跟整份重算的結果一樣。
    /// </summary>
    [Theory]
    [InlineData(30, 20, 2.5f, 0.6f)]
    [InlineData(-25, 40, 0.5f, 1.8f)]
    [InlineData(70, -30, 1.7f, 1.7f)]
    [InlineData(0, 0, 3f, 0.4f)]
    public void Transform_ThenUndo_EffectCacheMatchesFullRecompute(int dx, int dy, float sx, float sy)
    {
        var (session, layer) = NewTransparentSession();
        var doc = session.Document;
        FillSquare(layer, new SKRectI(90, 90, 150, 150), SKColors.Red);
        LayerEffectCommands.Add(doc, session.History, layer,
            LayerEffect.Create(new ObjectOutlineEffect { Width = 8, Color = SKColors.Black }));
        LayerEffectRenderer.RenderLayerNow(doc, layer);

        uint[] Sample()
        {
            var list = new List<uint>();
            for (var y = -120; y < 400; y += 3)
                for (var x = -120; x < 400; x += 3)
                    list.Add(CachePixel(layer, x, y));
            return list.ToArray();
        }

        for (var round = 0; round < 2; round++)
        {
            var transform = session.BeginTransform()!;
            var src = transform.SourceRect;
            transform.TargetRect = SKRect.Create(src.Left + dx, src.Top + dy, src.Width * sx, src.Height * sy);
            transform.Apply(true);
            // 拉完大小再整個拖走（純平移：位移落在 Offset，不重蓋章）
            var moved = transform.TargetRect; moved.Offset(dy * 2 + 37, dx - 53); transform.TargetRect = moved;
            transform.Apply(true);
            session.CommitTransform();
            LayerEffectRenderer.RenderLayerNow(doc, layer);

            Assert.True(session.Undo());
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            var afterUndo = Sample();
            var offset = layer.Offset;

            layer.FxCache.MarkAllDirty();
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            Assert.Equal(offset, layer.Offset);
            var truth = Sample();
            var wrong = afterUndo.Zip(truth).Count(p => p.First != p.Second);
            Assert.True(wrong == 0, $"復原後效果快取有 {wrong} 個取樣點跟整份重算不一樣（第 {round + 1} 輪）：外框被切掉或留下殘影");

            Assert.True(session.Redo());
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            var afterRedo = Sample();
            layer.FxCache.MarkAllDirty();
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            wrong = afterRedo.Zip(Sample()).Count(p => p.First != p.Second);
            Assert.True(wrong == 0, $"重做後效果快取有 {wrong} 個取樣點跟整份重算不一樣（第 {round + 1} 輪）");
            Assert.True(session.Undo());
            LayerEffectRenderer.RenderLayerNow(doc, layer);
        }
        session.Dispose();
    }

    /// <summary>
    /// 內容從頭到尾沒變過，算好的那份一直是對的。關掉它的話沒有人會再算一次：
    /// 效果從此不見，之後烙印更會清掉效果、像素裡卻什麼都沒有。
    /// </summary>
    [Fact]
    public void 換了效果還沒算好就點一下把手_復原之後原本那份還在()
    {
        var (session, layer) = NewTransparentSession();
        using var closing = session;
        session.Compositor.StopRendering();
        FillSquare(layer, new SKRectI(90, 90, 150, 150), SKColors.Red);
        var outline = LayerEffect.Create(new ObjectOutlineEffect { Width = 8, Color = SKColors.Black });
        Restack(outline);
        LayerEffectRenderer.RenderLayerNow(session.Document, layer);

        Restack(outline, LayerEffect.Create(new ObjectGlowEffect()));
        var transform = session.BeginTransform()!;
        transform.BeginGesturePreview(live: true);
        transform.EndGesture();
        Assert.True(layer.EffectsRendered, "按一下把手，舊的效果就閃掉了");
        Restack(outline);
        Assert.True(layer.FxCache.UpToDate);

        void Restack(params LayerEffect[] effects)
        {
            lock (session.Document.SyncRoot) layer.SetEffects(effects);
        }
    }

    private static ToolPointerEvent At(float x, float y, ToolModifiers m = ToolModifiers.None) => new(new SKPoint(x, y), 1f, m);

    /// <summary>照畫面上的操作走：移動工具抓角亂拉、拖著走，不落地直接 Ctrl+Z；背景合成器照常在跑。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void 亂拉變形後直接復原_效果快取與整份重算一致(int seed)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(400, 400, SKColors.White));
        var doc = session.Document;
        using var asset = new SKBitmap(new SKImageInfo(300, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var c = new SKCanvas(asset))
        {
            c.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.Blue, IsAntialias = true };
            c.DrawCircle(150, 150, 100, paint);
        }
        var layer = ImageCommands.ImportImageLayer(session, asset, "圓");
        LayerEffectCommands.Add(doc, session.History, layer,
            LayerEffect.Create(new ObjectOutlineEffect { Width = 10, Color = SKColors.Black }));
        session.ActiveTool = session.Move;
        session.Move.HandleTolerance = 6f;
        var rng = new Random(seed);

        uint[] Sample()
        {
            var list = new List<uint>();
            lock (doc.SyncRoot)
            {
                for (var y = -300; y < 700; y += 4)
                    for (var x = -300; x < 700; x += 4)
                        list.Add(CachePixel(layer, x, y));
            }
            return list.ToArray();
        }

        // 等背景合成器真的靜下來：快取的「該不該重算」有一部分是合成器掃到這層時才判斷的
        void Settle()
        {
            var until = Environment.TickCount64 + 8000;
            var calm = 0;
            while (Environment.TickCount64 < until && calm < 8)
            {
                Thread.Sleep(30);
                bool upToDate;
                lock (doc.SyncRoot) upToDate = layer.FxCache.UpToDate;
                calm = upToDate && session.Compositor.DirtyCount == 0 ? calm + 1 : 0;
            }
        }

        for (var round = 0; round < 25; round++)
        {
            var gestures = rng.Next(1, 4);
            for (var g = 0; g < gestures; g++)
            {
                session.RefreshSelectionHandles();
                var frame = session.SelectionHandles!.Value;
                var corner = rng.Next(2) == 0;
                var from = corner ? new SKPoint(frame.Right, frame.Bottom) : new SKPoint(frame.MidX, frame.MidY);
                var to = new SKPoint(from.X + rng.Next(-150, 250), from.Y + rng.Next(-150, 250));
                var mods = corner && rng.Next(2) == 0 ? ToolModifiers.Shift : ToolModifiers.None;
                session.Move.OnPointerDown(At(from.X, from.Y, mods), session);
                for (var step = 1; step <= 4; step++)
                {
                    session.Move.OnPointerMove(At(from.X + (to.X - from.X) * step / 4, from.Y + (to.Y - from.Y) * step / 4, mods), session);
                    if (rng.Next(3) == 0) Thread.Sleep(rng.Next(1, 12));
                }
                session.Move.OnPointerUp(At(to.X, to.Y, mods), session);
                if (rng.Next(2) == 0) Thread.Sleep(rng.Next(1, 30));
            }

            session.Undo();
            if (rng.Next(2) == 0) Thread.Sleep(rng.Next(1, 20));
            Settle();
            var seen = Sample();
            var c0 = layer.FxCache;
            var state = $"pre: dirtyAll={c0.DirtyAll} dirty={c0.Dirty} last={c0.LastRegion} clipped={c0.LastClipped} canvas={c0.LastCanvas} lastOff={c0.LastOffset} tiles={c0.Surface.TileCount}";
            layer.FxCache.MarkAllDirty();
            LayerEffectRenderer.RenderLayerNow(doc, layer);
            var truth = Sample();
            var wrong = seen.Zip(truth).Count(p => p.First != p.Second);
            Assert.True(wrong == 0, $"第 {round + 1} 輪復原後，效果快取有 {wrong} 個取樣點跟整份重算不一樣（外框被切掉／物件消失） gestures={gestures} seenOpaque={seen.Count(v => v >> 24 > 200)} truthOpaque={truth.Count(v => v >> 24 > 200)} off={layer.Offset} last={layer.FxCache.LastRegion} clipped={layer.FxCache.LastClipped} {state}");
            SKRectI content;
            lock (doc.SyncRoot) content = layer.Surface.ExactContentBounds();
            Assert.True(content.Width > 50, $"第 {round + 1} 輪復原後圖層像素不見了 {content} off={layer.Offset} hist={session.History.UndoLabel}");
        }
    }
}
