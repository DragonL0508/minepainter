using System.IO.Pipes;
using MinePainter.App.Services;
using Xunit;

namespace MinePainter.App.Tests;

public class SingleInstanceTests
{
    [Fact]
    public async Task 視窗關了行程還沒結束_這時點開的檔案要自己開新視窗()
    {
        SingleInstance.Suffix = Guid.NewGuid().ToString("N"); // 使用者可能正開著 MinePainter，不能接到他那一份
        var received = new TaskCompletionSource<string[]>();
        Assert.False(SingleInstance.TryPassToRunning([]), "第一個要自己跑");
        SingleInstance.StartServer(files => received.TrySetResult(files));

        // 視窗還開著：別的行程送來的檔案收得到
        using (var other = new NamedPipeClientStream(".", SingleInstance.PipeName, PipeDirection.Out))
        {
            other.Connect(10_000);
            other.Write("a.png\nb.png"u8);
        }
        var opened = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["a.png", "b.png"], opened);

        SingleInstance.Stop(); // 視窗關了，行程還在等剪貼簿放好
        Assert.False(SingleInstance.TryPassToRunning(["c.png"]), "檔案交給收尾中的那份，沒有人會開");

        // 管線也要讓出來，不然新的那份收不到之後點開的檔案
        var deadline = Environment.TickCount64 + 10_000;
        while (true)
        {
            try
            {
                using var next = new NamedPipeServerStream(SingleInstance.PipeName, PipeDirection.In, 1);
                break;
            }
            catch (Exception) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
            }
        }
    }
}
