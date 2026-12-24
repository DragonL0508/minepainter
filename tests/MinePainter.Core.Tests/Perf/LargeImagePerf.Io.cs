using MinePainter.Core.Documents;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using Xunit;

namespace MinePainter.Core.Tests.Perf;

public sealed partial class LargeImagePerf
{
    [Fact]
    public void IoOps() => Run("IO", () => Scene(SaveExportOpen));

    private void SaveExportOpen()
    {
        // 暫存檔放在輸出檔旁邊：同一顆磁碟，寫檔的數字才跟輸出檔所在的環境一致
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(OutPath!))!, $"perf-io-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var mpp = Path.Combine(folder, "photo.mpp");
            var png = Path.Combine(folder, "photo.png");
            var jpg = Path.Combine(folder, "photo.jpg");

            using (var s = PhotoSession())
            {
                var doc = s.Document;
                if (Measure(s, "存 .mpp", () => MppFormat.Save(doc, mpp))) Note($"photo.mpp {FileSize(mpp)}");
                if (Measure(s, "匯出 PNG", () => MppFormat.Export(doc, png))) Note($"photo.png {FileSize(png)}");
                if (Measure(s, "匯出 JPG（品質 92）", () => MppFormat.Export(doc, jpg))) Note($"photo.jpg {FileSize(jpg)}");
            }

            OpenFile("開 .mpp", () => MppFormat.Load(mpp));
            OpenFile("開 PNG", () => ImageCodec.LoadAsDocument(png));
            OpenFile("開 JPG", () => ImageCodec.LoadAsDocument(jpg));
        }
        finally
        {
            // 量完就刪：三個檔加起來一百多 MB，留著只會把暫存資料夾塞滿
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// 開檔分兩段記：讀檔解碼成文件，以及之後建 session、合成器把整張畫布合成完 ——
    /// 使用者要到第二段結束才看得到圖。
    /// </summary>
    private void OpenFile(string op, Func<Document> load)
    {
        Document? doc = null;
        if (!Measure(null, op, () => doc = load())) return;

        EditorSession? opened = null;
        Measure(null, $"{op}：接著建 session 到首次合成完成", () => opened = OpenSession(doc!));
        if (opened != null) opened.Dispose();
        else doc!.Dispose(); // session 沒建起來就沒有人替它釋放文件
    }

    private static string FileSize(string path) => $"{new FileInfo(path).Length / 1048576.0:0.0} MB";
}
