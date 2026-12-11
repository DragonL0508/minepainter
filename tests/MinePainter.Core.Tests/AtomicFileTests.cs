using MinePainter.Core.IO;
using SkiaSharp;
using Xunit;

namespace MinePainter.Core.Tests;

/// <summary>存檔是「寫完才換上去」：失敗時舊檔原封不動，不留半截檔案。</summary>
public class AtomicFileTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"mp-atomic-{Guid.NewGuid():N}.bin");

    [Fact]
    public void 寫到一半失敗_舊檔內容不變而且不留暫存檔()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "舊的內容");
            Assert.Throws<InvalidOperationException>(() => AtomicFile.Write(path, stream =>
            {
                stream.WriteByte(1);
                throw new InvalidOperationException("編碼到一半炸掉");
            }));
            Assert.Equal("舊的內容", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".saving"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void 專案存檔蓋過既有檔案_讀回來是新的()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "不是專案檔");
            var doc = ImageCodec.CreateBlankDocument(32, 32, SKColors.Red);
            MppFormat.Save(doc, path);
            using var loaded = MppFormat.Load(path);
            Assert.Equal(32, loaded.Width);
            Assert.False(File.Exists(path + ".saving"));
        }
        finally { File.Delete(path); }
    }
}
