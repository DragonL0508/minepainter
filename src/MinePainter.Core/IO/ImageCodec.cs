using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using SkiaSharp;

namespace MinePainter.Core.IO;

/// <summary>
/// 影像檔匯入。先問 Skia（PNG／JPEG／BMP／GIF／WebP／ICO／WBMP／DNG），它不認得再問
/// Windows 的解碼器（<see cref="WicCodec"/>），最後試 TGA。
/// </summary>
public static class ImageCodec
{
    /// <summary>
    /// 開得起來的影像副檔名：開檔對話框、拖放、貼上檔案都看這一份。
    /// 只是篩選用 —— 實際認格式看檔案內容，不看副檔名。
    /// </summary>
    public static readonly string[] Extensions =
    [
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".bmp", ".dib", ".gif", ".webp", ".ico", ".cur", ".wbmp",
        ".tif", ".tiff", ".tga", ".dds", ".jxr", ".wdp", ".hdp",
        ".heic", ".heif", ".avif", ".jxl", // 要裝 Microsoft Store 的延伸模組
        ".dng", ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".sr2", ".orf", ".rw2", ".raf", ".pef", ".srw", // 相機 RAW，同上
    ];

    /// <summary><see cref="Extensions"/> 的檔案對話框寫法（*.png …）。</summary>
    public static string[] Patterns { get; } = Extensions.Select(e => "*" + e).ToArray();

    /// <summary>載入影像成為單一 RasterLayer 的新文件。</summary>
    public static Document LoadAsDocument(string path)
    {
        using var stream = File.OpenRead(path);
        return LoadAsDocument(stream, Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>解碼影像檔成 premul BGRA 點陣圖（caller 負責 Dispose）。</summary>
    public static SKBitmap LoadBitmap(string path) => LoadBitmap(File.ReadAllBytes(path));

    public static SKBitmap LoadBitmap(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return LoadBitmap(buffer.ToArray());
    }

    private static SKBitmap LoadBitmap(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null)
        {
            return WicCodec.TryDecode(bytes) ?? TgaCodec.TryDecode(bytes)
                ?? throw new InvalidDataException(
                    "無法辨識的影像格式。HEIC、AVIF、JPEG XL、相機 RAW 要先從 Microsoft Store 安裝對應的影像延伸模組。");
        }

        // 目標指定 sRGB：檔案帶 ICC（手機截圖多是 Display P3、相機圖是 Adobe RGB）時 codec 會先轉成 sRGB。
        // 不指定的話 Skia 照數值搬，P3 的圖進來會整張偏淡（「顏色跟原圖不一樣」的來源之一）。
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height,
            SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());

        var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            bitmap.Dispose();
            throw new InvalidDataException($"影像解碼失敗：{result}");
        }
        return bitmap;
    }

    public static Document LoadAsDocument(Stream stream, string layerName)
    {
        using var bitmap = LoadBitmap(stream);
        var info = bitmap.Info;

        var doc = new Document(info.Width, info.Height);
        var layer = new RasterLayer { Name = layerName };
        using (var pixmap = bitmap.PeekPixels())
        {
            layer.Surface.CopyFrom(pixmap, SKPointI.Empty);
        }

        lock (doc.SyncRoot)
        {
            doc.Root.Add(layer);
            doc.ActiveLayer = layer;
        }
        return doc;
    }

    /// <summary>建立含單一底色圖層的新文件。</summary>
    public static Document CreateBlankDocument(int width, int height, SKColor background, string layerName = "背景",
        float dpi = Documents.PhysicalUnits.ScreenDpi)
    {
        var doc = new Document(width, height) { Dpi = dpi };
        var layer = new RasterLayer { Name = layerName };
        if (background.Alpha > 0)
            layer.Surface.Fill(new SKRectI(0, 0, width, height), background);

        lock (doc.SyncRoot)
        {
            doc.Root.Add(layer);
            doc.ActiveLayer = layer;
        }
        return doc;
    }
}
