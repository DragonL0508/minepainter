using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using MinePainter.App.Views;
using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 圖層面板的按鈕要先把進行中的編輯落地再動結構（選單版走 RunCommand 本來就會）。
/// 以前是做完才收：變形框還開著就按刪除，復原時「變形」那一步找不到圖層、整步消失。
/// </summary>
public class LayersPanelPendingEditTests
{
    [AvaloniaFact]
    public void 變形框還開著就按刪除_復原兩次回到變形前()
    {
        var doc = new Document(256, 256);
        var layer = new RasterLayer { Name = "a" };
        lock (doc.SyncRoot)
        {
            doc.Root.Add(new RasterLayer { Name = "底" });
            doc.Root.Add(layer);
            layer.Surface.Fill(new SKRectI(40, 40, 100, 100), SKColors.Red);
            doc.ActiveLayer = layer;
        }
        var session = new EditorSession(doc);
        var panel = new LayersPanel();
        var window = new Window { Width = 320, Height = 480, Content = panel };
        window.Show();
        panel.SetSession(session);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        session.ActiveTool = session.Move;

        var t = session.BeginTransform()!;
        t.TargetRect = new SKRect(t.SourceRect.Left, t.SourceRect.Top,
            t.SourceRect.Left + t.SourceRect.Width * 2, t.SourceRect.Top + t.SourceRect.Height * 2);
        t.Apply(preview: false);

        panel.OnDeleteLayer(null, new RoutedEventArgs());
        Assert.Null(layer.Document);
        Assert.Null(session.Transform); // 變形已先落地，不會留一個框在被刪掉的圖層上

        Assert.True(session.Undo()); // 復原刪除
        Assert.Same(doc, layer.Document);
        Assert.True(layer.Surface.ExactContentBounds().Width > 100, "圖層回來時應該是變形後的樣子");

        Assert.True(session.Undo()); // 復原變形
        Assert.Equal(60, layer.Surface.ExactContentBounds().Width);
        window.Close();
    }
}
