using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Material.Icons;
using Material.Icons.Avalonia;

namespace MinePainter.App.Views;

/// <summary>paint.net 式直條工具面板：雙欄 icon-only 按鈕。</summary>
public sealed class ToolsPanelContent : UserControl
{
    /// <summary>
    /// 工具依用途分組（組間畫一條分隔線），每組內成對排在同一列（面板是雙欄）：
    /// 選取與移動 → 手繪 → 填色取色 → 形狀與物件。
    /// 鋼筆排在移動旁邊（第一組的第六格）：它畫出來的路徑 Enter 就變成選取範圍，
    /// 用途比較靠選取那一組，也剛好把第一組原本空著的格子補滿。
    /// </summary>
    private static readonly (string Key, MaterialIconKind Icon, string Tip)[][] Groups =
    [
        [
            ("rectselect", MaterialIconKind.Select, "矩形選取 (S)：Shift 加選、Alt（或 Ctrl）減選、兩個一起按＝交集"),
            ("ellipseselect", MaterialIconKind.SelectionEllipse, "橢圓選取 (C)：拖出外接矩形；Shift 加選、Alt（或 Ctrl）減選"),
            ("lasso", MaterialIconKind.Lasso, "套索選取 (L)：Shift 加選、Alt（或 Ctrl）減選"),
            ("wand", MaterialIconKind.AutoFix, "魔術棒 (W)：Shift 加選、Alt（或 Ctrl）減選"),
            ("move", MaterialIconKind.CursorMove, "移動 (M)"),
            ("pen", MaterialIconKind.VectorBezier, "鋼筆 (P)：點一下加角點、按住拖曳拉出曲線、點回起點封閉；Enter 轉為選取、Backspace 退一點、Esc 清除"),
        ],
        [
            ("brush", MaterialIconKind.Brush, "筆刷 (B)：柔邊、抗鋸齒；按住 Alt＝暫時變成橡皮擦"),
            ("pencil", MaterialIconKind.Pencil, "鉛筆 (N)：硬邊、無抗鋸齒的方形筆尖（像素繪圖）；按住 Alt＝暫時變成橡皮擦"),
            ("eraser", MaterialIconKind.Eraser, "橡皮擦 (E)：按住 Alt＝反向，把擦掉的、AI 去背去掉的刷回來"),
            ("bgeraser", MaterialIconKind.EraserVariant, "去背筆 (Shift+E)：擦掉與筆刷中心相近的顏色，物件留下；按住 Alt＝把擦掉的、AI 去背去掉的刷回來"),
        ],
        [
            ("fill", MaterialIconKind.FormatColorFill, "油漆桶 (F)"),
            ("eyedropper", MaterialIconKind.Eyedropper, "滴管 (I)"),
        ],
        [
            ("shape", MaterialIconKind.ShapeOutline, "形狀 (O)：矩形／橢圓"),
            ("line", MaterialIconKind.VectorLine, "直線 (U)：拖曳畫線，Shift 吸附 15°"),
            ("text", MaterialIconKind.FormatText, "文字 (T)"),
            ("node", MaterialIconKind.VectorPoint, "節點 (A)：拉輪廓的錨點改字形（先「圖層 → 文字轉為路徑」）；點選或框選錨點再拖曳，Shift 加選／鎖水平垂直，拖把手調曲線"),
        ],
    ];

    /// <summary>
    /// 不常用的工具：收在面板最下面那條箭頭底下，預設收起來（開關記在 AppSettings.ShowExtraTools）。
    /// 快捷鍵照常能用 —— 切到這裡的工具時會自動展開，不然面板上看不到目前是哪個工具。
    /// </summary>
    private static readonly (string Key, MaterialIconKind Icon, string Tip)[] Extras =
    [
        ("skinhead", MaterialIconKind.Minecraft, "玩家頭像：拖出正方形、輸入 Minecraft ID，把那位玩家的臉與 ID 放進新圖層"),
    ];

    private const double HighlightOpacity = 0.45;

    private readonly Dictionary<string, ToggleButton> _buttons = new();
    private readonly Dictionary<string, Border> _highlights = new();
    private readonly UniformGrid _extraGrid = new() { Columns = 2 };
    private readonly MaterialIcon _extraArrow = new() { Width = 14, Height = 14 };
    private readonly Button _extraToggle;
    private bool _suppress;

    internal bool ExtrasVisible => _extraGrid.IsVisible;

    public event Action<string>? ToolSelected;

    public ToolsPanelContent()
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        for (var g = 0; g < Groups.Length; g++)
        {
            if (g > 0) stack.Children.Add(Separator());
            var grid = new UniformGrid { Columns = 2 };
            foreach (var (key, icon, tip) in Groups[g]) grid.Children.Add(BuildButton(key, icon, tip));
            stack.Children.Add(grid);
        }

        foreach (var (key, icon, tip) in Extras) _extraGrid.Children.Add(BuildButton(key, icon, tip));
        _extraToggle = new Button
        {
            Content = _extraArrow,
            Height = 16,
            Padding = new Thickness(0),
            Margin = new Thickness(1, 2, 1, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = Avalonia.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        _extraToggle.Click += (_, _) => SetExtrasVisible(!_extraGrid.IsVisible, save: true);
        stack.Children.Add(Separator());
        stack.Children.Add(_extraGrid);
        stack.Children.Add(_extraToggle);
        SetExtrasVisible(Services.AppSettings.Instance.ShowExtraTools, save: false);

        Content = stack;
    }

    private static Border Separator() => new()
    {
        Height = 1,
        Margin = new Thickness(4, 3),
        Background = AppTheme.BorderBrush,
        Opacity = 0.6,
    };

    private void SetExtrasVisible(bool visible, bool save)
    {
        _extraGrid.IsVisible = visible;
        _extraArrow.Kind = visible ? MaterialIconKind.ChevronUp : MaterialIconKind.ChevronDown;
        ToolTip.SetTip(_extraToggle, visible ? "收起不常用的工具" : "更多工具");
        if (!save) return;
        Services.AppSettings.Instance.ShowExtraTools = visible;
        Services.AppSettings.Instance.Save();
    }

    /// <summary>一顆工具鈕（icon-only；選中底色交給指示器）。</summary>
    private ToggleButton BuildButton(string key, MaterialIconKind icon, string tip)
    {
        // 選中的高亮：每顆按鈕自己墊一塊主題色，切換工具時舊的淡出、新的淡入（不滑動）
        var highlight = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = AppTheme.AccentBrush,
            Opacity = 0,
            Transitions =
            [
                new Avalonia.Animation.DoubleTransition
                {
                    Property = OpacityProperty, Duration = Controls.Motion.Base, Easing = Controls.Motion.Enter,
                },
            ],
        };
        _highlights[key] = highlight;
        var button = new ToggleButton
        {
            Content = new Panel
            {
                Children =
                {
                    highlight,
                    new MaterialIcon
                    {
                        Kind = icon, Width = 18, Height = 18,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
            Width = 34,
            Height = 30,
            Margin = new Thickness(1),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        ToolTip.SetTip(button, tip);
        // 按鈕自己的選中底色在 Animations.axaml 設成透明（.tool）：高亮只由上面那塊負責
        button.Classes.Add("tool");

        button.IsCheckedChanged += (_, _) =>
        {
            if (_suppress) return;
            if (button.IsChecked != true)
            {
                // 不允許取消目前工具：點已選中的按鈕維持選中
                _suppress = true;
                button.IsChecked = true;
                _suppress = false;
                return;
            }
            ToolSelected?.Invoke(key);
        };
        _buttons[key] = button;
        return button;
    }

    public void SetActive(string key)
    {
        _suppress = true;
        foreach (var (k, b) in _buttons)
        {
            b.IsChecked = k == key;
            _highlights[k].Opacity = k == key ? HighlightOpacity : 0;
        }
        _suppress = false;
        if (!_extraGrid.IsVisible && Extras.Any(e => e.Key == key)) SetExtrasVisible(true, save: false);
    }
}
