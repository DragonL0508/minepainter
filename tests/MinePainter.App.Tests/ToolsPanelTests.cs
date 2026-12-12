using Avalonia.Headless.XUnit;
using MinePainter.App.Views;
using Xunit;

namespace MinePainter.App.Tests;

public class ToolsPanelTests
{
    /// <summary>不常用的工具收起來時，用快捷鍵切過去要自動展開，不然面板上看不到目前的工具。</summary>
    [AvaloniaFact]
    public void 切到收起來的工具_自動展開()
    {
        var panel = new ToolsPanelContent();
        panel.SetActive("brush");
        var before = panel.ExtrasVisible;
        panel.SetActive("skinhead");
        Assert.True(panel.ExtrasVisible);
        Assert.True(before == Services.AppSettings.Instance.ShowExtraTools, "一般工具不該動到展開狀態");
    }
}
