using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MinePainter.App.Controls;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>浮動面板：內容是常駐控制項，外面的視窗被關掉就重建一個來裝。</summary>
public class PanelWindowTests
{
    [AvaloniaFact]
    public void 面板關掉之後_內容裝得進重建的那個()
    {
        var content = new Border();
        var panel = new PanelWindow("工具", content, 86);
        panel.Show();
        panel.AllowClose();
        Assert.True(panel.IsClosed);

        var rebuilt = new PanelWindow("工具", content, 86);
        rebuilt.Show();
        Assert.True(content.IsAttachedToVisualTree());
        rebuilt.AllowClose();
    }
}
