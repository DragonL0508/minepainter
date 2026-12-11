namespace MinePainter.Core.IO;

/// <summary>
/// 「寫完才換上去」的存檔：內容先寫到同資料夾的暫存檔，成功後才蓋過目標。
///
/// 直接 <c>File.Create(path)</c> 一開始就把舊檔清空，寫到一半失敗或閃退，使用者的專案就沒了；
/// 它還要求獨佔，別的程式（雲端同步、檔案總管縮圖）正開著檔案就整個存不了
/// （error.log 2026-09～10 有 7 次「being used by another process」）。
/// 換檔那一下被佔住會重試幾次；最後還是不行就丟例外，舊檔原封不動。
/// </summary>
internal static class AtomicFile
{
    private const int Attempts = 5;

    public static void Write(string path, Action<Stream> write)
    {
        var temp = path + ".saving";
        try
        {
            using (var file = File.Create(temp)) write(file);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < Attempts)
                {
                    Thread.Sleep(150 * attempt); // 呼叫端都在背景執行緒（ProgressDialog）
                }
            }
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
