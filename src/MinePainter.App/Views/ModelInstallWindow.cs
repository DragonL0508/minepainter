using Avalonia.Controls;
using Avalonia.Media;
using MinePainter.Core.AI;

namespace MinePainter.App.Views;

/// <summary>
/// 第一次用某個 AI 功能時的安裝畫面：一句說明、一顆「安裝」，按下去換成進度條。
/// 裝好自己關（<see cref="ModalDialog.Confirmed"/>＝true），呼叫端接著直接開始。
/// </summary>
public sealed class ModelInstallWindow : ModalDialog
{
    private readonly TextBlock _text = new()
    {
        FontSize = 13,
        Foreground = AppTheme.TextBrush,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly TextBlock _hint = new()
    {
        Text = "裝好後不用上網，圖片不會上傳",
        FontSize = 12,
        Foreground = AppTheme.TextMutedBrush,
    };
    private readonly ProgressBar _bar = new() { Maximum = 1, Height = 6, IsVisible = false };
    private readonly Button _install;
    private readonly CancellationTokenSource _cts = new();
    private readonly LocalModel _model;
    private bool _running;

    public ModelInstallWindow(string title, LocalModel model) : base(title, 360)
    {
        _model = model;
        _text.Text = $"第一次使用要先安裝模型（約 {model.SizeBytes / 1_000_000} MB）";
        _install = new Button { Content = "安裝", Padding = new Avalonia.Thickness(14, 6), FontSize = 12 };
        _install.Classes.Add("accent");
        _install.Click += (_, _) => Install();
        SetBody(new StackPanel { Spacing = 8, Children = { _text, _hint, _bar } },
            ButtonRow(MakeButton("取消"), _install), showClose: false);
    }

    private async void Install()
    {
        if (_running) return;
        _running = true;
        _text.Text = "安裝中…";
        _hint.Text = "0%";
        _bar.Value = 0;
        _bar.IsVisible = true;
        _install.IsVisible = false;
        var progress = new Progress<double>(v =>
        {
            if (!_running) return; // 失敗後才排到的回報，不要蓋掉錯誤訊息
            _bar.Value = v;
            _hint.Text = $"{v:P0}";
        });
        try
        {
            await Task.Run(() => _model.Install(progress, _cts.Token));
            if (_cts.IsCancellationRequested) return; // 最後一刻按了取消：模型留著，但這次不做
            Confirmed = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            // 視窗已經在關了
        }
        catch (Exception ex)
        {
            _running = false;
            _text.Text = "安裝失敗，請檢查網路和磁碟空間";
            _hint.Text = ex.Message;
            _hint.TextWrapping = TextWrapping.Wrap;
            _bar.IsVisible = false;
            _install.Content = "重試";
            _install.IsVisible = true;
        }
    }

    protected override void OnConfirmKey() => Install();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!Confirmed) _cts.Cancel();
        base.OnClosing(e);
    }
}
