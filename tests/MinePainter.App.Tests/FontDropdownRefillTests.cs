using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MinePainter.App.Services;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 字型下拉（含圖釘的樣板）：打開、釘選後重填、再打開都不能炸。
/// 2026-12-23 樣板在每建一列時把文字寬度再減一次，捲幾列就減成負數，開下拉就「發生未預期的錯誤」。
/// </summary>
public class FontDropdownRefillTests
{
    [AvaloniaFact]
    public void 有圖釘的字型下拉_重填後反覆打開不會炸()
    {
        var names = Enumerable.Range(0, 400).Select(i => $"Font {i:000}").ToArray();
        var combo = new ComboBox
        {
            Width = 190, MaxDropDownHeight = 420,
            ItemTemplate = FontCatalog.FamilyItemTemplate(150, pinnable: true),
            SelectionBoxItemTemplate = FontCatalog.SelectionBoxTemplate(),
            ItemsSource = names,
            SelectedIndex = 200,
        };
        var window = new Window { Width = 400, Height = 600, Content = combo };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        for (var round = 0; round < 3; round++)
        {
            combo.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();

            // 釘選：下拉開著時把某一個搬到最前面，選取留在原本那個字型
            var keep = combo.SelectedItem;
            var refilled = names.OrderBy(n => n == $"Font {203 + round:000}" ? 0 : 1).ToArray();
            combo.ItemsSource = refilled;
            combo.SelectedIndex = Array.IndexOf(refilled, keep);
            Dispatcher.UIThread.RunJobs();

            combo.IsDropDownOpen = false;
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal("Font 200", combo.SelectedItem);
        window.Close();
    }
}
