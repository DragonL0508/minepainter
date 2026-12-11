using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace MinePainter.App.Controls;

/// <summary>
/// 畫面正下方的短訊息提示：從下方升起淡入、停一段時間後往下淡出，最多同時顯示數則。
/// 訊息太長就在固定寬度內換行、多留一點時間，不讓提示長到橫跨整個畫面。
/// 不攔截滑鼠（IsHitTestVisible = false），不會擋到畫布操作。
/// </summary>
public sealed class ToastHost : StackPanel
{
    private const int MaxVisible = 3;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(2.6);

    /// <summary>文字區的最大寬度（超過就換行）。</summary>
    private const double MaxTextWidth = 420;

    /// <summary>長訊息每多一個字多留多久（上限 <see cref="MaxLifetime"/>）：兩行的訊息 2.6 秒讀不完。</summary>
    private static readonly TimeSpan PerExtraChar = TimeSpan.FromMilliseconds(45);
    private const int ShortMessageChars = 24;
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromSeconds(7);

    // ---- 背景素材（1920×150 的黑色橫帶，兩端 alpha 淡出到 0、中段固定）----
    //
    // 三段切片而不是整張拉伸：整張拉伸的話淡出寬度會跟著訊息長度變，短訊息糊成一團、
    // 長訊息淡出又太短。兩端固定、中段拉伸，任何長度看起來都一樣。
    // 中段在原圖是純色，拉伸不會有任何損失；垂直方向也均勻，高度隨文字走即可。
    private const double FadeCapWidth = 96;
    private static readonly PixelRect LeftCapSource = new(0, 0, 520, 150);
    private static readonly PixelRect MiddleSource = new(520, 0, 880, 150);
    private static readonly PixelRect RightCapSource = new(1400, 0, 520, 150);

    private static readonly Lazy<Bitmap?> BandImage = new(() =>
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://MinePainter.App/Assets/toast-bg.png"));
            return new Bitmap(stream);
        }
        catch
        {
            return null; // 素材讀不到就退回純色底，提示照樣看得見
        }
    });

    /// <summary>壓在深色橫帶上的文字顏色（不隨主題變）。</summary>
    private static readonly IBrush OnBandTextBrush = new SolidColorBrush(Color.FromUInt32(0xFFF2F2F6));

    private static ImageBrush Slice(Bitmap bitmap, PixelRect source) => new(bitmap)
    {
        SourceRect = new RelativeRect(source.X, source.Y, source.Width, source.Height, RelativeUnit.Absolute),
        Stretch = Stretch.Fill,
    };

    public ToastHost()
    {
        Orientation = Orientation.Vertical;
        Spacing = 6;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 0, 32);
        IsHitTestVisible = false;
    }

    public void Show(string message)
    {
        while (Children.Count >= MaxVisible)
            Children.RemoveAt(0);

        var toast = BuildToast(message);
        Children.Add(toast);
        var stay = Lifetime + PerExtraChar * Math.Max(0, message.Length - ShortMessageChars);
        if (stay > MaxLifetime) stay = MaxLifetime;

        Dispatcher.UIThread.Post(async () =>
        {
            // 從下方升起：位置在畫面底部，往上冒出來才符合它出現的方向（8px 就夠，再多像彈出來）
            await Animate(toast, fromOpacity: 0, toOpacity: 1, fromY: EnterOffset, toY: 0,
                duration: Motion.Emphasis, Motion.Enter);

            await Task.Delay(stay);
            if (!Children.Contains(toast)) return;

            // 退場比進場快（Motion 的規則）：原地淡出，不再往下掉
            await Animate(toast, fromOpacity: 1, toOpacity: 0, fromY: 0, toY: 0,
                duration: Motion.Base, Motion.Exit);
            Children.Remove(toast);
        }, DispatcherPriority.Background);
    }

    private const double EnterOffset = 8;

    private static Border BuildToast(string message)
    {
        // 素材是固定的深色橫帶，文字一律用淺色 —— 跟著主題走的話亮色主題會變成深字壓在黑帶上
        var text = new TextBlock
        {
            Text = message,
            FontSize = 12.5,
            Foreground = BandImage.Value != null ? OnBandTextBrush : AppTheme.ToastTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = MaxTextWidth,
            Margin = new Thickness(4, 10),
        };
        Control content = text;

        Control body;
        if (BandImage.Value is { } bitmap)
        {
            // 兩端的淡出各佔一欄（固定寬度），中段那欄跟著文字撐開
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var left = new Border { Width = FadeCapWidth, Background = Slice(bitmap, LeftCapSource) };
            var middle = new Panel { Background = Slice(bitmap, MiddleSource), Children = { content } };
            var right = new Border { Width = FadeCapWidth, Background = Slice(bitmap, RightCapSource) };
            Grid.SetColumn(left, 0);
            Grid.SetColumn(middle, 1);
            Grid.SetColumn(right, 2);
            grid.Children.Add(left);
            grid.Children.Add(middle);
            grid.Children.Add(right);
            body = grid;
        }
        else
        {
            body = new Border
            {
                Background = AppTheme.ToastBgBrush,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 0),
                Child = content,
            };
        }

        // 素材本身的淡出就是它的邊界處理 —— 不再加圓角、外框與陰影，那些會在淡出區切出硬邊
        return new Border
        {
            Opacity = 0,
            RenderTransform = new TranslateTransform(0, EnterOffset),
            Child = body,
        };
    }

    private static async Task Animate(Visual target, double fromOpacity, double toOpacity,
        double fromY, double toY, TimeSpan duration, Easing easing)
    {
        var animation = new Animation
        {
            Duration = duration,
            Easing = easing,
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters =
                    {
                        new Setter(OpacityProperty, fromOpacity),
                        new Setter(TranslateTransform.YProperty, fromY),
                    },
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters =
                    {
                        new Setter(OpacityProperty, toOpacity),
                        new Setter(TranslateTransform.YProperty, toY),
                    },
                },
            },
        };
        await animation.RunAsync(target);
    }
}
