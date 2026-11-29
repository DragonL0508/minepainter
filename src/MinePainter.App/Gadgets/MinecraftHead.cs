using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.App.Gadgets;

/// <summary>
/// 小工具「玩家頭像」：用 Minecraft ID 向 Mojang 抓 skin，畫出臉（含帽子那一層）與頭上的 ID。
/// 送出去的只有使用者輸入的 ID。
/// </summary>
public static partial class MinecraftHead
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    // shortcut: 用系統裝的「Minecraft」字型，沒裝就退回內嵌的 Noto Sans；要每台都一樣得內嵌一支授權明確的字型
    private static readonly Lazy<SKTypeface> Font = new(() =>
        BundledFont.Resolve("Minecraft", SKFontStyle.Normal) ?? BundledFont.Typeface ?? SKTypeface.Default);

    [GeneratedRegex("^[A-Za-z0-9_]{1,16}$")]
    private static partial Regex ValidId();

    /// <summary>
    /// 抓 skin 並畫好。回傳的圖：ID 在上、臉在下且水平置中，臉是 <paramref name="size"/> 見方、貼齊底邊。
    /// 呼叫端接手釋放。失敗丟帶中文訊息的例外（給 toast）。
    /// </summary>
    public static async Task<SKBitmap> FetchAsync(string id, int size)
    {
        // ID 會進網址：先擋掉不合規則的字元
        if (!ValidId().IsMatch(id)) throw new ArgumentException("ID 只能是 1–16 個英數字或底線");

        using var profile = await Http.GetAsync($"https://api.mojang.com/users/profiles/minecraft/{id}");
        if (profile.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
            throw new InvalidOperationException($"找不到玩家「{id}」");
        profile.EnsureSuccessStatusCode();
        using var profileJson = JsonDocument.Parse(await profile.Content.ReadAsStringAsync());
        var uuid = profileJson.RootElement.GetProperty("id").GetString();
        var name = profileJson.RootElement.GetProperty("name").GetString() ?? id; // 官方大小寫

        using var session = JsonDocument.Parse(await Http.GetStringAsync(
            $"https://sessionserver.mojang.com/session/minecraft/profile/{uuid}"));
        var encoded = session.RootElement.GetProperty("properties")[0].GetProperty("value").GetString()!;
        using var textures = JsonDocument.Parse(Convert.FromBase64String(encoded));
        if (!textures.RootElement.GetProperty("textures").TryGetProperty("SKIN", out var skinNode))
            throw new InvalidOperationException($"「{name}」沒有自訂 skin");
        var url = skinNode.GetProperty("url").GetString()!.Replace("http://", "https://");

        using var skin = SKBitmap.Decode(await Http.GetByteArrayAsync(url))
                         ?? throw new InvalidOperationException("skin 圖檔讀不出來");
        return Render(skin, name, size);
    }

    /// <summary>從 skin 貼圖畫出臉＋頭上的 ID（版面見 <see cref="FetchAsync"/>）。呼叫端接手釋放。</summary>
    public static SKBitmap Render(SKBitmap skin, string name, int size)
    {
        size = Math.Max(8, size);
        var shadow = Math.Max(1f, size / 32f); // 遊戲裡字的陰影是 1/8 字高
        // 不開抗鋸齒也不濾波：像素字與 8×8 的臉放大後都要是一格一格的
        using var paint = new SKPaint
        {
            Typeface = Font.Value, TextSize = size * 0.3f, IsAntialias = false, FilterQuality = SKFilterQuality.None,
        };
        var metrics = paint.FontMetrics;
        var textWidth = paint.MeasureText(name);
        var textHeight = metrics.Descent - metrics.Ascent + shadow;
        var gap = size / 8f;

        var width = Math.Max(size, (int)MathF.Ceiling(textWidth + shadow));
        var height = size + (int)MathF.Ceiling(textHeight + gap);
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);

        // 臉 (8,8)＋帽子層 (40,8)，都是 8×8
        var face = SKRect.Create((width - size) / 2, height - size, size, size);
        canvas.DrawBitmap(skin, SKRect.Create(8, 8, 8, 8), face, paint);
        canvas.DrawBitmap(skin, SKRect.Create(40, 8, 8, 8), face, paint);

        var x = (width - textWidth - shadow) / 2f;
        var baseline = -metrics.Ascent;
        paint.Color = new SKColor(0x3F, 0x3F, 0x3F);
        canvas.DrawText(name, x + shadow, baseline + shadow, paint);
        paint.Color = SKColors.White;
        canvas.DrawText(name, x, baseline, paint);
        return bitmap;
    }
}
