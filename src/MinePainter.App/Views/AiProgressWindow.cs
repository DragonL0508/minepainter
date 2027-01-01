using Avalonia.Controls;
using Avalonia.Threading;

namespace MinePainter.App.Views;

/// <summary>
/// AI 功能（去背、修復畫質）的進度視窗：一開就跑，跑完自己關，只能取消。
/// 模態是為了擋住編輯：命令開始時讀像素、結束時寫回，中間改圖層會對不上。
/// </summary>
public sealed class AiProgressWindow : ModalDialog
{
    private readonly Func<IProgress<double>, CancellationToken, bool> _work;
    private readonly ProgressBar _bar = new() { Maximum = 1, IsIndeterminate = true, Height = 6 };
    private readonly TextBlock _status = new()
    {
        FontSize = 12,
        Foreground = AppTheme.TextBrush,
        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
    };
    private readonly CancellationTokenSource _cts = new();
    private bool _started;

    /// <summary>已套用到圖層。</summary>
    public bool Applied { get; private set; }

    /// <summary>失敗訊息（null = 沒失敗或使用者取消）。</summary>
    public string? Error { get; private set; }

    /// <param name="work">在背景執行緒上跑；回傳 false＝沒有內容可以處理。不回報進度的話進度條就一直來回跑。</param>
    public AiProgressWindow(string title, Func<IProgress<double>, CancellationToken, bool> work)
        : base(title, 360)
    {
        _work = work;
        _status.Text = "處理中…";

        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _status,
                _bar,
            },
        };
        SetBody(body, ButtonRow(MakeButton("取消")), showClose: false);
    }

    private bool _finished;

    /// <summary>
    /// 取消只發訊號，等背景工作真的停了才關窗。以前按取消就關：使用者馬上在那一層畫圖，
    /// 背景工作稍後回滾時把新筆劃一起抹掉，而且沒有 undo 步驟。
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_finished)
        {
            _cts.Cancel();
            if (!Controls.WindowAnimator.IsShuttingDown)
            {
                e.Cancel = true;
                _status.Text = "取消中…";
                return;
            }
        }
        base.OnClosing(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_started) return;
        _started = true;

        var ct = _cts.Token;
        var progress = new Progress<double>(v =>
        {
            _bar.IsIndeterminate = false;
            _bar.Value = v;
        });
        _ = Task.Run(() => _work(progress, ct), ct)
            .ContinueWith(t =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (t.IsCanceled || (t.IsFaulted && t.Exception?.InnerException is OperationCanceledException))
                    {
                        Error = null;
                    }
                    else if (t.IsFaulted)
                    {
                        Error = t.Exception?.InnerException?.Message ?? t.Exception?.Message;
                    }
                    else
                    {
                        Applied = t.Result;
                        if (!Applied) Error = "沒有內容";
                    }
                    Confirmed = Applied;
                    _finished = true;
                    Close();
                });
            });
    }
}
