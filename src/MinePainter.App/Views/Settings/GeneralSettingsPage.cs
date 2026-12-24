using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MinePainter.App.Services;
using MinePainter.Core.Documents;

namespace MinePainter.App.Views.Settings;

/// <summary>
/// 設定 → 一般：啟動音效、更新檢查（原本是選單裡兩個勾選項 + 一個「檢查更新」），
/// 以及快速模式的代理級別（多大的畫布才提示快速模式、開下去縮到多大）。
/// </summary>
public sealed class GeneralSettingsPage : SettingsPage
{
    public override string Description => "啟動、更新、打字預設字體與快速模式的行為。";

    public GeneralSettingsPage(Action checkUpdatesRequested)
    {
        var settings = AppSettings.Instance;

        var checkNow = new Button { Content = "立即檢查更新", FontSize = 12, Padding = new Thickness(14, 6) };
        checkNow.Click += (_, _) => checkUpdatesRequested();

        var version = UpdateService.CurrentVersion.ToString(3);

        Content = SettingsUi.Scroll(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                SettingsUi.Section("啟動"),
                SettingsUi.Toggle(
                    "啟動音效",
                    "啟動畫面出現、載入完成、主視窗現身時的三段提示音。",
                    settings.StartupSounds,
                    v => settings.StartupSounds = v),

                new Separator { Margin = new Thickness(0, 6) },

                SettingsUi.Section("更新"),
                SettingsUi.Toggle(
                    "啟動時檢查更新",
                    "開啟程式幾秒後靜默去 GitHub 看有沒有新版；沒有新版不會出聲（開發建置不檢查）。",
                    settings.CheckUpdatesOnStartup,
                    v => settings.CheckUpdatesOnStartup = v),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        checkNow,
                        new TextBlock
                        {
                            Text = $"目前版本 {version}",
                            FontSize = 11,
                            Foreground = AppTheme.TextMutedBrush,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                    },
                },

                new Separator { Margin = new Thickness(0, 6) },

                SettingsUi.Section("文字"),
                BuildDefaultFontRow(settings),

                new Separator { Margin = new Thickness(0, 6) },

                SettingsUi.Section("快速模式"),
                SettingsUi.Hint("畫布比這個級別大的專案才會提示可以用快速模式；開下去畫布就縮到這個級別，"
                              + "輸出仍然是專案原本的解析度。調小＝更多專案適用、編輯更順，但代理畫布上的像素更粗。"),
                BuildProxyLevelRow(settings),
            },
        });
    }

    /// <summary>打字預設字體與字重：文字工具一開始用的字型（工具列之後怎麼換都不會改到這個設定）。</summary>
    private static Control BuildDefaultFontRow(AppSettings settings)
    {
        var combo = new ComboBox
        {
            FontSize = 12, Width = 220, MaxDropDownHeight = 360,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = FontCatalog.FamilyItemTemplate(180),
            SelectionBoxItemTemplate = FontCatalog.SelectionBoxTemplate(),
            ItemsSource = FontCatalog.Families,
            SelectedItem = FontCatalog.DefaultFamily,
        };
        // 字重／變種（Regular、Bold、Black、Thin…）：清單跟著家族換；只有一檔的字型沒得選，整個收起來
        var styleCombo = new ComboBox { FontSize = 12, Width = 120, MaxDropDownHeight = 300 };
        ToolTip.SetTip(styleCombo, "字重／變種（如 Light、Black）");
        var styles = Array.Empty<FontStyleOption>();
        var filling = false;
        void FillStyles(string family)
        {
            filling = true; // 重填時的 SelectionChanged 不是使用者選的，不能寫回設定
            styles = FontCatalog.StylesFor(family);
            styleCombo.ItemsSource = styles.Select(s => s.Name).ToArray();
            var best = 0;
            for (var i = 1; i < styles.Length; i++)
            {
                if (Math.Abs(styles[i].Weight - settings.DefaultFontWeight) <
                    Math.Abs(styles[best].Weight - settings.DefaultFontWeight)) best = i;
            }
            styleCombo.SelectedIndex = styles.Length > 0 ? best : -1;
            styleCombo.IsVisible = styles.Length > 1;
            filling = false;
        }
        FillStyles(FontCatalog.DefaultFamily);

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not string family) return;
            settings.DefaultFontFamily = family;
            FillStyles(family);
        };
        styleCombo.SelectionChanged += (_, _) =>
        {
            var index = styleCombo.SelectedIndex;
            if (!filling && index >= 0 && index < styles.Length) settings.DefaultFontWeight = styles[index].Weight;
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "打字預設字體：", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                combo,
                styleCombo,
            },
        };
    }

    /// <summary>代理級別下拉：清單是 <see cref="FastMode.Levels"/>，另外容得下手改 settings.json 的值。</summary>
    private static Control BuildProxyLevelRow(AppSettings settings)
    {
        // 讀實際生效的值（啟動時已經夾過範圍），不是 settings.json 裡可能被手改壞的那個數字
        var current = FastMode.ProxyHeight;
        var heights = FastMode.Levels.ToList();
        if (!heights.Contains(current)) heights.Add(current);
        heights.Sort();

        var combo = new ComboBox { FontSize = 12, Width = 220 };
        foreach (var h in heights)
        {
            var text = $"{h}p（{FastMode.WidthFor(h)} × {h}）";
            if (h == FastMode.DefaultProxyHeight) text += "，預設";
            combo.Items.Add(new ComboBoxItem { Content = text, FontSize = 12, Tag = h });
        }
        combo.SelectedIndex = heights.IndexOf(current);

        combo.SelectionChanged += (_, _) =>
        {
            if ((combo.SelectedItem as ComboBoxItem)?.Tag is not int height) return;
            FastMode.ProxyHeight = height; // 立即生效：之後開的檔、按「轉成快速模式」都用新門檻
            settings.FastModeProxyHeight = FastMode.ProxyHeight;
        };

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = "代理解析度：",
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                combo,
            },
        };
    }
}
