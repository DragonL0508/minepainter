using System.Diagnostics;
using System.Runtime.InteropServices;
using MinePainter.Core.Documents;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    /// <summary>
    /// 剪貼簿的 Core 那一半。系統剪貼簿本身（交給 Windows）在 App 專案，
    /// 這裡碰不到也不該碰 —— 測試不能動使用者的剪貼簿。
    /// </summary>
    [Fact]
    public void ClipboardOps() => Run("剪貼簿", () =>
    {
        Scene(CopyAndCut);
        Scene(PasteAndFloat);
        Scene(LiftWithMoveTool);
        Scene(PressCopy);
        Scene(CopyThenPaste);
        Scene(CommitPrepared);
        Scene(DragOverOutlinedLayer);
        Scene(SelectionPart);
    });

    private void CopyAndCut()
    {
        using var s = PhotoSession();

        Measure(s, "CopyToImage（整張，無選取）", () => Copy(s));
        // 全選再複製：最常見的複製方式，走的是「有選取」那條路
        EditCommands.SelectAll(s);
        Measure(s, "CopyToImage（全選之後）", () => Copy(s));
        SelectRect(s, P(1000, 750), P(7000, 3750));
        Measure(s, "CopyToImage（6000×3000 矩形選取）", () => Copy(s));

        // 剪下＝複製＋清除（MainWindow.OnCutClicked），一個使用者動作所以量成一項
        Measure(s, "剪下（6000×3000 矩形選取）", () => Cut(s), Wait.Canvas);
        UndoRedo(s, "剪下（6000×3000 矩形選取）", restore: true);

        Deselect(s);
        Measure(s, "剪下（無選取＝整層）", () => Cut(s), Wait.Canvas);
        UndoRedo(s, "剪下（無選取＝整層）", restore: true);
    }

    private void PasteAndFloat()
    {
        using var s = PhotoSession();
        s.ActiveTool = s.Move; // 貼上後 App 會切到移動工具，浮動內容直接可拖

        var pasted = SKImage.FromBitmap(Photo); // PasteImage 接手擁有權
        Measure(s, "PasteImage（與畫布同大的影像）", () => Must(s.PasteImage(pasted, SKPointI.Empty), "貼不上去"), Wait.Canvas);
        Drag(s, "拖曳貼上的浮動內容", s.Move, P(4000, 2250), P(5000, 2750), 100);
        Measure(s, "CommitFloating（貼上落地）", () => s.CommitFloating(), Wait.Canvas);
        UndoRedo(s, "貼上", restore: true);

        Must(s.PasteImage(SKImage.FromBitmap(Photo), SKPointI.Empty), "貼不上去");
        WaitForCanvas(s);
        Measure(s, "CancelFloating（取消貼上）", s.CancelFloating, Wait.Canvas);
    }

    /// <summary>移動工具在選取範圍內按下＝把那塊像素提起來（原處挖洞），之後每一步只是搬覆疊。</summary>
    private void LiftWithMoveTool()
    {
        using var s = PhotoSession();
        SelectRect(s, P(1000, 750), P(7000, 3750));

        Drag(s, "移動工具提起 6000×3000 矩形選取", s.Move, P(4000, 2250), P(4800, 2650), 100,
            Wait.Canvas, down: "按下（提起）");
        Measure(s, "CommitFloating（提起的內容落地）", () => s.CommitFloating(), Wait.Canvas);
        UndoRedo(s, "移動選取內容", restore: true);
    }

    /// <summary>按下複製：介面執行緒只拍快照，影像在背景畫；這兩段加起來要多久、中間別人要文件鎖最久等多久。</summary>
    private void PressCopy()
    {
        using (var s = PhotoSession())
        {
            PressCopy(s, "整張相片", () => CopySnapshot.OfActiveLayer(s)!);
            PressCopy(s, "合併的影像", () => CopySnapshot.OfDocument(s.Document));
        }

        using (var s = PhotoSession())
        {
            var text = new RasterLayer { Name = "標題" };
            lock (s.Document.SyncRoot)
            {
                text.AddElement(new TextElement { Text = "標題", Position = P(1000, 1000), FontSize = 600 });
                s.Document.Root.Add(text);
                s.Document.ActiveLayer = text;
            }
            WaitForCanvas(s);
            PressCopy(s, "相片上的文字圖層", () => CopySnapshot.OfActiveLayer(s)!);
        }

        using (var s = OutlinedPhoto()) PressCopy(s, "帶外框的圖層", () => CopySnapshot.OfActiveLayer(s)!);

        var doc = PhotoDocument();
        lock (doc.SyncRoot)
        {
            var photo = (RasterLayer)doc.ActiveLayer!;
            var group = new GroupLayer { Name = "群組" };
            doc.Root.Remove(photo);
            group.Add(photo);
            for (var i = 0; i < 2; i++)
                group.Add(ContentDraft.Copy(photo));
            doc.Root.Add(group);
            doc.ActiveLayer = group;
        }
        using (var s = OpenSession(doc)) PressCopy(s, "三層的群組", () => CopySnapshot.OfActiveLayer(s)!);
    }

    private void PressCopy(EditorSession s, string what, Func<CopySnapshot> press)
    {
        CopySnapshot? snapshot = null;
        Measure(s, $"按下複製（{what}）", () => snapshot = press());
        Measure(s, $"按下複製（{what}）→背景畫出影像", () => snapshot!.Render()!.Dispose());
        snapshot?.Dispose();

        var paused = GC.GetTotalPauseDuration();
        var worst = LongestLockWait(s.Document, () =>
        {
            using var again = press();
            again.Render()!.Dispose();
        });
        Write($"按下複製（{what}）→這段期間別人等文件鎖最久", Ms(worst));
        Write($"按下複製（{what}）→這段期間垃圾回收停住整個程式", Ms((GC.GetTotalPauseDuration() - paused).TotalMilliseconds));
    }

    /// <summary>做 <paramref name="action"/> 的期間，另一條執行緒像畫面那樣反覆要文件鎖，回傳它最久等了幾毫秒。</summary>
    private static double LongestLockWait(Document doc, Action action)
    {
        using var done = new CancellationTokenSource();
        var worst = 0.0;
        var probe = new Thread(() =>
        {
            while (!done.IsCancellationRequested)
            {
                var asked = Stopwatch.GetTimestamp();
                lock (doc.SyncRoot) worst = Math.Max(worst, Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                Thread.SpinWait(500);
            }
        })
        {
            Priority = ThreadPriority.Highest, // 核心都在忙的時候，量到的才是「鎖被佔著」而不是「輪不到自己跑」
        };
        probe.Start();
        try
        {
            action();
        }
        finally
        {
            done.Cancel();
            probe.Join();
        }
        return worst;
    }

    /// <summary>複製完馬上貼上：貼上要等背景那張畫完，但不繞系統剪貼簿。</summary>
    private void CopyThenPaste()
    {
        using var s = PhotoSession();
        s.ActiveTool = s.Move;
        Measure(s, "複製後馬上貼上→浮動內容出現", () =>
        {
            var snapshot = CopySnapshot.OfActiveLayer(s)!;
            var drawing = Task.Run(() =>
            {
                using (snapshot) return snapshot.Render();
            });
            using var pixels = drawing.GetAwaiter().GetResult();
            Must(pixels != null && s.PasteImage(SKImage.FromBitmap(pixels), SKPointI.Empty), "貼不上去");
        }, Wait.Canvas);
        s.CancelFloating();

        Measure(null, "放上系統剪貼簿的 DIB 內容（背景）", () =>
        {
            var memory = Marshal.AllocHGlobal((nint)DibCodec.SizeOf(_w, _h));
            try
            {
                using var pixels = Photo.PeekPixels();
                DibCodec.Write(pixels, memory);
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        });
    }

    /// <summary>落地是放開就在背景先算的：量「想了一下才按 Enter」與「放開就按」（剩下沒算完的要等）。</summary>
    private void CommitPrepared()
    {
        using var s = PhotoSession();
        s.ActiveTool = s.Move;
        foreach (var (what, from, to) in new[]
                 {
                     ("貼上沒動過", SKPoint.Empty, SKPoint.Empty),
                     ("只搬過", P(4000, 2250), P(5000, 2750)),
                     ("縮放過", P(RefW, RefH), P(6400, 3601)),
                 })
        foreach (var (enter, think) in new[] { ("一秒後按 Enter", 1000), ("馬上按 Enter", 0) })
        {
            Must(s.PasteImage(SKImage.FromBitmap(Photo), SKPointI.Empty), "貼不上去");
            if (from != to)
            {
                WaitForCanvas(s);
                Drag(s, $"拖曳貼上的內容（{what}，{enter}）", s.Move, from, to, 40, Wait.None);
                Must(s.Floating!.IsScaled == (what == "縮放過"), "沒有拖到該拖的東西");
            }
            if (_record) Thread.Sleep(think);
            Measure(s, $"CommitFloating（{what}，{enter}）", () => s.CommitFloating(), Wait.Canvas);
            s.Undo();
            WaitForCanvas(s);
        }
    }

    private EditorSession OutlinedPhoto()
    {
        var doc = PhotoDocument();
        var layer = (RasterLayer)doc.ActiveLayer!;
        lock (doc.SyncRoot) layer.SetEffects([LayerEffect.Create(new ObjectOutlineEffect { Width = 5 })]);
        return OpenSession(doc);
    }

    /// <summary>浮動內容底下的圖層帶效果、上面又有別的圖層（由合成器畫）：拖曳中圖層像素沒變，效果一次都不該重算。</summary>
    private void DragOverOutlinedLayer()
    {
        using var s = OutlinedPhoto();
        var layer = (RasterLayer)s.Document.ActiveLayer!;
        lock (s.Document.SyncRoot) s.Document.Root.Add(new RasterLayer { Name = "上面" });
        WaitForCanvas(s);

        var renders = 0;
        void Count(LayerNode node)
        {
            if (ReferenceEquals(node, layer)) Interlocked.Increment(ref renders);
        }
        LayerEffectRenderer.LayerRendered += Count;
        try
        {
            using var small = Photo.Resize(new SKSizeI(_w / 4, _h / 4), SKFilterQuality.Low);
            Must(s.PasteImage(SKImage.FromBitmap(small), SKPointI.Empty), "貼不上去");
            WaitForCanvas(s);
            Drag(s, "帶外框的圖層上拖曳浮動內容", s.Move, P(1000, 500), P(4000, 2250), 100, Wait.Canvas);
        }
        finally
        {
            LayerEffectRenderer.LayerRendered -= Count;
        }
        Write("帶外框的圖層上貼上並拖曳：效果重算次數", renders.ToString());
    }

    /// <summary>貼上與落地裡面花在選取遮罩上的那一段（選取自己的演算法），另外量出來才看得出剩下的是誰的。</summary>
    private void SelectionPart()
    {
        var canvas = new SKRectI(0, 0, _w, _h);
        using var path = new SKPath();
        path.AddRect(SKRect.Create(_w, _h));
        SelectionMask? mask = null;
        Measure(null, "（其中的選取）貼上的矩形 FromPath", () => mask = SelectionMask.FromPath(path, canvas));
        Measure(null, "（其中的選取）落地時沒動過的 TransformedTo", () => mask!.TransformedTo(SKRect.Create(_w, _h), canvas));
        Measure(null, "（其中的選取）落地時裁回畫布 ClippedTo", () => mask!.ClippedTo(canvas));
    }

    private static void Copy(EditorSession s)
    {
        using var image = s.CopyToImage(out _);
        Must(image != null, "沒有可複製的內容");
    }

    /// <summary>跟 App 一樣：拍下快照就清掉，影像同時在背景畫。量的是介面執行緒被佔住多久。</summary>
    private static void Cut(EditorSession s)
    {
        var snapshot = CopySnapshot.OfActiveLayer(s);
        Must(snapshot != null, "沒有可剪下的內容");
        _ = Task.Run(() =>
        {
            using (snapshot) snapshot!.Render()?.Dispose();
        });
        EditCommands.EraseSelection(s);
    }
}
