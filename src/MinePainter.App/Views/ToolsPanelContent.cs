using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Material.Icons;
using Material.Icons.Avalonia;

namespace MinePainter.App.Views;

/// <summary>一格工具裡的一種：同一格的變體共用面板上的一顆鈕，在上方工具列切換。</summary>
internal sealed record ToolVariant(string Key, MaterialIconKind Icon, string Tip);

/// <summary>paint.net 式直條工具面板：雙欄 icon-only 按鈕。</summary>
public sealed class ToolsPanelContent : UserControl
{
    /// <summary>
    /// 分組（組間畫一條分隔線）→ 一格 → 這一格的變體。面板是雙欄，每組內成對排：
    /// 移動與選取 → 畫與擦、填色取色 → 物件（形狀、文字、路徑）。
    ///
    /// 做同一件事的工具併成一格（使用者 2026-12-24：面板太亂）：矩形／橢圓／套索／魔術棒都是「選取」，
    /// 移動／移動選取範圍、筆刷／鉛筆、橡皮擦／去背筆、形狀／直線、鋼筆／節點同理。一格只佔一顆鈕，圖示是上次用的那一種；
    /// 變體在工具選項列最前面切換（形狀用它自己的下拉），快捷鍵照舊各自直達。
    /// </summary>
    private static readonly ToolVariant[][][] Groups =
    [
        [
            [
                new("move", MaterialIconKind.CursorMove, "移動 (M)"),
                new("moveselection", MaterialIconKind.SelectDrag, "移動選取範圍 (Shift+M)：只搬選取框，像素不動；Shift 鎖水平／垂直，拉框上的把手改大小"),
            ],
            [
                new("rectselect", MaterialIconKind.Select, "矩形選取 (S)：Shift 加選、Alt（或 Ctrl）減選、兩個一起按＝交集"),
                new("ellipseselect", MaterialIconKind.SelectionEllipse, "橢圓選取 (C)：拖出外接矩形；Shift 加選、Alt（或 Ctrl）減選"),
                new("lasso", MaterialIconKind.Lasso, "套索選取 (L)：Shift 加選、Alt（或 Ctrl）減選"),
                new("wand", MaterialIconKind.MagicStaff, "魔術棒 (W)：Shift 加選、Alt（或 Ctrl）減選"),
            ],
        ],
        [
            [
                new("brush", MaterialIconKind.Brush, "筆刷 (B)：柔邊、抗鋸齒；按住 Alt＝暫時變成橡皮擦"),
                new("pencil", MaterialIconKind.Pencil, "鉛筆 (N)：硬邊、無抗鋸齒的方形筆尖（像素繪圖）；按住 Alt＝暫時變成橡皮擦"),
            ],
            [
                new("eraser", MaterialIconKind.Eraser, "橡皮擦 (E)：按住 Alt＝反向，刷回擦除／AI 去背之前的樣子"),
                new("bgeraser", MaterialIconKind.EraserVariant, "去背筆 (Shift+E)：擦掉與筆刷中心相近的顏色，物件留下；按住 Alt＝刷回擦除／AI 去背之前的樣子"),
            ],
            [new("fill", MaterialIconKind.FormatColorFill, "油漆桶 (F)")],
            [new("eyedropper", MaterialIconKind.Eyedropper, "滴管 (I)")],
        ],
        [
            [
                new("shape", MaterialIconKind.ShapeOutline, "形狀 (O)：矩形／橢圓／三角形"),
                new("line", MaterialIconKind.VectorLine, "直線 (U)：拖曳畫線，Shift 吸附 15°"),
            ],
            [new("text", MaterialIconKind.FormatText, "文字 (T)")],
            [
                new("pen", MaterialIconKind.VectorBezier, "鋼筆 (P)：點一下加角點、按住拖曳拉出曲線、點回起點封閉；Enter 轉為選取、Backspace 退一點、Esc 清除"),
                new("node", MaterialIconKind.VectorPoint, "節點 (A)：拉輪廓的錨點改字形（先「圖層 → 文字轉為路徑」）；點選或框選錨點再拖曳，Shift 加選／鎖水平垂直，拖把手調曲線"),
            ],
        ],
    ];

    /// <summary>
    /// 不常用的工具：收在面板最下面那條箭頭底下，預設收起來（開關記在 AppSettings.ShowExtraTools）。
    /// 快捷鍵照常能用 —— 切到這裡的工具時會自動展開，不然面板上看不到目前是哪個工具。
    /// </summary>
    private static readonly ToolVariant[][] Extras =
    [
        [new("skinhead", MaterialIconKind.Minecraft, "玩家頭像：拖出正方形、輸入 Minecraft ID，把那位玩家的臉與 ID 放進新圖層")],
    ];

    /// <summary>這個工具所在那一格的全部變體（同一格永遠回同一個陣列）；不在面板上的回空的。</summary>
    internal static IReadOnlyList<ToolVariant> VariantsOf(string key) =>
        Groups.SelectMany(g => g).Concat(Extras).FirstOrDefault(slot => slot.Any(v => v.Key == key)) ?? [];

    /// <summary>面板上的一顆鈕＝一格工具；Current 是上次用的那一種，點這顆鈕就回到它。</summary>
    private sealed class Slot(ToolVariant[] variants)
    {
        public readonly ToolVariant[] Variants = variants;
        public ToolVariant Current = variants[0];
        public readonly MaterialIcon Icon = new()
        {
            Kind = variants[0].Icon, Width = 18, Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        public ToggleButton Button = null!;
        public Border Highlight = null!;
    }

    private const double HighlightOpacity = 0.45;

    private readonly List<Slot> _slots = [];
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
            foreach (var variants in Groups[g]) grid.Children.Add(BuildButton(variants));
            stack.Children.Add(grid);
        }

        foreach (var variants in Extras) _extraGrid.Children.Add(BuildButton(variants));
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
    private ToggleButton BuildButton(ToolVariant[] variants)
    {
        var slot = new Slot(variants);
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
        slot.Highlight = highlight;
        var button = new ToggleButton
        {
            Content = new Panel
            {
                Children =
                {
                    highlight,
                    slot.Icon,
                },
            },
            Width = 34,
            Height = 30,
            Margin = new Thickness(1),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        slot.Button = button;
        ToolTip.SetTip(button, TipOf(slot));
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
            ToolSelected?.Invoke(slot.Current.Key);
        };
        _slots.Add(slot);
        return button;
    }

    /// <summary>提示＝目前這一種的說明；同一格還有別種時列出名字，免得以為那些工具不見了。</summary>
    private static string TipOf(Slot slot)
    {
        if (slot.Variants.Length == 1) return slot.Current.Tip;
        var others = slot.Variants.Where(v => v != slot.Current).Select(v => v.Tip.Split('：')[0]);
        return $"{slot.Current.Tip}\n\n這一格還有：{string.Join("、", others)}（在上方工具列切換）";
    }

    /// <summary>這個工具所在的那顆鈕（測試用）。</summary>
    internal ToggleButton? ButtonFor(string key) =>
        _slots.FirstOrDefault(s => s.Variants.Any(v => v.Key == key))?.Button;

    public void SetActive(string key)
    {
        _suppress = true;
        foreach (var slot in _slots)
        {
            var variant = Array.Find(slot.Variants, v => v.Key == key);
            if (variant != null && variant != slot.Current)
            {
                slot.Current = variant;
                slot.Icon.Kind = variant.Icon;
                ToolTip.SetTip(slot.Button, TipOf(slot));
            }
            slot.Button.IsChecked = variant != null;
            slot.Highlight.Opacity = variant != null ? HighlightOpacity : 0;
        }
        _suppress = false;
        if (!_extraGrid.IsVisible && Extras.Any(e => e.Any(v => v.Key == key))) SetExtrasVisible(true, save: false);
    }
}
