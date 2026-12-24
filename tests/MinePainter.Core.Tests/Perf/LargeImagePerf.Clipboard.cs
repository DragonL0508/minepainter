using MinePainter.Core.History;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    /// <summary>
    /// 剪貼簿的 Core 那一半。系統剪貼簿本身（編 DIB／PNG、交給 Windows）在 App 專案，
    /// 這裡碰不到也不該碰 —— 測試不能動使用者的剪貼簿。
    /// </summary>
    [Fact]
    public void ClipboardOps() => Run("剪貼簿", () =>
    {
        Scene(CopyAndCut);
        Scene(PasteAndFloat);
        Scene(LiftWithMoveTool);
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
        Measure(s, "CommitFloating（貼上落地）", s.CommitFloating, Wait.Canvas);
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
        Measure(s, "CommitFloating（提起的內容落地）", s.CommitFloating, Wait.Canvas);
        UndoRedo(s, "移動選取內容", restore: true);
    }

    private static void Copy(EditorSession s)
    {
        using var image = s.CopyToImage(out _);
        Must(image != null, "沒有可複製的內容");
    }

    private static void Cut(EditorSession s)
    {
        Copy(s);
        EditCommands.EraseSelection(s);
    }
}
