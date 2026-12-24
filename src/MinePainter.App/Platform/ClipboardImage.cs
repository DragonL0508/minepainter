using System.Runtime.InteropServices;
using MinePainter.Core.IO;
using SkiaSharp;

namespace MinePainter.App.Platform;

/// <summary>
/// 剪貼簿影像進出（Windows 專用；其他平台一律回報失敗）。
/// Avalonia 11 的 IClipboard 沒有一等影像支援，直接走 Win32：
/// - 讀：優先 "PNG"（保留 alpha；Chrome/GIMP/paint.net 都會放），
///   退而求其次 CF_DIBV5 → CF_DIB（螢幕截圖只有這個），用「補 BITMAPFILEHEADER
///   變成 BMP 檔」的老把戲交給 Skia 解碼。
/// - 寫：放 "PNG"（含 alpha）、CF_DIB（鋪白底 —— DIB 沒有 alpha 語意，
///   不鋪底的話透明區在只認 DIB 的程式裡會變黑），以及本程式自己貼回用的原始像素（私有格式）。
///   PNG 要壓縮，大圖很慢（8000×4501 用 Skia 預設值要 16 秒，整個視窗卡死 —— 使用者 2026-12-24），
///   所以當下只放不用算的那兩個，PNG 在背景用求快的設定壓好再補上去。
/// 只在 UI 執行緒呼叫（Win32 剪貼簿假設 STA）。
/// </summary>
internal static class ClipboardImage
{
    private const uint CF_DIB = 8;
    private const uint CF_HDROP = 15;
    private const uint CF_DIBV5 = 17;
    private const uint GMEM_MOVEABLE = 0x0002;

    private static readonly uint PngFormat =
        OperatingSystem.IsWindows() ? RegisterClipboardFormatW("PNG") : 0;

    /// <summary>私有格式：本程式複製時的來源座標與尺寸（x, y, w, h 四個 int32）。</summary>
    private static readonly uint OriginFormat =
        OperatingSystem.IsWindows() ? RegisterClipboardFormatW("MinePainter.CopyOrigin") : 0;

    /// <summary>
    /// 私有格式：BGRA premul 的原始像素（寬高記在 <see cref="OriginFormat"/>）。本程式貼上時直接拿這份，
    /// 不必等 PNG 壓好、也不必解壓；別的程式看不懂、不會理它。
    /// </summary>
    private static readonly uint RawFormat =
        OperatingSystem.IsWindows() ? RegisterClipboardFormatW("MinePainter.Bgra") : 0;

    /// <summary>
    /// 把影像放上剪貼簿。回傳是否成功。**接手 <paramref name="image"/> 的擁有權**（背景壓 PNG 還要用，壓完才釋放）。
    /// <paramref name="origin"/> 是這份像素在文件裡的左上角座標，會用私有格式一起放上去，
    /// 讓本程式貼上時能貼回原處。<paramref name="dib"/> 是事先在背景算好的 <see cref="BuildDib"/>（沒給就當場算）。
    /// </summary>
    public static unsafe bool TrySetImage(SKImage image, SKPointI origin = default, byte[]? dib = null)
    {
        var ok = false;
        if (OperatingSystem.IsWindows() && TryOpen())
        {
            try
            {
                if (EmptyClipboard()) ok = SetData(CF_DIB, dib ?? BuildDib(image));
                if (ok)
                {
                    SetData(OriginFormat, BuildOrigin(origin, image.Width, image.Height));
                    using var pixels = image.PeekPixels();
                    if (pixels is { ColorType: SKColorType.Bgra8888, AlphaType: SKAlphaType.Premul } &&
                        pixels.RowBytes == image.Width * 4)
                        SetData(RawFormat, (byte*)pixels.GetPixels(), (long)pixels.RowBytes * image.Height);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }
        if (!ok)
        {
            image.Dispose();
            return false;
        }

        // PNG（別的程式要 alpha 就靠它）在背景壓，壓好再補上去。這中間使用者又複製了別的東西
        // （序號變了）就不補 —— 那已經不是我們的剪貼簿內容了。
        var sequence = GetClipboardSequenceNumber();
        _ = Task.Run(() =>
        {
            byte[]? png;
            using (image) png = EncodePng(image);
            if (png == null) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (GetClipboardSequenceNumber() != sequence || !TryOpen()) return;
                try
                {
                    if (GetClipboardSequenceNumber() == sequence) SetData(PngFormat, png);
                }
                finally
                {
                    CloseClipboard();
                }
            });
        });
        return true;
    }

    /// <summary>
    /// 剪貼簿用的 PNG：求快不求小。實測 8000×4501 的照片：Skia 預設（全部濾鏡＋zlib 6）16 秒、41 MB；
    /// 只用 Sub 濾鏡＋zlib 1 是 2.2 秒、44 MB。
    /// </summary>
    private static byte[]? EncodePng(SKImage image)
    {
        using var pixels = image.PeekPixels();
        using var data = pixels?.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 1))
                         ?? image.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }

    /// <summary>本程式放的原始像素（見 <see cref="RawFormat"/>）。剪貼簿要已經開著。</summary>
    private static SKImage? ReadRaw()
    {
        if (RawFormat == 0 || !IsClipboardFormatAvailable(RawFormat)) return null;
        var origin = GetBytes(OriginFormat);
        if (origin == null || origin.Length < 16) return null;
        var width = BitConverter.ToInt32(origin, 8);
        var height = BitConverter.ToInt32(origin, 12);
        if (width <= 0 || height <= 0) return null;

        var handle = GetClipboardData(RawFormat);
        if (handle == IntPtr.Zero) return null;
        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            if ((ulong)GlobalSize(handle) < (ulong)width * 4 * (ulong)height) return null;
            return SKImage.FromPixelCopy(
                new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul), ptr, width * 4);
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    /// <summary>
    /// 剪貼簿裡本程式留下的來源座標；不是本程式放的、或尺寸跟現在讀到的影像不吻合就回傳 null。
    /// 別的程式複製時會先清空剪貼簿，這個格式跟著消失，所以不會有殘留的舊座標。
    /// </summary>
    public static SKPointI? TryGetCopyOrigin(int width, int height)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!TryOpen()) return null;
        byte[]? bytes;
        try
        {
            bytes = GetBytes(OriginFormat);
        }
        finally
        {
            CloseClipboard();
        }
        if (bytes == null || bytes.Length < 16) return null;
        if (BitConverter.ToInt32(bytes, 8) != width || BitConverter.ToInt32(bytes, 12) != height) return null;
        return new SKPointI(BitConverter.ToInt32(bytes, 0), BitConverter.ToInt32(bytes, 4));
    }

    private static byte[] BuildOrigin(SKPointI origin, int width, int height)
    {
        var bytes = new byte[16];
        BitConverter.GetBytes(origin.X).CopyTo(bytes, 0);
        BitConverter.GetBytes(origin.Y).CopyTo(bytes, 4);
        BitConverter.GetBytes(width).CopyTo(bytes, 8);
        BitConverter.GetBytes(height).CopyTo(bytes, 12);
        return bytes;
    }

    /// <summary>剪貼簿裡影像的尺寸（只看檔頭，不解整張圖）；沒有影像回傳 null。</summary>
    public static (int Width, int Height)? TryGetImageSize()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!TryOpen()) return null;
        byte[]? png;
        byte[]? dib;
        try
        {
            png = GetBytes(PngFormat);
            dib = png == null ? GetBytes(CF_DIBV5) ?? GetBytes(CF_DIB) : null;
        }
        finally
        {
            CloseClipboard();
        }

        if (png != null)
        {
            using var codec = SKCodec.Create(new SKMemoryStream(png));
            return codec == null ? null : (codec.Info.Width, codec.Info.Height);
        }
        if (dib != null && dib.Length >= 12)
        {
            var width = BitConverter.ToInt32(dib, 4);
            var height = Math.Abs(BitConverter.ToInt32(dib, 8));
            return width > 0 && height > 0 ? (width, height) : null;
        }
        return null;
    }

    /// <summary>從剪貼簿取影像（BGRA premul）。沒有影像或失敗時回傳 null。</summary>
    public static SKImage? TryGetImage()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!TryOpen()) return null;

        byte[]? fileBytes;
        byte[]? dib;
        try
        {
            // 自己複製的：原始像素直接拿，不必解 PNG（而且 PNG 可能還在背景壓）
            if (ReadRaw() is { } raw) return raw;

            // PNG 優先（有 alpha）；沒有才拿 DIB（32 bpp 的 alpha 要自己解，見 DibCodec）
            fileBytes = GetBytes(PngFormat);
            dib = fileBytes == null ? GetBytes(CF_DIBV5) ?? GetBytes(CF_DIB) : null;
        }
        finally
        {
            CloseClipboard();
        }
        if (fileBytes == null) return dib == null ? null : DibCodec.Decode(dib);

        // 走 ImageCodec：帶 ICC 的 PNG 要轉成 sRGB，跟開檔一致
        using var decoded = MinePainter.Core.IO.ImageCodec.LoadBitmap(new MemoryStream(fileBytes));

        // 統一成 BGRA premul（Skia 解出來的格式依來源而異）
        var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface == null) return null;
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawBitmap(decoded, 0, 0);
        return surface.Snapshot();
    }

    /// <summary>
    /// 剪貼簿裡的檔案清單（在檔案總管按 Ctrl+C 複製檔案時放的 CF_HDROP）。沒有就是空清單。
    /// DROPFILES：pFiles（檔名區起點）、pt、fNC、fWide；之後是以 \0 分隔、雙 \0 結尾的路徑串。
    /// </summary>
    public static IReadOnlyList<string> TryGetFilePaths()
    {
        if (!OperatingSystem.IsWindows()) return [];
        if (!TryOpen()) return [];
        byte[]? drop;
        try
        {
            drop = GetBytes(CF_HDROP);
        }
        finally
        {
            CloseClipboard();
        }
        if (drop == null || drop.Length < 20) return [];

        var offset = BitConverter.ToInt32(drop, 0);
        var wide = BitConverter.ToInt32(drop, 16) != 0;
        if (offset <= 0 || offset >= drop.Length) return [];

        var text = wide
            ? System.Text.Encoding.Unicode.GetString(drop, offset, drop.Length - offset)
            : System.Text.Encoding.Default.GetString(drop, offset, drop.Length - offset);
        var result = new List<string>();
        foreach (var part in text.Split('\0'))
        {
            if (part.Length == 0) break; // 雙 \0 結尾
            result.Add(part);
        }
        return result;
    }

    // ---- DIB ⇄ BMP ----

    /// <summary>32bpp BI_RGB、由下而上、鋪白底的 CF_DIB 資料。不碰剪貼簿，可以在背景執行緒算。</summary>
    public static byte[] BuildDib(SKImage image)
    {
        var w = image.Width;
        var h = image.Height;
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White); // alpha 落地成白底（premul + 不透明 = 直通值）
            canvas.DrawImage(image, 0, 0);
        }

        var stride = w * 4;
        var dib = new byte[40 + stride * h];
        BitConverter.GetBytes(40).CopyTo(dib, 0);          // biSize
        BitConverter.GetBytes(w).CopyTo(dib, 4);           // biWidth
        BitConverter.GetBytes(h).CopyTo(dib, 8);           // biHeight（正值 = 由下而上）
        BitConverter.GetBytes((ushort)1).CopyTo(dib, 12);  // biPlanes
        BitConverter.GetBytes((ushort)32).CopyTo(dib, 14); // biBitCount
        BitConverter.GetBytes(0).CopyTo(dib, 16);          // biCompression = BI_RGB
        BitConverter.GetBytes(stride * h).CopyTo(dib, 20); // biSizeImage

        var pixels = bmp.GetPixels();
        for (var y = 0; y < h; y++)
        {
            Marshal.Copy(pixels + y * stride, dib, 40 + (h - 1 - y) * stride, stride);
        }
        return dib;
    }

    // ---- Win32 ----

    /// <summary>剪貼簿可能被別的程式短暫鎖住，重試幾次。</summary>
    private static bool TryOpen()
    {
        for (var i = 0; i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    private static byte[]? GetBytes(uint format)
    {
        if (format == 0 || !IsClipboardFormatAvailable(format)) return null;
        var handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;

        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            var size = (int)GlobalSize(handle);
            if (size <= 0) return null;
            var bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, size);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static unsafe bool SetData(uint format, byte[] bytes)
    {
        fixed (byte* source = bytes) return SetData(format, source, bytes.Length);
    }

    private static unsafe bool SetData(uint format, byte* source, long length)
    {
        if (format == 0) return false;
        var handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(ulong)length);
        if (handle == IntPtr.Zero) return false;

        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(handle);
            return false;
        }
        Buffer.MemoryCopy(source, (void*)ptr, length, length);
        GlobalUnlock(handle);

        if (SetClipboardData(format, handle) == IntPtr.Zero)
        {
            GlobalFree(handle); // 只有失敗時才歸我們釋放；成功後擁有權在系統
            return false;
        }
        return true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
