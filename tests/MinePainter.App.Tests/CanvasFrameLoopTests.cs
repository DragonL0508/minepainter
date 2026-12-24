using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MinePainter.App.Views;
using Xunit;

namespace MinePainter.App.Tests;

public class CanvasFrameLoopTests
{
    [AvaloniaFact]
    public void 某一幀出錯_畫布之後照樣每幀更新()
    {
        // 例外從每幀的回呼裡丟出去的話，Avalonia 那一趟繪製會整個中斷，之後誰要求重畫都沒用
        var canvas = new CanvasView();
        var window = new Window { Width = 200, Height = 200, Content = canvas };
        window.Show();
        var frames = 0;
        canvas.FrameTick += () =>
        {
            if (++frames == 1) throw new InvalidOperationException("這一幀出錯");
        };

        var failed = false;
        for (var i = 0; i < 200 && frames < 3; i++)
        {
            canvas.InvalidateVisual();
            try
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
            catch (InvalidOperationException)
            {
                failed = true;
            }
        }
        window.Close();

        Assert.True(failed, "第一幀沒有照預期出錯，這個測試沒有測到東西");
        Assert.True(frames >= 3, $"出錯之後只再跑了 {frames - 1} 幀");
    }
}
