using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Tiles;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>復原要整份重算的步驟（翻轉、旋轉）放背景跑，期間畫面與介面照常（README 鐵律 2）。</summary>
public class BackgroundUndoTests
{
    private static ActionHistoryEntry Step(string label) => new(label, SKRectI.Empty, _ => { }, _ => { });

    [Theory, InlineData(true), InlineData(false)]
    public async Task 步驟做到一半_介面照樣問得到歷史_要重算的不握文件鎖(bool recomputes)
    {
        using var doc = ImageCodec.CreateBlankDocument(64, 64, SKColors.White);
        using var history = new HistoryManager(doc);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var locked = false;
        var released = false;
        history.Push(new ActionHistoryEntry("一步", SKRectI.Empty, undo: d =>
        {
            locked = Monitor.IsEntered(d.SyncRoot);
            started.Set();
            released = release.Wait(TimeSpan.FromSeconds(10));
        }, redo: _ => { }) { Recomputes = recomputes });

        var undo = Task.Run(() => history.Undo());
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(history.CanUndo); // 還沒做完，所以還在；重點是問的人不能被它擋住
        Assert.Single(history.UndoStack);
        release.Set();

        Assert.True(await undo);
        Assert.True(released, "步驟做完之前問不到歷史：介面一刷新就跟著它停住");
        Assert.Equal(!recomputes, locked);
        Assert.False(history.CanUndo);
        Assert.True(history.CanRedo);
    }

    [Fact]
    public void 路上有要重算的步驟才交給介面放背景_其餘當場做完()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 200, SKColors.White));
        var jobs = new List<string>();
        session.BackgroundRunner = (title, work, finish) =>
        {
            jobs.Add(title);
            work();
            finish(true);
        };
        session.History.Push(Step("前"));
        DocumentCommands.ApplyGeometry(session, GeometryOp.Rotate90CW, "旋轉");
        session.History.Push(Step("後"));

        Assert.True(session.Undo()); // 退「後」：丟背景的話，按住 Ctrl+Z 會漏掉按鍵
        Assert.Empty(jobs);
        Assert.True(session.Undo()); // 退旋轉
        Assert.Equal(["復原"], jobs);
        Assert.Equal(300, session.Document.Width);
        Assert.True(session.Undo()); // 退「前」
        Assert.False(session.Undo()); // 到底了
        Assert.Single(jobs);

        session.JumpTo(3); // 一路重做，跨過旋轉
        Assert.Equal(["復原", "跳到歷史記錄"], jobs);
        Assert.Equal(200, session.Document.Width);
        Assert.False(session.Redo()); // 到頂了

        session.JumpTo(1);
        Assert.True(session.Redo()); // 重做旋轉
        Assert.Equal("重做", jobs[^1]);
        Assert.Equal(200, session.Document.Width);
    }

    [Fact]
    public void 歷史列到一半背景推進新步驟_照樣列完()
    {
        using var doc = ImageCodec.CreateBlankDocument(64, 64, SKColors.White);
        using var history = new HistoryManager(doc);
        for (var i = 0; i < 3; i++) history.Push(Step("做過的"));

        var listed = 0;
        foreach (var _ in history.UndoStack)
        {
            history.Push(Step("背景剛做完的"));
            listed++;
        }

        Assert.Equal(3, listed);
    }
}
