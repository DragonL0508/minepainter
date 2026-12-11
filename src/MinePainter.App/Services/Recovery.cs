namespace MinePainter.App.Services;

/// <summary>
/// 自動備份的存放處（%AppData%\MinePainter\Recovery）。
///
/// 原生層的閃退（Skia 的 AccessViolation）攔不下來，一發生就是整份未存檔的工作。
/// 有變動的文件定時存一份到這裡；正常關閉、存檔、關分頁時刪掉，
/// 所以下次啟動時這裡還有檔案＝上次沒有正常關閉，直接開回來。
/// 檔名是「隨機碼-原檔名.mpp」，原檔名只用來顯示。
/// </summary>
internal static class Recovery
{
    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MinePainter", "Recovery");

    /// <summary>離螢幕驗證用的程序不碰使用者的備份（同 SingleInstance 的 |debug）。</summary>
    public static bool Enabled { get; } =
        Environment.GetEnvironmentVariable("MINEPAINTER_DEBUG_OFFSCREEN") is not { Length: > 0 };

    public static string NewPath(string documentName)
    {
        var name = Path.GetFileNameWithoutExtension(documentName);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        Directory.CreateDirectory(Dir);
        return Path.Combine(Dir, $"{Guid.NewGuid():N}-{name}.mpp");
    }

    /// <summary>備份檔 → 當初的文件名稱（不含副檔名）。</summary>
    public static string DisplayName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var dash = name.IndexOf('-');
        return dash >= 0 && dash + 1 < name.Length ? name[(dash + 1)..] : name;
    }

    public static string[] Pending()
    {
        try
        {
            return Enabled && Directory.Exists(Dir) ? Directory.GetFiles(Dir, "*.mpp") : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static void Delete(string? path)
    {
        if (path == null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 刪不掉頂多下次多復原一份 */ }
    }
}
