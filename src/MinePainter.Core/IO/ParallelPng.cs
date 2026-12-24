using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace MinePainter.Core.IO;

/// <summary>
/// 用上所有核心的 PNG 寫出器。影像橫切成一條一條，各條自己濾波、自己壓，再依序接成一張標準 PNG
/// （一條一個 IDAT），任何程式都打得開。Skia 的編碼器整張只用一條執行緒，36 MP 要十幾秒。
///
/// 接得起來是因為 <see cref="DeflateStream.Flush"/> 讓壓縮資料停在位元組邊界、又不標「最後一塊」，
/// 首尾相接仍是一條合法的 zlib 串流。哪天執行階段不這樣收尾了，整張改請 Skia 編 ——
/// 寧可慢，也不能寫出打不開的檔。
/// </summary>
public static unsafe partial class ParallelPng
{
    /// <summary>把影像第 <paramref name="y"/> 列起的幾列填成 RGBA（非 premul）。好幾條執行緒會同時呼叫。</summary>
    internal delegate void RowSource(int y, int rows, IntPtr destination, int rowBytes);

    /// <summary>壓好的一條；<paramref name="Joinable"/>＝真的停在位元組邊界，後面可以直接接下一條。</summary>
    private readonly record struct Strip(MemoryStream Data, int Length, uint Crc, uint Adler, int RawLength, bool Joinable);

    // PNG 規格的濾鏡代碼
    private const byte None = 0, Sub = 1, Up = 2, Average = 3, Paeth = 4;

    /// <summary>求快時一條幾列。要整除一格的高度：開檔時一條執行緒顧一整列格子（見 TryDecode）。</summary>
    private const int FastStripRows = 64;

    /// <summary>求小時一條約多少原始資料。每條都從空字典壓起，切得跟求快時一樣碎，平塗與文字的圖會大好幾個百分點。</summary>
    private const int SmallStripBytes = 2 << 20;

    /// <summary>每列前後留的空白：濾鏡要看左邊那個像素，向量也會讀寫超出列尾，有餘裕就不必替頭尾另寫一套。</summary>
    private const int Pad = 64;

    private const int StripFormatVersion = 1;

    private static readonly Vector<byte> Lanes =
        new(Enumerable.Range(0, Vector<byte>.Count).Select(i => (byte)i).ToArray());

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> SyncTail => [0x00, 0x00, 0xFF, 0xFF];
    private static ReadOnlySpan<byte> HeaderChunk => "IHDR"u8;
    private static ReadOnlySpan<byte> DataChunk => "IDAT"u8;
    private static ReadOnlySpan<byte> EndChunk => "IEND"u8;

    /// <summary>
    /// 自訂的輔助塊「這張圖切成幾條、一條幾列」，開檔時才能逐條平行解。
    /// 大小寫照規格：可以忽略、私有、改過像素的程式不可以留著它。
    /// </summary>
    private static ReadOnlySpan<byte> StripChunk => "mpTS"u8;

    /// <summary>
    /// 把一張圖寫成 PNG。手上只有指標、寬高與 stride 的，包成 <c>new SKPixmap(info, 指標, stride)</c> 再傳進來。
    /// </summary>
    /// <param name="small">
    /// false＝求快（專案檔、剪貼簿）：Sub 濾鏡＋最快的壓縮。
    /// true＝求小（匯出成圖）：逐列挑濾鏡＋一般壓縮，整張不透明就不存 alpha；檔案大小與 Skia 的預設參數相當。
    /// </param>
    /// <param name="background">使用者沒有在等它、可能正在畫：少用幾個核心。</param>
    public static void Write(SKPixmap pixels, Stream output, bool small = false, bool background = false) =>
        Write(pixels.Width, pixels.Height, RowsOf(pixels), output, small, opaque: small && IsOpaque(pixels), background);

    internal static void Write(int width, int height, RowSource source, Stream output,
        bool small = false, bool opaque = false, bool background = false)
    {
        var channels = opaque ? 3 : 4;
        var stripRows = small ? Math.Max(FastStripRows, SmallStripBytes / (width * channels + 1)) : FastStripRows;
        var strips = new Strip[(height + stripRows - 1) / stripRows];
        ForEach(strips.Length, background, i =>
        {
            var y = i * stripRows;
            strips[i] = Pack(source, y, Math.Min(stripRows, height - y), width, channels, small);
        });

        if (Array.Exists(strips, strip => !strip.Joinable))
        {
            WriteWithSkia(width, height, source, output, small);
            return;
        }

        output.Write(Signature);
        // 寬、高、每通道 8 位元、RGB 或 RGBA，其餘三個 0＝唯一的壓縮法、唯一的濾波法、不交錯
        Span<byte> header = stackalloc byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 8, (byte)(opaque ? 2 : 6), 0, 0, 0 };
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        WriteChunk(output, HeaderChunk, header);
        if (!small)
        {
            // 匯出的檔不寫：解得回來的只有 Sub 濾鏡，而且那是給別的程式開的
            Span<byte> layout = stackalloc byte[12];
            BinaryPrimitives.WriteInt32BigEndian(layout, StripFormatVersion);
            BinaryPrimitives.WriteInt32BigEndian(layout[4..], stripRows);
            BinaryPrimitives.WriteInt32BigEndian(layout[8..], strips.Length);
            WriteChunk(output, StripChunk, layout);
        }

        WriteChunk(output, DataChunk, [0x78, 0x01]); // zlib 檔頭
        var adler = 1u;
        foreach (var strip in strips)
        {
            WriteChunk(output, DataChunk, strip.Data.GetBuffer().AsSpan(0, strip.Length), strip.Crc);
            adler = CombineAdler(adler, strip.Adler, strip.RawLength);
        }
        Span<byte> tail = stackalloc byte[] { 0x03, 0x00, 0, 0, 0, 0 }; // 空的「最後一塊」＋整段的檢查碼
        BinaryPrimitives.WriteUInt32BigEndian(tail[2..], adler);
        WriteChunk(output, DataChunk, tail);
        WriteChunk(output, EndChunk, []);
    }

    /// <summary>整張交給 Skia：慢，但一定是合法的 PNG。</summary>
    internal static void WriteWithSkia(int width, int height, RowSource source, Stream output, bool small)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        source(0, height, bitmap.GetPixels(), bitmap.RowBytes);
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(small ? SKPngEncoderOptions.Default : new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 1))
            ?? throw new InvalidOperationException("PNG 編碼失敗。");
        data.SaveTo(output);
    }

    /// <summary>premul 換成非 premul 交給 Skia 做，捨入才跟它自己的編碼器、解碼器對得上（來回一趟等於原值）。</summary>
    internal static RowSource RowsOf(SKPixmap pixels) => (y, rows, destination, rowBytes) =>
    {
        var info = new SKImageInfo(pixels.Width, rows, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (!pixels.ReadPixels(info, destination, rowBytes, 0, y)) throw new InvalidOperationException("PNG 編碼失敗。");
    };

    private static bool IsOpaque(SKPixmap pixels)
    {
        if (pixels.AlphaType == SKAlphaType.Opaque) return true;
        if (pixels.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)) return false;
        var (width, height, rowBytes) = (pixels.Width, pixels.Height, pixels.RowBytes);
        var first = (byte*)pixels.GetPixels();
        for (var y = 0; y < height; y++)
        {
            var row = new ReadOnlySpan<uint>(first + (long)y * rowBytes, width);
            if (row.ContainsAnyExceptInRange(0xFF000000u, uint.MaxValue)) return false;
        }
        return true;
    }

    /// <summary>分給多條執行緒做，全部做完才返回。</summary>
    private static void ForEach(int count, bool background, Action<int> body)
    {
        var options = new ParallelOptions
        {
            // 前景留一個核心給畫面；背景備份時使用者正在畫，只拿四分之一
            MaxDegreeOfParallelism = Math.Max(1, background ? Environment.ProcessorCount / 4 : Environment.ProcessorCount - 1),
        };
        try
        {
            // 一次發一份：Parallel.For 會一口氣發好幾份給同一條執行緒，最後變成大家都在等它
            Parallel.ForEach(
                Partitioner.Create(Enumerable.Range(0, count), EnumerablePartitionerOptions.NoBuffering), options, body);
        }
        catch (AggregateException ex) when (ex.InnerException is { } first)
        {
            ExceptionDispatchInfo.Throw(first); // 使用者看到的要是原本那句「為什麼存不了」
        }
    }

    // ---- 一條：濾波＋壓縮 ----

    private static Strip Pack(RowSource source, int y, int rows, int width, int channels, bool small)
    {
        var length = width * channels;
        var stride = width * 4 + Pad;
        var filteredLength = checked(rows * (length + 1)); // 寬到放不下就直接失敗，不能寫出界
        // [空白][列][空白][列]…[空白][濾好的資料][空白]
        var memory = (byte*)NativeMemory.Alloc((nuint)(Pad + (long)rows * stride + filteredLength + Pad));
        try
        {
            var pixels = memory + Pad;
            var filtered = pixels + (long)rows * stride;
            for (var r = 0; r < rows; r++) new Span<byte>(pixels + (long)r * stride - Pad, Pad).Clear();
            source(y, rows, (IntPtr)pixels, stride);

            byte* above = null; // 每條的第一列不看上一列：那一列在別條執行緒手上
            for (var r = 0; r < rows; r++)
            {
                var row = pixels + (long)r * stride;
                var output = filtered + (long)r * (length + 1);
                if (channels == 3) DropAlpha(row, width);
                var filter = small ? ChooseFilter(row, above, length, channels) : Sub;
                *output = filter;
                ApplyFilter(filter, row, above, output + 1, length, channels);
                above = row;
            }

            var raw = new ReadOnlySpan<byte>(filtered, filteredLength);
            var data = new MemoryStream(filteredLength / 2);
            int end;
            using (var deflate = new DeflateStream(data, small ? CompressionLevel.Optimal : CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write(raw);
                deflate.Flush();
                end = (int)data.Length; // Dispose 會再補一個「最後一塊」，那個不能要
            }
            var packed = data.GetBuffer().AsSpan(0, end);
            return new Strip(data, end, Crc32(Crc32(0, DataChunk), packed), Adler32(raw), filteredLength, packed.EndsWith(SyncTail));
        }
        finally
        {
            NativeMemory.Free(memory);
        }
    }

    /// <summary>RGBA 就地擠成 RGB；目的永遠不超過來源，由左往右做就不會蓋到還沒讀的。</summary>
    private static void DropAlpha(byte* row, int width)
    {
        for (var x = 0; x < width; x++) *(uint*)(row + x * 3) = ((uint*)row)[x];
    }

    /// <summary>
    /// 挑這一列最好壓的濾鏡，與 libpng 同一套估法：差值當有號數取絕對值加總，最小的勝，同分取代碼小的。
    /// <paramref name="above"/> 是 null＝這一列不能看上一列。
    /// </summary>
    private static byte ChooseFilter(byte* row, byte* above, int length, int channels)
    {
        Vector<uint> none = default, sub = default, up = default, average = default, paeth = default;
        for (var i = 0; i < length; i += Vector<byte>.Count)
        {
            // 最後一個向量超出列尾的部分不能算進去
            var keep = length - i >= Vector<byte>.Count
                ? Vector<byte>.AllBitsSet
                : Vector.LessThan(Lanes, new Vector<byte>((byte)(length - i)));
            var x = Load(row + i);
            var a = Load(row + i - channels);
            none += Cost(x & keep);
            sub += Cost((x - a) & keep);
            if (above == null) continue;
            var b = Load(above + i);
            var c = Load(above + i - channels);
            up += Cost((x - b) & keep);
            average += Cost((x - Mean(a, b)) & keep);
            paeth += Cost((x - Predict(a, b, c)) & keep);
        }

        var best = None;
        var least = Vector.Sum(none);
        Consider(Sub, sub);
        if (above == null) return best;
        Consider(Up, up);
        Consider(Average, average);
        Consider(Paeth, paeth);
        return best;

        void Consider(byte filter, Vector<uint> cost)
        {
            var total = Vector.Sum(cost);
            if (total < least) (best, least) = (filter, total);
        }
    }

    private static void ApplyFilter(byte filter, byte* row, byte* above, byte* output, int length, int channels)
    {
        for (var i = 0; i < length; i += Vector<byte>.Count)
        {
            var predicted = filter switch
            {
                Sub => Load(row + i - channels),
                Up => Load(above + i),
                Average => Mean(Load(row + i - channels), Load(above + i)),
                Paeth => Predict(Load(row + i - channels), Load(above + i), Load(above + i - channels)),
                _ => Vector<byte>.Zero,
            };
            Unsafe.WriteUnaligned(output + i, Load(row + i) - predicted);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<byte> Load(byte* p) => Unsafe.ReadUnaligned<Vector<byte>>(p);

    /// <summary>每個位元組當有號數取絕對值，四個一組加起來（一列再寬也不會溢位）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> Cost(Vector<byte> residual)
    {
        Vector.Widen(Vector.Min(residual, Vector<byte>.Zero - residual), out var low, out var high);
        Vector.Widen(low + high, out var lower, out var upper);
        return lower + upper;
    }

    /// <summary>(a + b) / 2 無條件捨去；先拆成「兩邊都有的」和「只有一邊有的一半」，中間值才不會溢位。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<byte> Mean(Vector<byte> a, Vector<byte> b) =>
        (a & b) + (Vector.AsVectorByte(Vector.ShiftRightLogical(Vector.AsVectorUInt16(a ^ b), 1)) & new Vector<byte>(0x7F));

    /// <summary>
    /// PNG 的 Paeth 預測：a（左）、b（上）、c（左上）裡最接近 a + b − c 的那個，平手依 a、b、c 的順序。
    /// 三個距離是 |b−c|、|a−c|、|(a−c)+(b−c)|。兩個差同號時第三個一定最大、輪不到 c，
    /// 填 255 就好；異號時它是前兩個距離的差 —— 全程不必放寬成 16 位元。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<byte> Predict(Vector<byte> a, Vector<byte> b, Vector<byte> c)
    {
        var toA = Vector.Max(b, c) - Vector.Min(b, c);
        var toB = Vector.Max(a, c) - Vector.Min(a, c);
        var opposite = (Vector.LessThan(a, c) & Vector.LessThan(c, b)) | (Vector.LessThan(c, a) & Vector.LessThan(b, c));
        var toC = Vector.ConditionalSelect(opposite, Vector.Max(toA, toB) - Vector.Min(toA, toB), Vector<byte>.AllBitsSet);
        var useA = Vector.LessThanOrEqual(toA, toB) & Vector.LessThanOrEqual(toA, toC);
        return Vector.ConditionalSelect(useA, a, Vector.ConditionalSelect(Vector.LessThanOrEqual(toB, toC), b, c));
    }

    // ---- 檔案骨架與檢查碼 ----

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data) =>
        WriteChunk(output, type, data, Crc32(Crc32(0, type), data));

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data, uint crc)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(head, data.Length);
        type.CopyTo(head[4..]);
        output.Write(head);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(head, crc);
        output.Write(head[..4]);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[8 * 256];
        for (var i = 0; i < 256; i++)
        {
            var value = (uint)i;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        for (var i = 256; i < table.Length; i++) table[i] = (table[i - 256] >> 8) ^ table[table[i - 256] & 0xFF];
        return table;
    }

    /// <summary>CRC-32（PNG、ZIP 用的那個），一次吃 8 個位元組；可以接著上一段的結果繼續算。</summary>
    private static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        var table = CrcTable;
        crc = ~crc;
        for (; data.Length >= 8; data = data[8..])
        {
            var low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            var high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = table[0x700 + (low & 0xFF)] ^ table[0x600 + (low >> 8 & 0xFF)]
                ^ table[0x500 + (low >> 16 & 0xFF)] ^ table[0x400 + (low >> 24)]
                ^ table[0x300 + (high & 0xFF)] ^ table[0x200 + (high >> 8 & 0xFF)]
                ^ table[0x100 + (high >> 16 & 0xFF)] ^ table[high >> 24];
        }
        foreach (var value in data) crc = (crc >> 8) ^ table[(crc ^ value) & 0xFF];
        return ~crc;
    }

    private const uint AdlerBase = 65521;

    private static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        while (!data.IsEmpty)
        {
            var part = data[..Math.Min(5552, data.Length)]; // 32 位元不溢位前最多加得了這麼多個
            foreach (var value in part)
            {
                a += value;
                b += a;
            }
            a %= AdlerBase;
            b %= AdlerBase;
            data = data[part.Length..];
        }
        return b << 16 | a;
    }

    /// <summary>兩段相接之後的 Adler-32：第二段是從 (1, 0) 起算的，補上「其實接在第一段後面」差的那些。</summary>
    private static uint CombineAdler(uint first, uint second, int secondLength)
    {
        var rest = (uint)secondLength % AdlerBase;
        var start = first & 0xFFFF;
        var a = (start + (second & 0xFFFF) + AdlerBase - 1) % AdlerBase;
        var b = (rest * start % AdlerBase + (first >> 16) + (second >> 16) + AdlerBase - rest) % AdlerBase;
        return b << 16 | a;
    }
}
