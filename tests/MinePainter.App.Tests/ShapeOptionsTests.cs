using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using MinePainter.App.Controls;
using MinePainter.App.Services;
using MinePainter.App.Views;
using Xunit;

namespace MinePainter.App.Tests;

public class ShapeOptionsTests
{
    /// <summary>圓角勾過、半徑調過，下次開程式還在，不必每次重勾。</summary>
    [AvaloniaFact]
    public void 圓角與半徑_下次開程式照舊()
    {
        var changes = 0;
        (CheckBox Rounded, NumberBox Radius) Open(AppSettings from)
        {
            var (check, box) = (new CheckBox(), new NumberBox { Minimum = 1, Maximum = 1000, AdaptiveStep = true });
            MainWindow.RememberCorners(check, box, from, () => changes++);
            return (check, box);
        }

        var settings = new AppSettings();
        var (rounded, radius) = Open(settings);
        Assert.Equal((false, false, 20), (rounded.IsChecked, radius.IsEnabled, radius.Value));

        rounded.IsChecked = true;
        radius.StepBy(1);
        Assert.Equal(2, changes); // 工具當場跟著換

        settings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        (rounded, radius) = Open(settings);
        Assert.Equal((true, true, 25), (rounded.IsChecked, radius.IsEnabled, radius.Value));
        Assert.Equal(2, changes);
    }
}
