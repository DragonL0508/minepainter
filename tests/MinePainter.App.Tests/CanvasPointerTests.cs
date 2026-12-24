using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MinePainter.App.Rendering;
using MinePainter.App.Views;
using MinePainter.Core.Effects;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Layers;
using MinePainter.Core.Selections;
using MinePainter.Core.Tools;
using MinePainter.Core.Vectors;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

public class CanvasPointerTests
{
    private static EditorSession NewSession() => new(ImageCodec.CreateBlankDocument(300, 300, SKColors.White));

    private static (CanvasView Canvas, Window Window) Show(EditorSession session)
    {
        var canvas = new CanvasView { Focusable = true }; // 跟主視窗一樣，按鍵才送得到畫布
        var window = new Window { Width = 300, Height = 300, Content = canvas };
        window.Show();
        canvas.SetSession(session, ViewportTransform.Identity);
        return (canvas, window);
    }

    /// <summary>下一幀要等真的時間過去。</summary>
    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
    }

    [AvaloniaFact]
    public async Task 移動攢到下一幀才處理_放開時一段都沒少()
    {
        using var session = NewSession();
        using var path = new SKPath();
        path.AddRect(SKRect.Create(80, 80, 120, 120));
        session.Selection = SelectionMask.FromPath(path, session.Document.Bounds);
        session.ActiveTool = session.MoveSelection;
        var (canvas, window) = Show(session);
        var updates = 0;
        canvas.StateChanged += () => updates++;

        window.MouseDown(new Point(140, 140), MouseButton.Left);
        updates = 0;
        window.MouseMove(new Point(150, 145), RawInputModifiers.LeftMouseButton);
        await Until(() => updates > 0);
        Assert.True(updates > 0, "拖曳中沒有交給工具，介面沒跟著更新");
        window.MouseMove(new Point(165, 150), RawInputModifiers.LeftMouseButton);
        window.MouseUp(new Point(165, 150), MouseButton.Left);
        canvas.ClearSession(); // 文件要收了，畫面迴圈別再碰它
        window.Close();

        Assert.Equal(new SKRectI(105, 90, 225, 210), session.Selection!.Bounds);
    }

    /// <summary>以前工具會繼續拖那個已經不在的物件，一出錯整個畫布就永久停住。</summary>
    [AvaloniaFact]
    public async Task 拖著文字時按刪除_畫面不會停住_拖曳與刪除各是一步復原()
    {
        using var session = NewSession();
        var text = new TextElement { Text = "ABC", Position = new SKPoint(60, 100), FontSize = 80 };
        var layer = VectorCommands.CreateTextLayerSilently(session.Document);
        lock (session.Document.SyncRoot) layer.AddElement(text);
        session.ActiveTool = session.Move;
        var (canvas, window) = Show(session);
        var (x, y) = (Math.Round(text.FrameBounds.MidX), Math.Round(text.FrameBounds.MidY));

        window.MouseDown(new Point(x, y), MouseButton.Left);
        window.MouseMove(new Point(x + 20, y + 10), RawInputModifiers.LeftMouseButton);
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        Assert.Empty(layer.Elements);

        var frames = 0;
        canvas.FrameTick += () => frames++;
        window.MouseMove(new Point(x + 40, y + 20), RawInputModifiers.LeftMouseButton);
        await Until(() => frames > 1);
        Assert.True(frames > 1, "刪除之後再動滑鼠，畫面停住了");
        window.MouseUp(new Point(x + 40, y + 20), MouseButton.Left);

        session.Undo();
        Assert.Equal(new SKPoint(80, 110), Assert.IsType<TextElement>(Assert.Single(layer.Elements)).Position);
        session.Undo();
        Assert.Equal(text.Position, Assert.IsType<TextElement>(Assert.Single(layer.Elements)).Position);
        canvas.ClearSession();
        window.Close();
    }

    /// <summary>
    /// 有外框的群組裡，拖文字是真的在搬那一層：拖到一半就用快捷鍵換分頁的話要先收成一步，
    /// 不然字搬走了卻沒有復原可按，也沒有人知道這份改過。
    /// </summary>
    [AvaloniaFact]
    public void 拖到一半換分頁_拖的那一段照樣是一步復原()
    {
        using var session = NewSession();
        using var other = NewSession();
        var text = new TextElement { Text = "ABC", Position = new SKPoint(60, 100), FontSize = 80 };
        var layer = VectorCommands.CreateTextLayerSilently(session.Document);
        lock (session.Document.SyncRoot)
        {
            layer.AddElement(text);
            session.Document.Root.Remove(layer);
            var group = new GroupLayer();
            group.Add(layer);
            group.SetEffects([LayerEffect.Create(new ObjectOutlineEffect())]);
            session.Document.Root.Add(group);
            session.Document.ActiveLayer = layer;
        }
        session.ActiveTool = session.Move;
        other.ActiveTool = other.Move;
        var (canvas, window) = Show(session);
        var (x, y) = (Math.Round(text.FrameBounds.MidX), Math.Round(text.FrameBounds.MidY));

        window.MouseDown(new Point(x, y), MouseButton.Left);
        window.MouseMove(new Point(x + 20, y + 10), RawInputModifiers.LeftMouseButton);
        canvas.SetSession(other, ViewportTransform.Identity);
        window.MouseUp(new Point(x + 20, y + 10), MouseButton.Left);
        canvas.ClearSession();
        window.Close();

        Assert.Empty(other.History.UndoStack);
        Assert.Empty(session.DraggedLayers);
        Assert.Equal(new SKPoint(80, 110), Assert.IsType<TextElement>(Assert.Single(layer.Elements)).Position);
        Assert.Single(session.History.UndoStack);
        session.Undo();
        Assert.Equal(text.Position, Assert.IsType<TextElement>(Assert.Single(layer.Elements)).Position);
    }

    /// <summary>拖著的時候按方向鍵：以前兩邊各走各的，放開時滑鼠的位移蓋掉方向鍵走的，還多出一步復原。</summary>
    [AvaloniaFact]
    public async Task 滑鼠拖著時按方向鍵_不理()
    {
        using var session = NewSession();
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        session.ActiveTool = session.Move;
        var (canvas, window) = Show(session);
        var frames = 0;
        canvas.FrameTick += () => frames++;

        window.MouseDown(new Point(100, 100), MouseButton.Left);
        window.MouseMove(new Point(120, 110), RawInputModifiers.LeftMouseButton);
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        await Until(() => frames > 3);
        window.MouseMove(new Point(140, 120), RawInputModifiers.LeftMouseButton);
        window.MouseUp(new Point(140, 120), MouseButton.Left);
        window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        canvas.ClearSession();
        window.Close();

        Assert.Equal(new SKPointI(40, 20), layer.Offset);
        Assert.Single(session.History.UndoStack);
    }

    /// <summary>方向鍵還按著就用滑鼠去拖：前一段先收成一步，兩個動作各自復原。</summary>
    [AvaloniaFact]
    public async Task 方向鍵按著時按下滑鼠_微移先收成一步()
    {
        using var session = NewSession();
        var layer = (RasterLayer)session.Document.ActiveLayer!;
        session.ActiveTool = session.Move;
        var (canvas, window) = Show(session);

        canvas.Focus();
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        await Until(() => layer.Offset.X > 8);
        Assert.True(layer.Offset.X > 8, "前提：滑行了一段");
        window.MouseDown(new Point(100, 100), MouseButton.Left);
        Assert.Single(session.History.UndoStack);
        window.MouseMove(new Point(130, 100), RawInputModifiers.LeftMouseButton);
        window.MouseUp(new Point(130, 100), MouseButton.Left);
        canvas.ClearSession();
        window.Close();

        Assert.Equal(2, session.History.UndoStack.Count);
        session.Undo();
        session.Undo();
        Assert.Equal(SKPointI.Empty, layer.Offset);
    }

    private sealed class BrokenTool : ITool
    {
        public int Ups;
        public string Name => "壞掉的工具";
        public void OnPointerDown(ToolPointerEvent e, EditorSession session) { }
        public void OnPointerMove(ToolPointerEvent e, EditorSession session) => throw new InvalidOperationException(Name);
        public void OnPointerUp(ToolPointerEvent e, EditorSession session) => Ups++;
    }

    [AvaloniaFact]
    public async Task 工具出錯只壞那一次移動_後面的移動與放開照樣交給工具()
    {
        using var session = NewSession();
        var tool = new BrokenTool();
        session.ActiveTool = tool;
        var (canvas, window) = Show(session);
        var errors = 0; // 每次移動都出錯：回報幾次＝交給工具幾次
        Dispatcher.UIThread.UnhandledException += (_, e) => { errors++; e.Handled = true; };

        window.MouseDown(new Point(100, 100), MouseButton.Left);
        for (var i = 1; i <= 2; i++)
        {
            window.MouseMove(new Point(100 + i * 10, 100), RawInputModifiers.LeftMouseButton);
            await Until(() => errors == i);
            Assert.Equal(i, errors);
        }
        window.MouseMove(new Point(150, 100), RawInputModifiers.LeftMouseButton);
        window.MouseUp(new Point(150, 100), MouseButton.Left);
        canvas.ClearSession();
        window.Close();

        Assert.Equal(3, errors);
        Assert.Equal(1, tool.Ups);
    }
}
