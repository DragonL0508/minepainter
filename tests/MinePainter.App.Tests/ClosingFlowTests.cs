using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MinePainter.App.Views;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 按 ✕ 時沒存的文件一份都不能漏問：漏掉的那份會連同它的自動備份一起消失。
/// MainWindow 在測試裡建不起來（會動到檔案關聯與真的備份），所以拿一個空視窗接上同一套流程。
/// </summary>
public class ClosingFlowTests
{
    private sealed class Harness
    {
        public Window Window { get; } = new();
        public SemaphoreSlim OpenGate { get; } = new(1, 1);
        public List<string> Unsaved { get; } = [];
        public List<string> Asked { get; } = [];
        public Func<UnsavedChoice> Answer { get; set; } = () => UnsavedChoice.Discard;
        public Task Backup { get; set; } = Task.CompletedTask;
        public int NotClosed { get; private set; }

        public Harness(params string[] unsaved)
        {
            Unsaved.AddRange(unsaved);
            var flow = new ClosingFlow<string>(Window, OpenGate, () => Unsaved, doc =>
            {
                Asked.Add(doc);
                return Task.FromResult(Answer());
            }, () => Backup, () => NotClosed++);
            Window.Closing += flow.OnClosing;
            Window.Show();
        }

        public void PressClose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void 沒有要問的_當場就關()
    {
        var app = new Harness();
        app.Window.Close();
        Assert.False(app.Window.IsVisible);
    }

    [AvaloniaFact]
    public void 開檔或復原到一半按關閉_等它掛好_連那一份一起問()
    {
        var app = new Harness("甲");
        Assert.True(app.OpenGate.Wait(0)); // 開檔與復原備份的期間都拿著它
        app.PressClose();
        app.PressClose(); // 等不及再按一次，不能變成問兩輪
        Assert.Empty(app.Asked);
        Assert.True(app.Window.IsVisible);

        app.Unsaved.Add("乙"); // 復原回來的文件一掛上就是沒存過的
        app.OpenGate.Release();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["甲", "乙"], app.Asked);
        Assert.False(app.Window.IsVisible);
    }

    [AvaloniaFact]
    public void 問的時候別份又被改過_那一份也要問()
    {
        var app = new Harness("甲");
        app.Answer = () =>
        {
            if (app.Asked.Count == 1) app.Unsaved.Add("乙"); // 提示只擋主視窗，浮動面板照樣點得到
            return UnsavedChoice.Discard;
        };
        app.PressClose();
        Assert.Equal(["甲", "乙"], app.Asked);
        Assert.False(app.Window.IsVisible);
    }

    [AvaloniaFact]
    public void 取消關閉_檔案照樣開得了_下次重新問()
    {
        var app = new Harness("甲") { Answer = () => UnsavedChoice.Cancel };
        app.PressClose();
        Assert.True(app.Window.IsVisible);
        Assert.Equal(1, app.NotClosed);
        Assert.Equal(1, app.OpenGate.CurrentCount); // 沒還的話，之後什麼檔都開不了

        app.PressClose();
        Assert.Equal(["甲", "甲"], app.Asked);
    }

    [AvaloniaFact]
    public void 問完卻被子視窗擋下來_下次要重新問()
    {
        var app = new Harness("甲");
        var busy = true;
        var child = new Window(); // 例如問的時候才開始跑的進度視窗
        child.Closing += (_, e) => e.Cancel = busy;
        app.Answer = () =>
        {
            child.Show(app.Window);
            return UnsavedChoice.Discard;
        };
        app.PressClose();
        Assert.True(app.Window.IsVisible);
        Assert.Equal(1, app.NotClosed);
        Assert.Equal(1, app.OpenGate.CurrentCount);

        busy = false;
        app.Answer = () => UnsavedChoice.Cancel;
        app.PressClose();
        Assert.Equal(["甲", "甲"], app.Asked); // 記著「問過了」的話，這一下會不問就關，後來改的連同備份一起沒了
        Assert.True(app.Window.IsVisible);
    }

    [AvaloniaFact]
    public async Task 存檔存到一半按關閉_等它寫完_剛存好的不再問()
    {
        var app = new Harness("甲");
        using var finish = new ManualResetEventSlim();
        var save = ProgressDialog.RunAsync(app.Window, "儲存專案", _ =>
        {
            finish.Wait();
            app.Unsaved.Clear();
        });
        app.PressClose(); // 進度視窗 150 ms 後才出來擋，這一下按得到
        Assert.True(app.Window.IsVisible);

        finish.Set();
        await save;
        for (var i = 0; i < 1000 && app.Window.IsVisible; i++) await Task.Delay(10);
        Assert.False(app.Window.IsVisible);
        Assert.Empty(app.Asked);
    }

    [AvaloniaFact]
    public void 自動備份寫到一半_等它寫完才關()
    {
        var backup = new TaskCompletionSource();
        var app = new Harness { Backup = backup.Task };
        app.PressClose();
        Assert.True(app.Window.IsVisible);

        backup.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.False(app.Window.IsVisible);
    }
}
