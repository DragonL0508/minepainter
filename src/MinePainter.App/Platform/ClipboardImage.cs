using System.Buffers.Binary;
using System.Runtime.InteropServices;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;

namespace MinePainter.App.Platform;

/// <summary>
/// 剪貼簿影像進出（Windows 專用；其他平台一律回報失敗）。
/// Avalonia 11 的 IClipboard 沒有一等影像支援，直接走 Win32（<see cref="SystemClipboard"/>）：
/// - 讀：優先 "PNG"（保留 alpha；Chrome/GIMP/paint.net 都會放），
///   退而求其次 CF_DIBV5 → CF_DIB（螢幕截圖只有這個），用「補 BITMAPFILEHEADER
///   變成 BMP 檔」的老把戲交給 Skia 解碼。
/// - 寫：先放 CF_DIB（不用壓，馬上就能貼），"PNG"（含 alpha）壓好再補上去。
///
/// 複製按下去只記一筆 <see cref="OwnCopy"/> 就返回，畫影像、鋪 DIB、壓 PNG 全在背景
/// （8000×4501 光是抄一份就要幾十毫秒，以前整個視窗卡死 —— 使用者 2026-12-24）。
/// 在自己的程式裡貼上直接用留著的那份像素，不繞系統剪貼簿一圈；別的程式之後放了新東西就一定用別人的
/// （<see cref="TakenOver"/>）。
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

        /// <summary>影像畫不出來（多半是記憶體不夠）。</summary>
        public bool Failed => _pixels.IsCompleted && (_pixels.IsFaulted || _pixels.Result == null);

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

    private static readonly uint PngFormat = SystemClipboard.Register("PNG");

    /// <summary>
    /// 私有格式：本程式複製時的來源座標與尺寸（x, y, w, h 四個 int32），後面接這個行程的識別碼。
    /// 別的程式複製時會先清空剪貼簿，這個格式跟著消失，所以不會有殘留的舊座標。
    /// </summary>
    private static readonly uint OriginFormat = SystemClipboard.Register("MinePainter.CopyOrigin");

    private static readonly Guid ThisProcess = Guid.NewGuid();

    /// <summary>測試換成假的（見 <see cref="SystemClipboard"/>）。</summary>
    internal static SystemClipboard Clipboard { get; set; } = new();

    private static volatile OwnCopy? _latest;
    private static Task? _finishing; // 最近一次複製放上系統剪貼簿的工作，DIB 與 PNG 都算；只在介面執行緒讀寫

    // ---- 寫 ----

    /// <summary>
    /// 複製：接手快照，記下「現在是誰」就回到呼叫端（在介面執行緒呼叫），影像從這一刻起就能在本程式裡貼上。
    /// 回傳的工作＝在背景把它放上系統剪貼簿：true＝別的程式貼得到了；false＝還沒放好就又複製了別的，輪不到這份。
    /// 放不上去會丟例外。
    /// </summary>
    public static Task<bool> CopyAsync(CopySnapshot snapshot)
    {
        var previous = _latest;
        var copy = new OwnCopy(snapshot, Clipboard.SequenceNumber);
        _latest = copy; // 先換人再放掉舊的：背景看到像素沒了，才知道是被換掉而不是畫失敗
        previous?.Release();
        var placing = Task.Run(() => PlaceDib(copy));
        // PNG 直接接在後面，不繞回介面執行緒：剛複製就關程式時訊息迴圈已經停了，排回去的事不會跑。
        // DIB 已經在上面了，PNG 失敗不算複製失敗（沒人接的例外會進 crash.log）
        _finishing = placing.ContinueWith(done =>
        {
            if (done.Result) AddPng(copy);
        }, TaskContinuationOptions.OnlyOnRanToCompletion);
        return placing;
    }

    /// <summary>
    /// 視窗關掉之後、行程結束之前等最近一次複製放好。PNG 也要等：只剩 DIB 的話，重開之後貼上，透明的地方是白底。
    /// 視窗已經不在了，多等幾秒沒有人看得到；有上限是怕真的卡住時，永遠留著一個看不見的行程。
    /// </summary>
    public static void WaitUntilPlaced()
    {
        if (_finishing is { } finishing) Task.WaitAny([finishing], TimeSpan.FromSeconds(30));
    }

    private static bool PlaceDib(OwnCopy copy)
    {
        using var image = copy.Share();
        if (_latest != copy) return false; // 還沒畫完就又複製了別的
        if (image == null) throw new InsufficientMemoryException("記憶體不夠");
        using var pixels = image.PeekPixels();
        // 先建好才開剪貼簿：開著的時候別的程式都用不了
        var dib = SystemClipboard.Allocate(DibCodec.SizeOf(pixels.Width, pixels.Height), to => DibCodec.Write(pixels, to));
        if (dib == IntPtr.Zero) throw new InsufficientMemoryException("影像太大，放不上系統剪貼簿");
        try
        {
            if (!Clipboard.TryOpen()) throw new InvalidOperationException("無法存取剪貼簿");
            try
            {
                if (!IsCurrent(copy)) return false; // 畫的時候又有人複製了別的，那份才是使用者要的
                if (!Clipboard.Empty()) throw new InvalidOperationException("無法存取剪貼簿");
                // 記號要比影像先放：系統收不下影像時剪貼簿已經清空了，沒有記號會當成是別的程式換掉的，
                // 連留在本程式裡的那份也一起放掉
                SetData(OriginFormat, BuildOrigin(copy.Origin, copy.Size));
                if (!Clipboard.Set(CF_DIB, dib)) throw new InvalidOperationException("系統剪貼簿放不下這張影像");
                dib = IntPtr.Zero; // 成功之後擁有權在系統
                copy.Sequence = Clipboard.SequenceNumber;
                return true;
            }
            finally
            {
                Clipboard.Close();
            }
        }
        finally
        {
            if (dib != IntPtr.Zero) SystemClipboard.Free(dib);
        }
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
        if (!pixels.Encode(png, new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 1)) || !Clipboard.TryOpen()) return;
        try
        {
            if (!IsCurrent(copy)) return;
            SetData(PngFormat, new ArraySegment<byte>(png.GetBuffer(), 0, (int)png.Length));
            copy.Sequence = Clipboard.SequenceNumber;
        }
        finally
        {
            Clipboard.Close();
        }
    }

    private static void SetData(uint format, ArraySegment<byte> bytes)
    {
        var memory = SystemClipboard.Allocate(bytes.Count, to => Marshal.Copy(bytes.Array!, bytes.Offset, to, bytes.Count));
        if (memory != IntPtr.Zero && !Clipboard.Set(format, memory)) SystemClipboard.Free(memory);
    }

    // ---- 剪貼簿上現在是誰的 ----

    /// <summary>
    /// 剪貼簿上還是本程式複製的那份（或者正要放上去）就回它；別的程式放了新東西就放掉留著的像素、回 null。
    /// 在背景呼叫：別的程式正佔著剪貼簿時要等。
    /// </summary>
    public static OwnCopy? Own()
    {
        // 畫不出來的等於沒複製到：剪貼簿上原本的內容還在，不能擋著不讓貼
        if (_latest is not { Failed: false } copy) return null;
        if (Clipboard.SequenceNumber == copy.Sequence) return copy;
        if (!Clipboard.TryOpen()) return null; // 看不出是誰的：當成別人的，但先不放掉
        try
        {
            if (IsCurrent(copy)) return copy;
        }
        finally
        {
            Clipboard.Close();
        }
        // 這中間可能又複製了新的，只清掉剛剛看的那一份
        if (Interlocked.CompareExchange(ref _latest, null, copy) == copy) copy.Release();
        return null;
    }

    /// <summary>這份還是最近一次複製，而且沒有被別的程式換掉。剪貼簿要已經開著。</summary>
    private static bool IsCurrent(OwnCopy copy) =>
        _latest == copy && !TakenOver(copy.Sequence, Clipboard.SequenceNumber, Clipboard.Get(OriginFormat));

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
        if (!Clipboard.TryOpen()) return null;
        byte[]? png, dib, origin;
        try
        {
            png = Clipboard.Get(PngFormat, 24);
            dib = png == null ? Clipboard.Get(CF_DIBV5, 12) ?? Clipboard.Get(CF_DIB, 12) : null;
            origin = Clipboard.Get(OriginFormat);
        }
        finally
        {
            Clipboard.Close();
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
        if (!Clipboard.TryOpen()) return null;

        byte[]? fileBytes;
        byte[]? dib;
        try
        {
            // PNG 優先（有 alpha）；沒有才拿 DIB（32 bpp 的 alpha 要自己解，見 DibCodec）
            fileBytes = Clipboard.Get(PngFormat);
            dib = fileBytes == null ? Clipboard.Get(CF_DIBV5) ?? Clipboard.Get(CF_DIB) : null;
        }
        finally
        {
            Clipboard.Close();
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
        if (!Clipboard.TryOpen()) return [];
        byte[]? drop;
        try
        {
            drop = Clipboard.Get(CF_HDROP);
        }
        finally
        {
            Clipboard.Close();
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
}
