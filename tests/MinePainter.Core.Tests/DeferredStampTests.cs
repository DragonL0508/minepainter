using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 變形放開之後在背景重取樣：介面不等它，但結果、復原、取消都要跟「放開就當場算完」一模一樣。
/// </summary>
public class DeferredStampTests
{
    private static (EditorSession Session, RasterLayer Layer) NewSession(int width = 900, int height = 700)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(width, height, SKColors.Transparent))
        {
            LiveElementRendering = true,
            DeferStamping = true,
        };
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        lock (session.Document.SyncRoot)
        {
            layer.Surface.Fill(new SKRectI(40, 60, 400, 380), SKColors.Red);
            layer.Surface.Fill(new SKRectI(120, 90, 160, 370), SKColors.Blue);
        }
        session.ActiveTool = session.Move;
        return (session, layer);
    }

    /// <summary>抓著把手拖到指定的大小與角度，還沒放開。</summary>
    private static TransformSession Drag(EditorSession session, float scale, float rotation)
    {
        var t = session.BeginTransform()!;
        t.BeginGesturePreview(session.LiveElementRendering);
        Assert.True(t.GestureActive);
        t.TargetRect = SKRect.Create(t.SourceRect.Left, t.SourceRect.Top,
            t.SourceRect.Width * scale, t.SourceRect.Height * scale);
        t.RotationDeg = rotation;
        t.Apply(preview: true);
        return t;
    }

    private static Dictionary<TileIndex, byte[]> Pixels(EditorSession session, RasterLayer layer)
    {
        lock (session.Document.SyncRoot)
            return layer.Surface.Tiles.ToDictionary(p => p.Key, p => p.Value.PixelSpan.ToArray());
    }

    private static Dictionary<TileIndex, byte[]> EffectPixels(EditorSession session, RasterLayer layer)
    {
        lock (session.Document.SyncRoot)
            return layer.FxCache.Surface.Tiles.ToDictionary(p => p.Key, p => p.Value.PixelSpan.ToArray());
    }

    private static void AssertSame(Dictionary<TileIndex, byte[]> expected, Dictionary<TileIndex, byte[]> actual, string what)
    {
        Assert.True(expected.Count > 0, $"{what}：對照組是空的，這個測試沒有測到東西");
        Assert.Equal(expected.Keys.OrderBy(k => (k.Y, k.X)), actual.Keys.OrderBy(k => (k.Y, k.X)));
        foreach (var (idx, bytes) in expected)
            Assert.True(bytes.AsSpan().SequenceEqual(actual[idx]), $"{what}：{idx} 的像素不一樣");
    }

    /// <summary>對照組：同一個變形，放開時當場算完再落地。</summary>
    private static Dictionary<TileIndex, byte[]> Immediate(float scale, float rotation)
    {
        var (session, layer) = NewSession();
        using (session)
        {
            Drag(session, scale, rotation).EndGesture();
            session.CommitTransform();
            return Pixels(session, layer);
        }
    }

    [Theory]
    [InlineData(0.6f, 0f)]
    [InlineData(1.5f, 20f)]
    public void 背景算完換進圖層_與當場算完逐位元相同(float scale, float rotation)
    {
        var expected = Immediate(scale, rotation);
        var (session, layer) = NewSession();
        using (session)
        {
            var before = Pixels(session, layer);
            var t = Drag(session, scale, rotation);
            t.EndGesture(session.DeferStamping);

            // 放開到換進圖層之間，畫面由覆疊頂著；圖層還是舊的，一格都沒動
            Assert.NotNull(t.Overlay);
            Assert.False(t.Overlay!.HandingOver, "要照層序原地頂替，不是畫在所有圖層上面的殘影");
            AssertSame(before, Pixels(session, layer), "還沒換進去之前");

            // 介面每幀做的事：算好就換進去，覆疊跟著收掉
            Assert.True(SpinWait.SpinUntil(() =>
            {
                session.CollectOverlayGhost();
                return t.Overlay == null;
            }, TimeSpan.FromSeconds(20)), "覆疊一直收不掉");
            AssertSame(expected, Pixels(session, layer), "換進去之後");
        }
    }

    [Fact]
    public void 手勢中圖層原封不動_這時存檔也是完整的()
    {
        // 以前拖著把手的時候那一層的像素是拿掉的：自動備份剛好在那一刻跑，存下來就是一張空圖層
        var (session, layer) = NewSession();
        using (session)
        {
            var before = Pixels(session, layer);
            var revision = layer.Surface.Revision;
            Drag(session, 1.4f, 15f);

            Assert.Equal(revision, layer.Surface.Revision);
            var path = Path.Combine(Path.GetTempPath(), $"minepainter-{Guid.NewGuid():N}.mpp");
            try
            {
                MppFormat.Save(session.Document, path);
                using var saved = MppFormat.Load(path);
                var reopened = saved.Descendants().OfType<RasterLayer>().Single();
                lock (saved.SyncRoot)
                    AssertSame(before, reopened.Surface.Tiles.ToDictionary(p => p.Key, p => p.Value.PixelSpan.ToArray()),
                        "拖到一半存下來的檔案");
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void 放開後馬上又抓起來_結果只看最後一次()
    {
        var expected = Immediate(0.7f, 10f);
        var (session, layer) = NewSession();
        using (session)
        {
            Drag(session, 1.8f, 0f).EndGesture(session.DeferStamping);
            Drag(session, 0.7f, 10f).EndGesture(session.DeferStamping); // 上一章多半還在算
            session.CommitTransform();
            AssertSame(expected, Pixels(session, layer), "連拖兩次");

            Assert.True(session.Undo());
            Assert.False(session.History.CanUndo); // 兩次手勢仍然只算一步
        }
    }

    [Fact]
    public void 放開後馬上落地_復原與重做都對()
    {
        var expected = Immediate(1.3f, 25f);
        var (session, layer) = NewSession();
        using (session)
        {
            var before = Pixels(session, layer);
            Drag(session, 1.3f, 25f).EndGesture(session.DeferStamping);
            session.CommitTransform(); // 背景那一章還沒換進圖層
            AssertSame(expected, Pixels(session, layer), "落地");

            Assert.True(session.Undo());
            AssertSame(before, Pixels(session, layer), "復原");
            Assert.True(session.Redo());
            AssertSame(expected, Pixels(session, layer), "重做");
        }
    }

    [Fact]
    public void 放開後馬上取消_回到原樣()
    {
        var (session, layer) = NewSession();
        using (session)
        {
            var before = Pixels(session, layer);
            Drag(session, 1.7f, 40f).EndGesture(session.DeferStamping);
            session.CancelTransform();

            AssertSame(before, Pixels(session, layer), "取消");
            Assert.False(session.History.CanUndo);
        }
    }

    [Fact]
    public void 放開後接著拖著走_位移疊在新的大小上()
    {
        var (session, layer) = NewSession();
        using (session)
        {
            var t = Drag(session, 0.5f, 0f);
            t.EndGesture(session.DeferStamping);
            t.TargetRect = SKRect.Create(t.TargetRect.Left + 300, t.TargetRect.Top + 200,
                t.TargetRect.Width, t.TargetRect.Height);
            t.Apply(preview: true);
            session.CommitTransform();

            // 原本 (40,60) 起、寬 360 的紅塊：縮一半再搬 (300,200)
            Assert.Equal(SKColors.Red, At(session, layer, 40 + 300 + 100, 60 + 200 + 80));
            Assert.Equal(0, At(session, layer, 100, 80).Alpha);
        }
    }

    [Fact]
    public void 帶效果的圖層放開後馬上落地_不會露出舊位置的效果()
    {
        var (session, layer) = NewSession();
        using (session)
        {
            layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect())]);
            LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            Assert.True(layer.EffectsRendered);

            Drag(session, 0.5f, 0f).EndGesture(session.DeferStamping);
            session.CommitTransform();

            // 效果快取還停在變形前的話，畫面端不能拿它來畫（覆疊這時已經收掉了）
            lock (session.Document.SyncRoot)
                Assert.True(layer.FxCache.UpToDate || !layer.EffectsRendered, "畫面會閃回變形前的位置");

            LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            Assert.True(layer.EffectsRendered, "效果重算完要接回來，不能從此沒有效果");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 縮放後搬走再縮放或取消_帶外框的圖層不留殘影(bool cancel)
    {
        // 搬移只改圖層位移，效果快取原地不動；位移歸零的那一刻它就回到搬之前的位置
        var (session, layer) = NewSession(1920, 1080);
        using (session)
        {
            layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect())]);
            LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            var t = session.BeginTransform()!;

            void Resize(SKRect target)
            {
                t.BeginGesturePreview(session.LiveElementRendering);
                t.TargetRect = target;
                t.Apply(preview: true);
                t.EndGesture();
                LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            }

            Resize(new SKRect(5, 5, 500, 500));
            t.TargetRect = new SKRect(65, 45, 560, 540);
            t.Apply(preview: false);
            if (cancel) session.CancelTransform();
            else Resize(new SKRect(65, 45, 760, 740));
            LayerEffectRenderer.RenderLayerNow(session.Document, layer);

            var shown = EffectPixels(session, layer);
            layer.InvalidateEffects();
            LayerEffectRenderer.RenderLayerNow(session.Document, layer);
            AssertSame(EffectPixels(session, layer), shown, "跟整份重算比");
        }
    }

    [Fact]
    public void 有逐像素調整的文件不走照層序頂替()
    {
        // 那種文件整份退回合成器畫（GpuLayerRenderer.CanHandle），圖層不先拿掉的話畫面會有兩份
        var (session, _) = NewSession();
        using (session)
        {
            Assert.True(session.LiveElementRendering);
            var lut = new AdjustmentLayer(new LutAdjustment());
            lock (session.Document.SyncRoot) session.Document.Root.Add(lut);
            Assert.False(session.LiveElementRendering);
            lut.IsVisible = false;
            Assert.True(session.LiveElementRendering);
        }
    }

    [Fact]
    public void 手勢中圖層被拿掉的文件_放開當場就蓋回去()
    {
        // 延後的話圖層會空著等背景算完，自動備份剛好在那時跑（或切走分頁）就存成一張空圖層
        var expected = Immediate(0.6f, 0f);
        var (session, layer) = NewSession();
        using (session)
        {
            session.LiveElementRendering = false;
            var t = Drag(session, 0.6f, 0f);
            Assert.Equal(0, layer.Surface.TileCount);
            t.EndGesture(session.DeferStamping);
            AssertSame(expected, Pixels(session, layer), "放開那一刻");
        }
    }

    [Fact]
    public void 上面蓋著3D_LUT時_拖曳中內容照樣跟著走()
    {
        // 這種文件由合成器畫，合成器每改一次就冷卻 120 ms：逐步蓋章的話拖曳中畫面完全不動、停手才跳過去
        var expected = Immediate(0.6f, 0f);
        var (session, layer) = NewSession();
        using (session)
        {
            lock (session.Document.SyncRoot)
            {
                session.Document.Root.Add(new AdjustmentLayer(new LutAdjustment()));
                session.Document.ActiveLayer = layer;
            }
            var t = Drag(session, 0.6f, 0f);
            Assert.NotNull(t.Overlay);
            t.EndGesture(session.DeferStamping);
            AssertSame(expected, Pixels(session, layer), "放開那一刻");
        }
    }

    [Fact]
    public void 放大到算不出來_講一聲而且變形還在手上()
    {
        var expected = Immediate(0.6f, 0f);
        var (session, layer) = NewSession();
        using (session)
        {
            var before = Pixels(session, layer);
            var notices = new List<string>();
            session.Notified += notices.Add;

            var t = Drag(session, 60_000f, 0f);
            t.EndGesture(session.DeferStamping);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                session.CollectOverlayGhost(); // 介面每幀都在呼叫：這裡不能丟例外
                return notices.Count > 0;
            }, TimeSpan.FromSeconds(20)), "算不出來卻沒有講，畫面看起來像是成功了");
            Assert.NotNull(t.Overlay);

            // 硬要落地也不能把變形弄丟：以前按兩次 Enter，變形就不見、也沒有步驟可以復原
            for (var i = 0; i < 2; i++) Assert.Throws<InsufficientMemoryException>(session.CommitTransform);
            Assert.Same(t, session.Transform);
            AssertSame(before, Pixels(session, layer), "算不出來時不該動到圖層");

            Drag(session, 0.6f, 0f).EndGesture(session.DeferStamping); // 改小一點就好
            session.CommitTransform();
            AssertSame(expected, Pixels(session, layer), "改小之後");
            Assert.True(session.Undo());
            AssertSame(before, Pixels(session, layer), "復原");
        }
    }

    [Fact]
    public void 縮放過一次再放大到算不出來_方向鍵還能動_取消回到最初()
    {
        // 第一次的結果已經換進圖層：這時把變形弄丟，那份像素就留在畫面上、又沒有步驟可以復原
        var (session, layer) = NewSession();
        using (session)
        {
            var before = Pixels(session, layer);
            var t = Drag(session, 1.5f, 0f);
            t.EndGesture(session.DeferStamping);
            t.FinishStamp();

            Drag(session, 60_000f, 0f).EndGesture(session.DeferStamping);
            // 方向鍵是在每幀的迴圈裡跑：第一下講出來就好，之後不能每一步都再算一次、再丟一次
            Assert.Throws<InsufficientMemoryException>(() => MoveTool.Nudge(session, 1, 0));
            var x = t.Overlay!.Items[0].Matrix.TransX;
            MoveTool.Nudge(session, 50, 0);
            Assert.InRange(t.Overlay!.Items[0].Matrix.TransX - x, 45f, 55f);

            session.CancelTransform();
            AssertSame(before, Pixels(session, layer), "取消之後");
            Assert.Empty(session.History.UndoStack);
        }
    }

    [Fact]
    public void 變形開著就換工具_先落地才換()
    {
        // 切分頁時換工具也走這裡：以前漏掉，之後畫的筆畫在存檔時會被變形的原圖蓋掉
        var expected = Immediate(0.6f, 0f);
        var (session, layer) = NewSession();
        using (session)
        {
            Drag(session, 0.6f, 0f).EndGesture(session.DeferStamping);
            session.ActiveTool = session.Brush;
            Assert.Null(session.Transform);
            Assert.Single(session.History.UndoStack);
            AssertSame(expected, Pixels(session, layer), "換工具之後");
        }
    }

    private static SKColor At(EditorSession session, RasterLayer layer, int docX, int docY)
    {
        lock (session.Document.SyncRoot)
        {
            var x = docX - layer.Offset.X;
            var y = docY - layer.Offset.Y;
            var idx = TileIndex.FromPixel(x, y);
            if (layer.Surface.GetTileForRead(idx) is not { } tile) return SKColors.Transparent;
            var rect = idx.ToPixelRect();
            using var pixmap = tile.AsPixmap();
            return pixmap.GetPixelColor(x - rect.Left, y - rect.Top);
        }
    }
}
