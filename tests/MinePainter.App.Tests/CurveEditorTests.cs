using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MinePainter.App.Controls;
using Xunit;

namespace MinePainter.App.Tests;

public class CurveEditorTests
{
    /// <summary>
    /// 調整參數是不可變的，「參數沒變就不重算」也靠新舊相比。編輯器給出去的控制點要是還會跟著拖曳變，
    /// 手上的舊參數就永遠等於新參數，拖曲線畫面不會動。
    /// </summary>
    [AvaloniaFact]
    public void 給出去的曲線是那一刻的樣子_繼續拖不會跟著變()
    {
        var editor = new CurveEditor();
        var window = new Window { Width = 320, Height = 320, Content = editor };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var middle = editor.TranslatePoint(new Point(editor.Bounds.Width / 2, editor.Bounds.Height / 2), window)!.Value;
        try
        {
            window.MouseDown(middle, MouseButton.Left); // 按在線上：長出一個新控制點
            window.MouseMove(new Point(middle.X, middle.Y - 30));
            var taken = editor.Curves;
            Assert.Equal(3, taken[0].Count);
            var height = taken[0][1].Y;

            window.MouseMove(new Point(middle.X, middle.Y - 60));

            Assert.Equal(height, taken[0][1].Y);
            Assert.True(editor.Curves[0][1].Y > height, "前提：真的有拖到");
            window.MouseUp(new Point(middle.X, middle.Y - 60), MouseButton.Left);
        }
        finally
        {
            window.Close();
        }
    }
}
