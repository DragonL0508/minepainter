using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using MinePainter.App.Views;
using Xunit;

namespace MinePainter.App.Tests;

public class ProgressDialogTests
{
    /// <summary>
    /// 進度視窗只停得住它的主人，浮動面板與屬性視窗是各自獨立的視窗。轉圖時還在歷史面板點得動的話，
    /// 途中改的東西會被作業的結果整份蓋掉。
    /// </summary>
    [AvaloniaFact]
    public async Task 背景作業進行中_別的視窗收不到操作_做完就恢復()
    {
        var heard = new List<string>();
        PointerPressedEventArgs? press = null;
        var target = new Border { Background = Brushes.White, Focusable = true };
        target.PointerPressed += (_, e) =>
        {
            press = e;
            heard.Add("按下");
        };
        target.PointerWheelChanged += (_, _) => heard.Add("滾輪");
        target.KeyDown += (_, _) => heard.Add("按鍵");
        target.DoubleTapped += (_, _) => heard.Add("雙擊");
        var menu = new MenuItem();
        menu.Click += (_, _) => heard.Add("選單");

        var owner = new Window();
        var panel = new Window { Width = 200, Height = 200, Content = target };
        owner.Show();
        panel.Show();

        var round = 0;
        string[] Operate()
        {
            heard.Clear();
            var at = new Point(40 * ++round, 100); // 每回換地方按，免得湊成真的連按兩下
            panel.MouseDown(at, MouseButton.Left);
            panel.MouseUp(at, MouseButton.Left);
            panel.MouseWheel(at, new Vector(0, 1));
            panel.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            // 雙擊由框架另外發、選單項目放開才觸發：不管按下有沒有被吃掉都會來
            target.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, press!));
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return heard.ToArray();
        }

        var before = Operate();
        using var gate = new ManualResetEventSlim();
        var job = ProgressDialog.RunAsync(owner, "背景作業", _ => gate.Wait());
        var during = Operate();
        gate.Set(); // 先收工再斷言：斷言丟出去的話作業永遠不結束，後面的測試全都收不到操作
        await job;
        var after = Operate();
        panel.Close();
        owner.Close();

        string[] all = ["按下", "滾輪", "按鍵", "雙擊", "選單"];
        Assert.Equal(all, before);
        Assert.Empty(during);
        Assert.Equal(all, after);
    }

    /// <summary>等它淡出的話，每個背景作業做完都要平白多等 0.1 秒才看得到結果。</summary>
    [AvaloniaFact]
    public async Task 做完進度視窗當場就關()
    {
        var owner = new Window();
        owner.Show();
        using var gate = new ManualResetEventSlim();
        var job = ProgressDialog.RunAsync(owner, "背景作業", _ => gate.Wait());
        var closed = false;
        try
        {
            for (var i = 0; i < 1000 && owner.OwnedWindows.Count == 0; i++) await Task.Delay(10);
            var dialog = (ProgressDialog)owner.OwnedWindows.Single();
            dialog.Finish();
            closed = !dialog.IsVisible;
        }
        finally
        {
            gate.Set(); // 先收工再斷言，理由同上
            await job;
            owner.Close();
        }
        Assert.True(closed);
    }
}
