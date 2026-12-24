using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MinePainter.App.Controls;

namespace MinePainter.App.Views;

/// <summary>
/// 背景工作的進度對話框（存檔／匯出用）。不可被使用者關閉（無 ✕、吃掉 Esc、
/// 攔下 Closing），工作完成時由 <see cref="Finish"/> 收掉。
/// 一般不直接 new，走 <see cref="RunAsync"/>：工作丟背景執行緒，
/// 150ms 內完成就完全不顯示對話框（小文件存檔不閃視窗）。
/// </summary>
public sealed class ProgressDialog : ModalDialog
{
    private readonly ProgressBar _bar = new()
    {
        Minimum = 0,
        Maximum = 1,
        Height = 16,
        IsIndeterminate = true, // 第一次 Report 前先跑不定長度動畫
        Foreground = AppTheme.ProgressBrush, // 不吃 Windows 的系統強調色
        Background = AppTheme.BarTrackBrush,
    };
    private bool _done;

    public ProgressDialog(string title) : base(title, 300)
    {
        SetBody(_bar, new Border(), showClose: false);
    }

    public void Report(double value)
    {
        _bar.IsIndeterminate = false;
        _bar.Value = Math.Clamp(value, 0, 1);
    }

    protected override bool FadesOut => false; // 做完就該看到結果，不陪它淡出

    /// <summary>工作完成（成功或失敗都要呼叫），關掉對話框讓 ShowDialog 返回。</summary>
    public void Finish()
    {
        _done = true;
        if (IsVisible) Close();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_done) Close(); // Finish 趕在開窗前到了
    }

    // 進行中不可取消：Esc/Enter 全吃掉
    protected override void OnKeyDown(KeyEventArgs e) => e.Handled = true;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_done && !WindowAnimator.IsShuttingDown)
        {
            e.Cancel = true; // Alt+F4 之類的使用者關閉
            return;
        }
        base.OnClosing(e);
    }

    /// <summary>
    /// 在背景執行緒跑 <paramref name="work"/>；超過 150ms 未完成才顯示進度對話框。
    /// 例外會在這裡重新拋出（呼叫端照原本的 try/catch 處理）。
    /// </summary>
    public static async Task RunAsync(Window owner, string title, Action<IProgress<double>> work)
    {
        ProgressDialog? dialog = null; // 真的要顯示才建：建一個視窗要好幾毫秒，多數工作 150ms 內就做完了
        double? last = null;
        var progress = new Progress<double>(value => // 在 UI 執行緒建立 → 自動回到 UI 執行緒
        {
            last = value;
            dialog?.Report(value);
        });
        _running++;
        try
        {
            var task = Task.Run(() => work(progress));

            if (await Task.WhenAny(task, Task.Delay(150)) == task)
            {
                await task; // 已完成：拿結果（或讓例外浮出），不顯示對話框
                return;
            }

            dialog = new ProgressDialog(title);
            if (last is { } reported) dialog.Report(reported);
            _ = task.ContinueWith(_ => Dispatcher.UIThread.Post(dialog.Finish));
            await dialog.ShowDialog(owner);
            await task;
        }
        finally
        {
            _running--;
        }
    }

    private static int _running; // 只在 UI 執行緒讀寫

    /// <summary>
    /// 有背景作業正在跑。使用者的操作由 <see cref="Block"/> 一處擋掉；
    /// 不是從滑鼠鍵盤進來的入口（拖放檔案、自動備份、存檔）自己看這個。
    /// </summary>
    public static bool IsRunning => _running > 0;

    /// <summary>
    /// 對話框 150ms 後才出來，而且只停得住它的主人 —— 浮動面板、屬性視窗是各自獨立的視窗，照樣點得到。
    /// 作業途中改的東西會被它的結果整份蓋掉，所以每個視窗都不收新的操作；
    /// 放開與移動照常，不然進行中的拖曳收不了尾。
    /// </summary>
    static ProgressDialog()
    {
        PointerPressedEvent.AddClassHandler<Window>(Block, RoutingStrategies.Tunnel);
        PointerWheelChangedEvent.AddClassHandler<Window>(Block, RoutingStrategies.Tunnel);
        KeyDownEvent.AddClassHandler<Window>(Block, RoutingStrategies.Tunnel);
        // 雙擊是另外發的、選單項目是放開才觸發：吃掉按下擋不住這兩個
        DoubleTappedEvent.AddClassHandler<InputElement>(Block);
        MenuItem.ClickEvent.AddClassHandler<MenuItem>(Block);
    }

    private static void Block(Interactive target, RoutedEventArgs e)
    {
        if (IsRunning && target is not ProgressDialog) e.Handled = true;
    }
}
