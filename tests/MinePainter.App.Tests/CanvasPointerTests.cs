using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using MinePainter.App.Rendering;
using MinePainter.App.Views;
using MinePainter.Core.IO;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

public class CanvasPointerTests
{
    [AvaloniaFact]
    public async Task 移動攢到下一幀才處理_放開時一段都沒少()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 300, SKColors.White));
        using var path = new SKPath();
        path.AddRect(SKRect.Create(80, 80, 120, 120));
        session.Selection = SelectionMask.FromPath(path, session.Document.Bounds);
        session.ActiveTool = session.MoveSelection;
        var canvas = new CanvasView();
        var window = new Window { Width = 300, Height = 300, Content = canvas };
        window.Show();
        canvas.SetSession(session, ViewportTransform.Identity);
        var updates = 0;
        canvas.StateChanged += () => updates++;

        window.MouseDown(new Point(140, 140), MouseButton.Left);
        updates = 0;
        window.MouseMove(new Point(150, 145), RawInputModifiers.LeftMouseButton);
        for (var i = 0; i < 200 && updates == 0; i++) await Task.Delay(10); // 下一幀要等真的時間過去
        Assert.True(updates > 0, "拖曳中沒有交給工具，介面沒跟著更新");
        window.MouseMove(new Point(165, 150), RawInputModifiers.LeftMouseButton);
        window.MouseUp(new Point(165, 150), MouseButton.Left);
        canvas.ClearSession(); // 文件要收了，畫面迴圈別再碰它
        window.Close();

        Assert.Equal(new SKRectI(105, 90, 225, 210), session.Selection!.Bounds);
    }
}
