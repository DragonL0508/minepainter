using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using MinePainter.App.Rendering;
using MinePainter.App.Views;
using MinePainter.Core.Compositing;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>滑鼠還沒放開就按快捷鍵：畫到一半的那一筆先自己落地成一步。</summary>
[Collection("ShortcutMap")] // Ctrl+Z 是查那張表來的
public class CanvasGestureTests
{
    private static EditorSession NewSession()
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 300, SKColors.White));
        session.ActiveTool = session.Brush;
        return session;
    }

    /// <summary>從 (50, 50) 拖到 (150, 50)，還沒放開。</summary>
    private static (CanvasView Canvas, Window Window) DrawHalfway(EditorSession session)
    {
        var canvas = new CanvasView { Focusable = true }; // 跟主視窗一樣，按鍵才送得到畫布
        var window = new Window { Width = 300, Height = 300, Content = canvas };
        window.Show();
        canvas.SetSession(session, ViewportTransform.Identity);
        window.MouseDown(new Point(50, 50), MouseButton.Left);
        window.MouseMove(new Point(150, 50), RawInputModifiers.LeftMouseButton);
        return (canvas, window);
    }

    private static void ReleaseAndClose(CanvasView canvas, Window window)
    {
        window.MouseUp(new Point(150, 50), MouseButton.Left);
        canvas.ClearSession(); // 文件要收了，畫面迴圈別再碰它
        window.Close();
    }

    private static SKColor PixelAt(EditorSession session, int x, int y)
    {
        using var image = Compositor.RenderComposite(session.Document);
        using var bitmap = SKBitmap.FromImage(image);
        return bitmap.GetPixel(x, y);
    }

    /// <summary>旋轉換掉整份內容：沒先落地的話那一筆會不見，放開滑鼠時歷史還多出一步空的。</summary>
    [AvaloniaFact]
    public void 畫到一半按旋轉_這一筆還在_放開不會多一步()
    {
        using var session = NewSession();
        var (canvas, window) = DrawHalfway(session);
        canvas.FinishGestures(); // 每個指令的共同前置（MainWindow.CommitPending）做的第一件事
        DocumentCommands.ApplyGeometry(session, GeometryOp.Rotate180, "旋轉 180°");
        ReleaseAndClose(canvas, window);

        Assert.Equal(2, session.History.UndoStack.Count); // 這一筆、旋轉
        Assert.Equal(SKColors.Black, PixelAt(session, 199, 249));
        session.Undo();
        Assert.Equal(SKColors.Black, PixelAt(session, 100, 50));
    }

    [AvaloniaFact]
    public void 畫到一半按復原_退掉的是這一筆_重做拿得回來()
    {
        using var session = NewSession();
        session.History.Push(new ActionHistoryEntry("前一步", SKRectI.Empty, _ => { }, _ => { }));
        var (canvas, window) = DrawHalfway(session);
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        var lastStep = session.History.UndoLabel;
        var undone = PixelAt(session, 100, 50);
        window.KeyPressQwerty(PhysicalKey.Y, RawInputModifiers.Control);
        ReleaseAndClose(canvas, window);

        Assert.Equal("前一步", lastStep);
        Assert.Equal(SKColors.White, undone);
        Assert.Equal(2, session.History.UndoStack.Count);
        Assert.Equal(SKColors.Black, PixelAt(session, 100, 50));
    }
}
