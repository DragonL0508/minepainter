using MinePainter.Core.IO;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>
/// 搬選取範圍、拉選取框的把手：途中只發布「來源＋變換」，放開才從手勢開始那份一次變形到位。
/// 每一步都重算遮罩的話，大張相片上的魔術棒選取一步要 0.4 秒（2026-12-24）。
/// </summary>
public class SelectionGestureTests
{
    private const string First = "橢圓選取";

    /// <summary>一個邊帶抗鋸齒的橢圓選取，Bounds 大約 (100,120)–(301,261)。</summary>
    private static EditorSession NewSession(out SelectionMask start)
    {
        var session = new EditorSession(ImageCodec.CreateBlankDocument(600, 500, SKColors.White));
        using var path = new SKPath();
        path.AddOval(new SKRect(100.4f, 120.3f, 300.6f, 260.7f));
        start = SelectionMask.FromPath(path, session.Document.Bounds);
        SelectionCommands.SetSelection(session, start, First);
        session.ActiveTool = session.MoveSelection;
        return session;
    }

    private static ToolPointerEvent At(float x, float y) => new(new SKPoint(x, y), 1f);

    private static void AssertSame(SelectionMask expected, SelectionMask? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Bounds, actual!.Bounds);
        for (var y = 0; y < 500; y++)
        for (var x = 0; x < 600; x++)
            if (expected.CoverageAt(x, y) != actual.CoverageAt(x, y))
                Assert.Fail($"({x},{y}) 覆蓋度應為 {expected.CoverageAt(x, y)}，得到 {actual.CoverageAt(x, y)}");
    }

    [Fact]
    public void 拉把手_途中不重算遮罩_放開等於從起點一次變形()
    {
        using var session = NewSession(out var start);
        var frame = session.SelectionHandles!.Value;
        var handles = new HandleDragController();
        Assert.True(handles.TryBegin(session, new SKPoint(frame.Right, frame.Bottom), 10f));

        foreach (var (x, y) in new[] { (350f, 300f), (580f, 444f), (120f, 130f), (420f, 310f) })
        {
            handles.Continue(session, new SKPoint(x, y), ToolModifiers.None);
            Assert.Same(start, session.Selection);
            Assert.Equal(new SKRect(frame.Left, frame.Top, x, y), session.SelectionHandles!.Value); // 框跟著手走
            // 螞蟻線畫的是「來源套上矩陣」，要跟框重合
            var ants = session.SelectionPreview!.Matrix.MapRect(session.SelectionPreview.Source.Bounds);
            Assert.Equal(x, ants.Right, 2);
            Assert.Equal(y, ants.Bottom, 2);
        }
        handles.End(session);

        Assert.Null(session.SelectionPreview);
        AssertSame(start.TransformedTo(new SKRect(frame.Left, frame.Top, 420, 310), session.Document.Bounds)!, session.Selection);
        Assert.Equal("調整選取範圍", session.History.UndoLabel);

        session.Undo();
        Assert.Same(start, session.Selection);
        Assert.Equal(First, session.History.UndoLabel); // 整趟只有一步
        session.Redo();
        Assert.Equal(420, session.Selection!.Bounds.Right);
    }

    [Fact]
    public void 搬選取_拖出畫布再拖回來_跟一步搬到一樣()
    {
        using var session = NewSession(out var start);
        var tool = session.MoveSelection;
        tool.OnPointerDown(At(200, 200), session);
        tool.OnPointerMove(At(520, 200), session); // 右半在畫布外
        tool.OnPointerMove(At(2000, 200), session); // 整個在畫布外
        tool.OnPointerMove(At(230, 260), session);
        Assert.Same(start, session.Selection);
        tool.OnPointerUp(At(230, 260), session);

        AssertSame(start.Translated(30, 60, session.Document.Bounds), session.Selection);
        session.Undo();
        Assert.Same(start, session.Selection);
        Assert.Equal(First, session.History.UndoLabel);
    }

    /// <summary>整個拖出畫布就沒東西可選了：停在上一個還看得到的位置，不能變成「有選取、什麼都沒選到」。</summary>
    [Fact]
    public void 整個拖出畫布_停在上一步()
    {
        using var session = NewSession(out var start);
        var tool = session.MoveSelection;
        tool.OnPointerDown(At(200, 200), session);
        tool.OnPointerMove(At(450, 210), session);
        tool.OnPointerMove(At(2000, 200), session);
        tool.OnPointerUp(At(2000, 200), session);
        AssertSame(start.Translated(250, 10, session.Document.Bounds), session.Selection);
    }

    /// <summary>拖曳中的框＝放開之後的選取範圍；橢圓只剩一角在畫布內時，框要貼著那一角而不是整個被切的矩形。</summary>
    [Theory]
    [InlineData(400, 0)]
    [InlineData(-250, -200)]
    [InlineData(370, 290)]
    public void 有一部分在畫布外_框貼著還看得到的部分(int dx, int dy)
    {
        using var session = NewSession(out _);
        var tool = session.MoveSelection;
        tool.OnPointerDown(At(200, 200), session);
        tool.OnPointerMove(At(200 + dx, 200 + dy), session);
        var frame = session.SelectionHandles!.Value;
        tool.OnPointerUp(At(200 + dx, 200 + dy), session);

        SKRect landed = session.Selection!.Bounds;
        Assert.Equal(landed, frame);
        Assert.Equal(landed, session.SelectionHandles!.Value);
    }

    [Fact]
    public void 拖回原位_不留空的復原步驟()
    {
        using var session = NewSession(out var start);
        var tool = session.MoveSelection;
        tool.OnPointerDown(At(200, 200), session);
        tool.OnPointerMove(At(300, 200), session);
        tool.OnPointerMove(At(200.3f, 199.8f), session);
        tool.OnPointerUp(At(200.3f, 199.8f), session);

        Assert.Same(start, session.Selection);
        Assert.Null(session.SelectionPreview);
        Assert.Equal(First, session.History.UndoLabel);
    }

    /// <summary>拖到一半來了別的操作（存檔、選單指令、換工具、復原）：先落地成一步，之後那趟手勢的餘波不能再動選取。</summary>
    [Theory]
    [InlineData("指令")]
    [InlineData("換工具")]
    [InlineData("復原")]
    public void 拖到一半被打斷_先落地(string interruption)
    {
        using var session = NewSession(out var start);
        var tool = session.MoveSelection;
        tool.OnPointerDown(At(200, 200), session);
        tool.OnPointerMove(At(240, 230), session);
        Assert.True(session.HasPendingEdits);

        var expected = start.Translated(40, 30, session.Document.Bounds);
        switch (interruption)
        {
            case "指令":
                session.CommitPendingEdits();
                break;
            case "換工具":
                session.ActiveTool = session.Brush;
                break;
            default: // 復原的是「搬選取」這一步，不是更早那一步
                Assert.True(session.Undo());
                Assert.Equal("移動選取範圍", session.History.RedoLabel);
                expected = start;
                break;
        }
        Assert.Null(session.SelectionPreview);
        AssertSame(expected, session.Selection);
        var landed = session.Selection;

        if (interruption != "復原") tool.OnPointerMove(At(300, 300), session);
        tool.OnPointerUp(At(300, 300), session);
        Assert.Same(landed, session.Selection);
    }

    /// <summary>手勢途中選取被清掉：預覽跟著收，畫面上不能留著一圈沒有主人的螞蟻線。</summary>
    [Fact]
    public void 拖到一半取消選取_預覽一起收掉()
    {
        using var session = NewSession(out _);
        var tool = session.MoveSelection;
        tool.OnPointerDown(At(200, 200), session);
        tool.OnPointerMove(At(240, 230), session);
        SelectionCommands.SetSelection(session, null, "取消選取");
        Assert.Null(session.SelectionPreview);
        Assert.Null(session.SelectionHandles);

        tool.OnPointerMove(At(260, 230), session);
        tool.OnPointerUp(At(260, 230), session);
        Assert.Null(session.Selection);
    }
}
