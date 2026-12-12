using SkiaSharp;

namespace MinePainter.Core.IO;

/// <summary>
/// TGA（Skia 與 Windows 都不解）。支援全彩 24／32 位元與 8 位元灰階，含 RLE 壓縮。
/// shortcut: 不支援調色盤（類型 1／9）與 16 位元，遇到再加。
/// </summary>
internal static class TgaCodec
{
    /// <summary>TGA 沒有檔頭識別碼，只能看欄位合不合理；不像 TGA 回傳 null。</summary>
    public static unsafe SKBitmap? TryDecode(byte[] d)
    {
        if (d.Length < 18 || d[1] != 0) return null;
        int type = d[2], width = d[12] | d[13] << 8, height = d[14] | d[15] << 8, bpp = d[16];
        if (type is not (2 or 3 or 10 or 11) || width == 0 || height == 0) return null;
        var gray = type is 3 or 11;
        var rle = type is 10 or 11;
        if (gray ? bpp != 8 : bpp is not (24 or 32)) return null;

        var bytes = bpp / 8;
        var count = width * height; // 最大 65535²×4 超過 int：下面先擋
        if ((long)width * height * 4 > int.MaxValue) return null;
        var pos = 18 + d[0];
        if (!rle && pos + (long)count * bytes > d.Length) return null;

        var bitmap = new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
        var pixels = (uint*)bitmap.GetPixels();
        var topDown = (d[17] & 0x20) != 0; // 預設由下而上
        var anyAlpha = false;

        var i = 0;
        while (i < count)
        {
            int run = 1;
            var repeat = false;
            if (rle)
            {
                if (pos >= d.Length) break;
                var header = d[pos++];
                run = (header & 0x7F) + 1;
                repeat = (header & 0x80) != 0;
            }
            uint color = 0;
            for (var k = 0; k < run && i < count; k++, i++)
            {
                if (k == 0 || !repeat)
                {
                    if (pos + bytes > d.Length) { i = -1; break; }
                    color = gray
                        ? 0xFF000000u | (uint)(d[pos] * 0x010101)
                        : (bytes == 4 ? (uint)d[pos + 3] << 24 : 0xFF000000u)
                          | (uint)d[pos + 2] << 16 | (uint)d[pos + 1] << 8 | d[pos];
                    anyAlpha |= color >> 24 != 0;
                    pos += bytes;
                }
                var y = i / width;
                pixels[(topDown ? y : height - 1 - y) * width + i % width] = color;
            }
            if (i < 0) break;
        }
        if (i != count) // 資料比檔頭說的短
        {
            bitmap.Dispose();
            return null;
        }

        if (bytes == 4)
        {
            for (var p = 0; p < count; p++)
            {
                var c = pixels[p];
                // 有些軟體寫 32 位元卻把 alpha 全留 0：當成不透明，不然整張圖消失
                var a = anyAlpha ? c >> 24 : 255;
                pixels[p] = a << 24
                    | ((c >> 16 & 0xFF) * a + 127) / 255 << 16
                    | ((c >> 8 & 0xFF) * a + 127) / 255 << 8
                    | ((c & 0xFF) * a + 127) / 255;
            }
        }
        return bitmap;
    }
}
