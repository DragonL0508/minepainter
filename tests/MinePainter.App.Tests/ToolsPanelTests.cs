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

    /// <summary>併格之後每個有快捷鍵的工具都還在面板上找得到那一格（不然切過去面板上沒有高亮）。</summary>
    [AvaloniaFact]
    public void 每個工具都有自己的一格()
    {
        var panel = new ToolsPanelContent();
        foreach (var key in new[] { "brush", "pencil", "eraser", "bgeraser", "eyedropper", "move", "moveselection", "rectselect", "ellipseselect", "lasso", "wand", "fill", "text", "shape", "line", "pen", "node", "skinhead" })
        {
            Assert.Contains(ToolsPanelContent.VariantsOf(key), v => v.Key == key);
            Assert.NotNull(panel.ButtonFor(key));
        }
        Assert.Same(panel.ButtonFor("rectselect"), panel.ButtonFor("ellipseselect"));
        // 套索、魔術棒、移動選取範圍各自一顆（使用者 2026-12-24：併進去太難找）
        Assert.NotSame(panel.ButtonFor("rectselect"), panel.ButtonFor("wand"));
        Assert.NotSame(panel.ButtonFor("rectselect"), panel.ButtonFor("lasso"));
        Assert.NotSame(panel.ButtonFor("move"), panel.ButtonFor("moveselection"));
        Assert.Same(panel.ButtonFor("pen"), panel.ButtonFor("node"));
    }

    /// <summary>一格只有一顆鈕：點它要回到這一格上次用的那一種，不是每次都跳回第一種。</summary>
    [AvaloniaFact]
    public void 點一格_回到上次用的那一種()
    {
        var panel = new ToolsPanelContent();
        string? selected = null;
        panel.ToolSelected += key => selected = key;

        panel.SetActive("ellipseselect");
        panel.SetActive("brush");
        panel.ButtonFor("rectselect")!.IsChecked = true;
        Assert.Equal("ellipseselect", selected);
    }
}
