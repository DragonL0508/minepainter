using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MinePainter.App.Views;
using MinePainter.Core.IO;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>什麼算「內容變了」（見 CanvasView.Redraw）：內容序號沒換的幀只把上一幀再貼一次，不取文件鎖。</summary>
public class CanvasRedrawTests
{
    [AvaloniaFact]
    public void 滑鼠只是經過不算內容變了_工具按著或文件動了就算()
    {
        using var session = FrameStage.Open(ImageCodec.CreateBlankDocument(256, 256, SKColors.White));
        var view = new CanvasView();
        var window = new Window { Width = 400, Height = 300, Content = view };
        window.Show();
        view.SetSession(session);
        Dispatcher.UIThread.RunJobs();
        window.MouseMove(new Point(100, 100));
        var moves = 0;
        view.PointerDocMoved += _ => moves++;

        // 250 ms 的心跳、別的測試算完的效果偶爾會插進來換號；滑鼠移動自己不換的話，總等得到連續五步都沒換
        var quiet = 0;
        for (var i = 1; quiet < 5; i++)
        {
            Assert.True(i < 2000, "每次移動都被當成內容變了");
            var before = view.ContentSerial;
            window.MouseMove(new Point(100 + i % 50, 100));
            quiet = view.ContentSerial == before ? quiet + 1 : 0;
        }
        Assert.True(moves >= 5); // 真的有送到畫布

        window.MouseDown(new Point(120, 120), MouseButton.Left);
        for (var i = 1; i <= 10; i++)
        {
            var before = view.ContentSerial;
            window.MouseMove(new Point(120 + i, 120), RawInputModifiers.LeftMouseButton);
            Assert.NotEqual(before, view.ContentSerial);
        }
        window.MouseUp(new Point(130, 120), MouseButton.Left);

        var serial = view.ContentSerial;
        session.Document.NotifyChanged(session.Document.Bounds);
        Assert.NotEqual(serial, view.ContentSerial);
        window.Close();
    }
}
