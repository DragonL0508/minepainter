using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MinePainter.App.Rendering;
using MinePainter.App.Views;
using MinePainter.Core.IO;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 背景作業還沒落地時，碰得到歷史的入口都不能去動它前面的步驟：
/// 退回去的步驟會在它落地時跟著重做一起被清掉，再也回不來。
/// </summary>
[Collection("ShortcutMap")] // Ctrl+Z 是查那張表來的
public class BackgroundJobInputTests
{
    /// <summary>已經做過一步（框了 <paramref name="first"/>）的文件。</summary>
    private static EditorSession NewSession(out SelectionMask first)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 300, SKColors.White));
        using var path = new SKPath();
        path.AddRect(SKRect.Create(10, 10, 40, 40));
        first = SelectionMask.FromPath(path, session.Document.Bounds);
        SelectionCommands.SetSelection(session, first, "前一步");
        return session;
    }

    /// <summary>畫布先替手勢收尾、主體才開始在背景找：要復原的是這次圈選，不是底下那一步。</summary>
    [AvaloniaFact]
    public void 物件選取拖到一半按復原_前一步還在()
    {
        using var session = NewSession(out var first);
        session.ActiveTool = session.RectSelect;
        session.ObjectSelect = true;
        Action<bool>? finish = null;
        session.BackgroundRunner = (_, _, done) => finish = done;
        var canvas = new CanvasView { Focusable = true }; // 跟主視窗一樣，按鍵才送得到畫布
        var window = new Window { Width = 300, Height = 300, Content = canvas };
        window.Show();
        canvas.SetSession(session, ViewportTransform.Identity);

        window.MouseDown(new Point(100, 100), MouseButton.Left);
        window.MouseMove(new Point(250, 250), RawInputModifiers.LeftMouseButton);
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.NotNull(finish);
        Assert.Single(session.History.UndoStack);
        finish!(true);
        canvas.ClearSession(); // 文件要收了，畫面迴圈別再碰它
        window.Close();

        Assert.Single(session.History.UndoStack);
        Assert.Same(first, session.Selection);
    }

    /// <summary>進度視窗只擋主視窗，浮動的歷史面板照樣點得到。</summary>
    [AvaloniaFact]
    public async Task 背景作業進行中點歷史面板_不會跳()
    {
        using var session = NewSession(out _);
        var panel = new HistoryPanelContent();
        var window = new Window { Width = 216, Height = 292, Content = panel };
        window.Show();
        panel.SetSession(session);
        var list = (ListBox)panel.Content!;

        using var gate = new ManualResetEventSlim();
        var job = ProgressDialog.RunAsync(window, "背景作業", _ => gate.Wait());
        list.SelectedIndex = 0;
        Assert.Single(session.History.UndoStack);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, list.SelectedIndex); // 標示回到目前位置
        gate.Set();
        await job;

        list.SelectedIndex = 0; // 做完就照常跳
        Assert.Empty(session.History.UndoStack);
        panel.SetSession(null);
        window.Close();
    }

    /// <summary>每做一步就整份重建的話，做了幾百步之後每畫一筆都會頓一下。</summary>
    [AvaloniaFact]
    public void 歷史面板多一步或退一步_其他列不重建()
    {
        using var session = NewSession(out _);
        var panel = new HistoryPanelContent();
        panel.SetSession(session);
        var list = (ListBox)panel.Content!;
        ListBoxItem[] Rows() => list.Items.Cast<ListBoxItem>().ToArray();
        var before = Rows();

        SelectionCommands.SetSelection(session, null, "後一步");
        Dispatcher.UIThread.RunJobs();
        var after = Rows();
        Assert.Equal(["◆ 起點", "前一步", "後一步"], after.Select(row => row.Content));
        Assert.Equal(before, after[..2]);
        Assert.Equal(2, list.SelectedIndex);

        session.Undo();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(after, Rows());
        Assert.Equal(1, list.SelectedIndex);
        Assert.Same(AppTheme.TextMutedBrush, after[2].Foreground); // 可以重做的是灰的
        Assert.NotSame(AppTheme.TextMutedBrush, after[1].Foreground);

        SelectionCommands.SetSelection(session, null, "換一條路"); // 灰的那一列換成新的一步
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["◆ 起點", "前一步", "換一條路"], Rows().Select(row => row.Content));
        Assert.NotSame(AppTheme.TextMutedBrush, after[2].Foreground);
        panel.SetSession(null);
        Assert.Empty(list.Items);
    }
}
