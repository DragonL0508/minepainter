using System.Buffers.Binary;
using System.Runtime.InteropServices;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Platform;

/// <summary>
/// 剪貼簿影像進出（Windows 專用；其他平台一律回報失敗）。
/// Avalonia 11 的 IClipboard 沒有一等影像支援，直接走 Win32：
/// - 讀：優先 "PNG"（保留 alpha；Chrome/GIMP/paint.net 都會放），
///   退而求其次 CF_DIBV5 → CF_DIB（螢幕截圖只有這個），用「補 BITMAPFILEHEADER
///   變成 BMP 檔」的老把戲交給 Skia 解碼。
/// - 寫：先放 CF_DIB（不用壓，馬上就能貼），"PNG"（含 alpha）壓好再補上去。
///
/// 複製按下去只記一筆 <see cref="OwnCopy"/> 就返回，畫影像、鋪 DIB、壓 PNG 全在背景
/// （8000×4501 光是抄一份就要幾十毫秒，以前整個視窗卡死 —— 使用者 2026-12-24）。
/// 在自己的程式裡貼上直接用留著的那份像素，不繞系統剪貼簿一圈；別的程式之後放了新東西就一定用別人的
/// （<see cref="TakenOver"/>）。Win32 剪貼簿不挑執行緒，但開與關要在同一條。
/// </summary>
internal static class ClipboardImage
{
    /// <summary>本程式最近一次複製的影像，留到剪貼簿被別人換掉、或又複製了別的。</summary>
    internal sealed class OwnCopy
    {
        private readonly Task<SKBitmap?> _pixels;
        private bool _released;

        public OwnCopy(CopySnapshot snapshot, uint sequence)
        {
            Origin = snapshot.Origin;
            Size = snapshot.Size;
            Sequence = sequence;
            _pixels = Task.Run(() =>
            {
                using (snapshot) return snapshot.Render();
            });
        }

        public SKPointI Origin { get; }
        public SKSizeI Size { get; }

        /// <summary>剪貼簿的序號停在這個數字＝從那之後沒有人動過。</summary>
        public volatile uint Sequence;

        /// <summary>
        /// 影像（共用同一塊像素，呼叫者接手自己這張）；還在畫就等它畫完，所以只能在背景呼叫。
        /// 已經放掉、或記憶體不夠畫不出來時回 null。
        /// </summary>
        public SKImage? Share()
        {
            var pixels = _pixels.GetAwaiter().GetResult();
            lock (_pixels) return _released || pixels == null ? null : SKImage.FromBitmap(pixels);
        }

        /// <summary>放掉像素（還在畫就等它畫完再放）；已經共用出去的影像不受影響。</summary>
        public void Release() => _pixels.ContinueWith(done =>
        {
            if (done.Exception != null) return; // 畫壞的沒有像素可放，錯誤由複製那邊回報
            lock (_pixels)
            {
                _released = true;
                done.Result?.Dispose();
            }
        });
    }

    private const uint CF_DIB = 8;
    private const uint CF_HDROP = 15;
    private const uint CF_DIBV5 = 17;
    private const uint GMEM_MOVEABLE = 0x0002;

    private static readonly uint PngFormat =
        OperatingSystem.IsWindows() ? RegisterClipboardFormatW("PNG") : 0;

    /// <summary>
    /// 私有格式：本程式複製時的來源座標與尺寸（x, y, w, h 四個 int32），後面接這個行程的識別碼。
    /// 別的程式複製時會先清空剪貼簿，這個格式跟著消失，所以不會有殘留的舊座標。
    /// </summary>
    private static readonly uint OriginFormat =
        OperatingSystem.IsWindows() ? RegisterClipboardFormatW("MinePainter.CopyOrigin") : 0;

    private static readonly Guid ThisProcess = Guid.NewGuid();

    private static volatile OwnCopy? _latest;
    private static Task? _placing; // 最近一次複製放 DIB 的工作；只在介面執行緒讀寫

    // ---- 寫 ----

    /// <summary>
    /// 複製：接手快照，記下「現在是誰」就回到呼叫端（在介面執行緒呼叫），影像從這一刻起就能在本程式裡貼上。
    /// 回傳的工作＝在背景把它放上系統剪貼簿，放不上去會丟例外。
    /// </summary>
    public static async Task CopyAsync(CopySnapshot snapshot)
    {
        var previous = _latest;
        var copy = new OwnCopy(snapshot, SequenceNumber());
        _latest = copy; // 先換人再放掉舊的：背景看到像素沒了，才知道是被換掉而不是畫失敗
        previous?.Release();
        _placing = Task.Run(() => PlaceDib(copy));
        await _placing;
        _ = Task.Run(() => AddPng(copy)); // DIB 已經在上面了，PNG 失敗不算複製失敗（沒人接的例外會進 crash.log）
    }

    /// <summary>關程式前等最近一次複製放上系統剪貼簿（PNG 不等，跟以前一樣），不然剛複製就關掉會什麼都沒留下。</summary>
    public static void WaitUntilPlaced()
    {
        if (_placing is { } placing) Task.WaitAny([placing], TimeSpan.FromSeconds(5));
    }

    private static void PlaceDib(OwnCopy copy)
    {
        using var image = copy.Share();
        if (_latest != copy) return; // 還沒畫完就又複製了別的
        if (image == null) throw new InsufficientMemoryException("記憶體不夠");
        using var pixels = image.PeekPixels();
        var dib = BuildDib(pixels); // 先建好才開剪貼簿：開著的時候別的程式都用不了
        try
        {
            if (!TryOpen()) throw new InvalidOperationException("無法存取剪貼簿");
            try
            {
                if (!IsCurrent(copy)) return; // 畫的時候又有人複製了別的，那份才是使用者要的
                if (!EmptyClipboard() || SetClipboardData(CF_DIB, dib) == IntPtr.Zero)
                    throw new InvalidOperationException("無法存取剪貼簿");
                dib = IntPtr.Zero; // 成功之後擁有權在系統
                SetData(OriginFormat, BuildOrigin(copy.Origin, copy.Size));
                copy.Sequence = SequenceNumber();
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            if (dib != IntPtr.Zero) GlobalFree(dib);
        }
    }

    /// <summary>影像直接寫進要交給系統的那塊記憶體。</summary>
    private static IntPtr BuildDib(SKPixmap pixels)
    {
        var size = DibCodec.SizeOf(pixels.Width, pixels.Height);
        var handle = OperatingSystem.IsWindows() && size <= int.MaxValue
            ? GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(ulong)size) : IntPtr.Zero;
        var memory = handle == IntPtr.Zero ? IntPtr.Zero : GlobalLock(handle);
        if (memory == IntPtr.Zero)
        {
            if (handle != IntPtr.Zero) GlobalFree(handle);
            throw new InsufficientMemoryException("影像太大，放不上系統剪貼簿");
        }
        DibCodec.Write(pixels, memory);
        GlobalUnlock(handle);
        return handle;
    }

    /// <summary>
    /// PNG（別的程式要 alpha 就靠它）壓好再補上去。求快不求小，實測 8000×4501 的照片：
    /// Skia 預設（全部濾鏡＋zlib 6）16 秒、41 MB；只用 Sub 濾鏡＋zlib 1 是 2.2 秒、44 MB。
    /// </summary>
    private static void AddPng(OwnCopy copy)
    {
        if (_latest != copy) return;
        using var image = copy.Share();
        if (image == null) return; // 已經換成別的，放掉了
        using var pixels = image.PeekPixels();
        using var png = new MemoryStream();
        if (!pixels.Encode(png, new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 1)) || !TryOpen()) return;
        try
        {
            if (!IsCurrent(copy)) return;
            SetData(PngFormat, png.GetBuffer().AsSpan(0, (int)png.Length));
            copy.Sequence = SequenceNumber();
        }
        finally
        {
            CloseClipboard();
        }
    }

    // ---- 剪貼簿上現在是誰的 ----

    /// <summary>
    /// 剪貼簿上還是本程式複製的那份（或者正要放上去）就回它；別的程式放了新東西就放掉留著的像素、回 null。
    /// 在背景呼叫：別的程式正佔著剪貼簿時要等。
    /// </summary>
    public static OwnCopy? Own()
    {
        if (_latest is not { } copy || SequenceNumber() == copy.Sequence) return _latest;
        if (!TryOpen()) return null; // 看不出是誰的：當成別人的，但先不放掉
        try
        {
            if (IsCurrent(copy)) return copy;
        }
        finally
        {
            CloseClipboard();
        }
        // 這中間可能又複製了新的，只清掉剛剛看的那一份
        if (Interlocked.CompareExchange(ref _latest, null, copy) == copy) copy.Release();
        return null;
    }

    /// <summary>這份還是最近一次複製，而且沒有被別的程式換掉。剪貼簿要已經開著。</summary>
    private static bool IsCurrent(OwnCopy copy) =>
        _latest == copy && !TakenOver(copy.Sequence, SequenceNumber(), GetBytes(OriginFormat));

    /// <summary>
    /// 剪貼簿從那之後被別的程式換過了：序號動過，而且上面認不出這個行程的記號。只看序號不夠 ——
    /// 自己補 PNG、上一次複製晚一步才放上去、系統補別的格式，都會讓它變。
    /// </summary>
    internal static bool TakenOver(uint sequenceThen, uint sequenceNow, byte[]? origin) =>
        sequenceNow != sequenceThen &&
        !(origin is { Length: >= 32 } && new Guid(origin.AsSpan(16, 16)) == ThisProcess);

    internal static byte[] BuildOrigin(SKPointI origin, SKSizeI size)
    {
        var bytes = new byte[32];
        BitConverter.GetBytes(origin.X).CopyTo(bytes, 0);
        BitConverter.GetBytes(origin.Y).CopyTo(bytes, 4);
        BitConverter.GetBytes(size.Width).CopyTo(bytes, 8);
        BitConverter.GetBytes(size.Height).CopyTo(bytes, 12);
        ThisProcess.TryWriteBytes(bytes.AsSpan(16));
        return bytes;
    }

    // ---- 讀別的程式放的（也在背景呼叫：來源程式可能這時候才開始產生內容）----

    /// <summary>
    /// 剪貼簿裡影像的尺寸，與本程式（另一個視窗）複製時的來源座標；沒有影像回傳 null。
    /// 只抄檔頭的幾個位元組：不必為了問一個尺寸就搬一百多 MB。
    /// </summary>
    public static (SKSizeI Size, SKPointI? Origin)? Peek()
    {
        if (!TryOpen()) return null;
        byte[]? png, dib, origin;
        try
        {
            png = GetBytes(PngFormat, 24);
            dib = png == null ? GetBytes(CF_DIBV5, 12) ?? GetBytes(CF_DIB, 12) : null;
            origin = GetBytes(OriginFormat);
        }
        finally
        {
            CloseClipboard();
        }
        if (HeaderSize(png, dib) is not { } size) return null;
        return (size, ReadOrigin(origin, size));
    }

    /// <summary>PNG 或 DIB 檔頭上的尺寸。</summary>
    internal static SKSizeI? HeaderSize(byte[]? png, byte[]? dib)
    {
        var size = SKSizeI.Empty;
        if (png != null)
        {
            // 簽章 8、區塊長度 4、"IHDR" 4，接著就是寬高
            if (png.Length >= 24)
                size = new SKSizeI(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)),
                    BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        }
        else if (dib is { Length: >= 12 })
        {
            size = new SKSizeI(BitConverter.ToInt32(dib, 4), Math.Abs(BitConverter.ToInt32(dib, 8)));
        }
        return size.Width > 0 && size.Height > 0 ? size : null;
    }

    /// <summary>本程式留下的來源座標；尺寸跟影像對不上就不能信。</summary>
    internal static SKPointI? ReadOrigin(byte[]? origin, SKSizeI size)
    {
        if (origin == null || origin.Length < 16) return null;
        if (BitConverter.ToInt32(origin, 8) != size.Width || BitConverter.ToInt32(origin, 12) != size.Height) return null;
        return new SKPointI(BitConverter.ToInt32(origin, 0), BitConverter.ToInt32(origin, 4));
    }

    /// <summary>從剪貼簿取影像（BGRA premul）。沒有影像回傳 null，解不開丟例外。</summary>
    public static SKImage? TryGetImage()
    {
        if (!TryOpen()) return null;

        byte[]? fileBytes;
        byte[]? dib;
        try
        {
            // PNG 優先（有 alpha）；沒有才拿 DIB（32 bpp 的 alpha 要自己解，見 DibCodec）
            fileBytes = GetBytes(PngFormat);
            dib = fileBytes == null ? GetBytes(CF_DIBV5) ?? GetBytes(CF_DIB) : null;
        }
        finally
        {
            CloseClipboard();
        }
        if (fileBytes == null) return dib == null ? null : DibCodec.Decode(dib);

        // 走 ImageCodec：帶 ICC 的 PNG 要轉成 sRGB，跟開檔一致。標成不可變，影像直接接手那塊像素
        using var decoded = ImageCodec.LoadBitmap(new MemoryStream(fileBytes));
        decoded.SetImmutable();
        return SKImage.FromBitmap(decoded);
    }

    /// <summary>
    /// 剪貼簿裡的檔案清單（在檔案總管按 Ctrl+C 複製檔案時放的 CF_HDROP）。沒有就是空清單。
    /// DROPFILES：pFiles（檔名區起點）、pt、fNC、fWide；之後是以 \0 分隔、雙 \0 結尾的路徑串。
    /// </summary>
    public static IReadOnlyList<string> TryGetFilePaths()
    {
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

    // ---- Win32 ----

    private static uint SequenceNumber() => OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0;

    /// <summary>剪貼簿可能被別的程式短暫鎖住，重試幾次。</summary>
    private static bool TryOpen()
    {
        for (var i = 0; OperatingSystem.IsWindows() && i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    /// <param name="limit">最多抄幾個位元組（只要檔頭的時候）。</param>
    private static byte[]? GetBytes(uint format, int limit = int.MaxValue)
    {
        if (format == 0 || !IsClipboardFormatAvailable(format)) return null;
        var handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;

        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            var size = (int)Math.Min((ulong)GlobalSize(handle), (ulong)limit);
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

    private static unsafe void SetData(uint format, ReadOnlySpan<byte> bytes)
    {
        if (format == 0) return;
        var handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(uint)bytes.Length);
        if (handle == IntPtr.Zero) return;

        var ptr = GlobalLock(handle);
        if (ptr != IntPtr.Zero)
        {
            bytes.CopyTo(new Span<byte>((void*)ptr, bytes.Length));
            GlobalUnlock(handle);
        }
        // 只有失敗時才歸我們釋放；成功後擁有權在系統
        if (ptr == IntPtr.Zero || SetClipboardData(format, handle) == IntPtr.Zero) GlobalFree(handle);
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
