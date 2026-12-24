using System.IO.Compression;
using System.Text.Json;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.Layers;
using MinePainter.Core.Vectors;

namespace MinePainter.Core.IO;

/// <summary>存檔分兩段：拍下這一刻（文件鎖內幾毫秒），再慢慢寫。寫的時候文件照常可以改。</summary>
public static partial class MppFormat
{
    /// <summary>拍下現在的樣子，寫完才返回。</summary>
    /// <param name="background">
    /// 自動備份：只借少數核心，也不附縮圖 —— 縮圖要把整張合成一遍，而備份檔沒有人會去看它的縮圖。
    /// </param>
    public static void Save(Document doc, string path, IProgress<double>? progress = null, bool background = false)
    {
        using var capture = new Capture(doc, thumbnail: !background);
        capture.WriteTo(path, progress, background);
    }

    /// <summary>某一刻要存進檔案的全部東西：tile 只加引用、原圖借著不放，之後文件怎麼改、甚至關掉都不影響它。</summary>
    public sealed class Capture : IDisposable
    {
        private readonly IDisposable _hold = LayerPixelSource.HoldPixels(); // 要在進文件鎖之前拿
        private readonly PendingImages _images = new();
        private readonly Manifest _manifest;
        private readonly Document? _forThumbnail;

        public Capture(Document doc, bool thumbnail = true)
        {
            try
            {
                lock (doc.SyncRoot)
                {
                    _manifest = new Manifest
                    {
                        Width = doc.Width,
                        Height = doc.Height,
                        OutputWidth = doc.IsFastMode ? doc.OutputWidth : 0,
                        OutputHeight = doc.IsFastMode ? doc.OutputHeight : 0,
                        Dpi = doc.Dpi,
                        Print = doc.Print is { } print
                            ? new PrintDto { BleedMm = print.BleedMm, SafeMm = print.SafeMm }
                            : null,
                        Root = BuildNode(doc.Root, _images),
                    };
                    // 只有真的寫了原始高清來源才升版本，一般檔案照舊是 v1（舊版程式仍讀得到）
                    if (_images.HasSources) _manifest.FormatVersion = PixelSourceFormatVersion;
                    if (doc.Descendants().Any(n => n is RasterLayer r && r.Elements.Any(e => e is PathElement)))
                        _manifest.FormatVersion = PathFormatVersion;
                    if (thumbnail) _forThumbnail = OutputRender.Freeze(doc);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <param name="progress">回報 0..1（PNG 編碼是大頭，按圖的張數均分）。</param>
        /// <param name="background">使用者正在畫：只借少數核心。</param>
        public void WriteTo(string path, IProgress<double>? progress = null, bool background = false)
        {
            var total = _images.Items.Count + 2; // 縮圖合成 + 縮圖寫入各算一步
            var done = 0;
            void Step() => progress?.Report(++done / (double)total);

            using var composite = _forThumbnail == null ? null : Compositor.RenderComposite(_forThumbnail);
            Step();

            AtomicFile.Write(path, file =>
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Create);

                using (var manifestStream = zip.CreateEntry("manifest.json").Open())
                {
                    JsonSerializer.Serialize(manifestStream, _manifest, JsonOptions);
                }

                foreach (var (entry, write) in _images.Items)
                {
                    // PNG 已經壓縮過，ZIP 再 deflate 一次只是浪費 CPU —— 直接存
                    using var stream = zip.CreateEntry(entry, CompressionLevel.NoCompression).Open();
                    write(stream, background);
                    Step();
                }

                if (composite != null) WriteThumbnail(zip, composite);
                Step();
            });
        }

        public void Dispose()
        {
            _images.Dispose();
            _forThumbnail?.Dispose();
            _hold.Dispose();
        }
    }
}
