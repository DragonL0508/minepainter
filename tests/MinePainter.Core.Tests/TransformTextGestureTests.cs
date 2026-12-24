using MinePainter.Core.Effects;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 移動工具對文字圖層做變形手勢（旋轉／縮放）時，物件必須改由一張快照代表。
///
/// 文字的外框／陰影／光暈是圖層效果堆疊，是 CPU 逐像素算的：4K 上一個帶外光暈的字，
/// 整串算一次實測 120 ms。手勢期間每幀 ReplaceElement 一次＝每幀重算一次，就是使用者
/// 回報的「移動工具轉文字會卡（文字工具不會）」與旋轉中的撕裂。
/// </summary>
public class TransformTextGestureTests
{
    private static (Documents.Document Doc, RasterLayer Layer, TextElement Text) NewTextDoc(bool withGlow)
    {
        var doc = ImageCodec.CreateBlankDocument(800, 600, SKColors.Transparent);
        var layer = new RasterLayer { Name = "文字" };
        var text = new TextElement
        {
            Text = "特效文字",
            FontSize = 64f,
            Position = new SKPoint(120, 200),
            Color = SKColors.White,
        };
        layer.AddElement(text);
        doc.Root.Add(layer);
        doc.ActiveLayer = layer;
        if (withGlow)
        {
            layer.SetEffects([LayerEffect.Create(new ObjectGlowEffect
            {
                Size = 20, Spread = 4, Color = SKColors.Yellow, Opacity = 80,
            })]);
            LayerEffectRenderer.RenderLayerNow(doc, layer);
        }
        return (doc, layer, text);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void 手勢期間物件改由快照代表_原件不動(bool withGlow, bool live)
    {
        var (doc, layer, text) = NewTextDoc(withGlow);
        using (doc)
        using (var transform = TransformSession.Begin(doc, layer, out var reason)!)
        {
            Assert.Null(reason);
            transform.BeginGesturePreview(live);

            // 只有文字的圖層沒有像素，以前這裡拿不到覆疊 → 只好每幀重算整串效果
            var overlay = transform.Overlay;
            Assert.NotNull(overlay);
            Assert.Single(overlay!.Items);
            Assert.Same(layer, overlay.Items[0].Layer);
            Assert.True(overlay.Items[0].IsElements, "畫面端靠它知道物件已經在圖裡，不然會畫出兩份文字");
            Assert.True(layer.ElementsHidden != live,
                "合成器路徑要藏原件（否則兩份文字）；照層序頂替時不藏，藏了就得把整串效果重算兩次");

            transform.RotationDeg = 30f;
            transform.Apply(preview: true);

            // 手勢中原件完全不動 —— 動一下就是一次整串圖層效果重算
            var during = Assert.IsType<TextElement>(layer.Elements[0]);
            Assert.Equal(text.Rotation, during.Rotation);
            Assert.Equal(text.Position, during.Position);

            transform.EndGesture();

            Assert.False(layer.ElementsHidden);
            var after = Assert.IsType<TextElement>(layer.Elements[0]);
            Assert.Equal(30f, after.Rotation, 2); // 放開才一次落地
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 透視模式_文字的效果途中與剛放開都在(bool movedFirst)
    {
        // 剛調完就拉、效果還沒算好的話沒有東西可以頂著，那是另一回事；算好了的就要一路跟著，搬過再拉也一樣
        var (doc, layer, _) = NewTextDoc(withGlow: true);
        using (doc)
        using (var transform = TransformSession.Begin(doc, layer, out _)!)
        {
            if (movedFirst)
            {
                var frame = transform.TargetRect;
                frame.Offset(60, 40);
                transform.TargetRect = frame;
                transform.Apply(preview: false);
            }
            Assert.True(transform.EnterQuadMode());
            transform.BeginGesturePreview(live: true);
            var styled = Assert.Single(transform.Overlay!.Items);
            Assert.NotNull(styled.Styled);
            Assert.True(transform.SetQuad(QuadGeometry.PerspectiveDrag(transform.Quad!, 1, new SKPoint(0, 10))));
            transform.Apply(preview: true);
            Assert.NotEqual(styled.Matrix, Assert.Single(transform.Overlay!.Items).Matrix);
            transform.EndGesture();
            Assert.Same(styled.Styled, Assert.Single(transform.Overlay!.Items).Styled); // 頂到新的算好
            Assert.True(styled.SrcBounds.Contains(layer.DisplayContentBounds), "先搬過的話，快照要擺在搬過去的地方");
        }
    }

    [Fact]
    public void 手勢取消時物件回到原樣()
    {
        var (doc, layer, text) = NewTextDoc(withGlow: true);
        using (doc)
        using (var transform = TransformSession.Begin(doc, layer, out _)!)
        {
            transform.BeginGesturePreview(live: true);
            transform.RotationDeg = 45f;
            transform.Apply(preview: true);
            transform.RotationDeg = 0f; // 轉回原點＝identity
            transform.EndGesture();

            Assert.False(layer.ElementsHidden);
            var after = Assert.IsType<TextElement>(layer.Elements[0]);
            Assert.Equal(text.Rotation, after.Rotation);
            Assert.Equal(text.Position, after.Position);
        }
    }

    /// <summary>連續調好幾次大小：每次抓起來都等上一次的效果算完的話，頭一下就要卡好幾百毫秒。</summary>
    [Fact]
    public void 剛放開又抓起來_接著用原本的快照_不等效果算完()
    {
        var (doc, layer, _) = NewTextDoc(withGlow: true);
        using (doc)
        using (var transform = TransformSession.Begin(doc, layer, out _)!)
        {
            transform.BeginGesturePreview(live: true);
            var snapshot = transform.Overlay!.Items[0].Styled;
            Assert.NotNull(snapshot);
            Turn(30f);
            transform.EndGesture();
            Assert.False(layer.FxCache.UpToDate, "前提：效果還沒追上");

            transform.BeginGesturePreview(live: true);
            Assert.True(transform.GestureActive);
            Assert.False(transform.HasLanded);
            Assert.False(layer.FxCache.UpToDate, "在介面執行緒上把整串效果算完了");
            Turn(50f);
            Assert.Same(snapshot, transform.Overlay!.Items[0].Styled);
            Assert.Equal(30f, ((TextElement)layer.Elements[0]).Rotation, 2); // 手勢中原件不動
            transform.EndGesture();
            Assert.Equal(50f, ((TextElement)layer.Elements[0]).Rotation, 2);

            void Turn(float degrees)
            {
                transform.RotationDeg = degrees;
                transform.Apply(preview: true);
            }
        }
    }

    [Fact]
    public void 扭曲過再重設_接下來的手勢照樣由快照代表()
    {
        var (doc, layer, _) = NewTextDoc(withGlow: true);
        using (doc)
        using (var transform = TransformSession.Begin(doc, layer, out _)!)
        {
            Assert.True(transform.EnterQuadMode());
            transform.BeginGesturePreview(live: true);
            Assert.True(transform.SetQuad(QuadGeometry.PerspectiveDrag(transform.Quad!, 1, new SKPoint(0, 10))));
            transform.Apply(preview: true);
            transform.EndGesture();
            transform.ResetAll();
            transform.Apply(preview: false);
            var reset = Assert.Single(transform.Overlay!.Items).Matrix; // 還頂著的那張也要跟著擺回平的
            Assert.Equal((1f, 0f, 0f), (reset.ScaleX, reset.SkewX, reset.Persp1));

            transform.BeginGesturePreview(live: true);
            Assert.NotNull(transform.Overlay);
        }
    }

    [Fact]
    public void 先移動再開始手勢_快照不會被同一段位移套第二次()
    {
        var (doc, layer, _) = NewTextDoc(withGlow: true);
        using (doc)
        using (var transform = TransformSession.Begin(doc, layer, out _)!)
        {
            // 先拖著移動一段（同一個 session 裡，這在移動工具下很常見）
            transform.TargetRect = SKRect.Create(
                transform.SourceRect.Left + 100, transform.SourceRect.Top + 60,
                transform.SourceRect.Width, transform.SourceRect.Height);
            transform.Apply(preview: true);

            // 再開始旋轉手勢：快照是「此刻」拍的，已經含了上面那段位移
            transform.BeginGesturePreview(live: true);
            var item = transform.Overlay!.Items[0];
            var drawn = item.Matrix.MapRect(new SKRect(
                item.SrcBounds.Left, item.SrcBounds.Top, item.SrcBounds.Right, item.SrcBounds.Bottom));

            // 手勢還沒動 → 畫出來的位置就該是快照原本的位置。
            // 以前這裡會多跑一次 (100, 60)：畫面上就是「一按下去文字瞬間跳走，放開又回來」。
            Assert.Equal(item.SrcBounds.Left, drawn.Left, 1);
            Assert.Equal(item.SrcBounds.Top, drawn.Top, 1);

            // 手勢中轉一個角度：快照要繞著框中心轉，位置不該再多一段位移
            transform.RotationDeg = 90f;
            transform.Apply(preview: true);
            var rotated = transform.Overlay!.Items[0];
            var after = rotated.Matrix.MapRect(new SKRect(
                rotated.SrcBounds.Left, rotated.SrcBounds.Top, rotated.SrcBounds.Right, rotated.SrcBounds.Bottom));
            var srcMid = new SKPoint(
                (rotated.SrcBounds.Left + rotated.SrcBounds.Right) / 2f,
                (rotated.SrcBounds.Top + rotated.SrcBounds.Bottom) / 2f);
            // 唯一該被套上的就是這次手勢的旋轉（繞變形框中心），先前那段位移不能再來一次
            var expected = SKMatrix
                .CreateRotationDegrees(90f, transform.TargetRect.MidX, transform.TargetRect.MidY)
                .MapPoint(srcMid);
            Assert.Equal(expected.X, after.MidX, 1);
            Assert.Equal(expected.Y, after.MidY, 1);

            transform.EndGesture();
        }
    }

    [Fact]
    public void 純平移文字圖層不必重算效果堆疊()
    {
        var (doc, layer, text) = NewTextDoc(withGlow: true);
        using (doc)
        {
            Assert.False(layer.FxCache.HasPending);
            var baseOffset = layer.Offset;

            using var transform = TransformSession.Begin(doc, layer, out _)!;
            for (var i = 1; i <= 3; i++)
            {
                transform.TargetRect = SKRect.Create(
                    transform.SourceRect.Left + i * 7, transform.SourceRect.Top + i * 5,
                    transform.SourceRect.Width, transform.SourceRect.Height);
                transform.Apply(preview: true);

                // 物件與圖層 Offset 走同一個整數位移 → 物件在圖層座標裡沒動 → 快取內容沒變
                Assert.False(layer.FxCache.HasPending,
                    $"第 {i} 步就把效果快取標髒了（每步重算一次 = 拖不動）");
                Assert.Equal(new SKPointI(baseOffset.X + i * 7, baseOffset.Y + i * 5), layer.Offset);
                var moved = Assert.IsType<TextElement>(layer.Elements[0]);
                Assert.Equal(text.Position.X + i * 7, moved.Position.X, 2);
                Assert.Equal(text.Position.Y + i * 5, moved.Position.Y, 2);
            }
        }
    }

    [Fact]
    public void 有像素的一般圖層不受影響()
    {
        var doc = ImageCodec.CreateBlankDocument(400, 300, SKColors.Transparent);
        var layer = (RasterLayer)doc.ActiveLayer!;
        layer.Surface.Fill(new SKRectI(50, 50, 200, 200), SKColors.Red);
        using (doc)
        using (var transform = TransformSession.Begin(doc, layer, out _)!)
        {
            transform.BeginGesturePreview(live: true);
            Assert.False(layer.ElementsHidden);
            Assert.NotNull(transform.Overlay);
            transform.EndGesture();
        }
    }
}
