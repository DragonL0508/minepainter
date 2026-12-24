using MinePainter.App.Platform;
using MinePainter.App.Views;
using MinePainter.Core.History;
using MinePainter.Core.IO;
using MinePainter.Core.Tools;
using SkiaSharp;
using Xunit;

namespace MinePainter.App.Tests;

/// <summary>
/// 複製、貼上跟系統剪貼簿之間的規則：判斷、檔頭解析、留著的那份像素、放上去的順序。
/// 系統剪貼簿是使用者的東西，測試一律用假的。
/// </summary>
public sealed class ClipboardImageTests : IDisposable
{
    private const uint CF_DIB = 8;

    private readonly FakeClipboard _clipboard = new();

    public ClipboardImageTests() => ClipboardImage.Clipboard = _clipboard;

    public void Dispose()
    {
        ClipboardImage.WaitUntilPlaced(); // 背景還在補 PNG 的話，會補到下一個測試的剪貼簿上
        ClipboardImage.Clipboard = new SystemClipboard();
    }

    /// <summary>規則同 Win32：一次只有一個人開得了；清空、每放一樣東西，序號都往前走；收下的記憶體歸它管。</summary>
    private sealed class FakeClipboard : SystemClipboard
    {
        private readonly SemaphoreSlim _opened = new(1);
        private readonly Dictionary<uint, byte[]> _data = [];
        private volatile uint _sequence = 1;

        /// <summary>收不下的格式（系統的記憶體不夠）。</summary>
        public uint Refused { get; set; }

        public override uint SequenceNumber => _sequence;

        public override bool TryOpen()
        {
            _opened.Wait();
            return true;
        }

        public override void Close() => _opened.Release();

        public override bool Empty()
        {
            _data.Clear();
            _sequence++;
            return true;
        }

        public override bool Set(uint format, IntPtr memory)
        {
            if (format == Refused) return false;
            _data[format] = Read(memory)!;
            Free(memory);
            _sequence++;
            return true;
        }

        public override byte[]? Get(uint format, int limit = int.MaxValue) =>
            _data.TryGetValue(format, out var bytes) ? bytes[..Math.Min(limit, bytes.Length)] : null;
    }

    /// <summary>視窗關了、訊息迴圈停了：排回介面執行緒的事不會再跑。</summary>
    private sealed class ClosedWindow : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    private static CopySnapshot Copy(SKColor color)
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 200, color));
        return CopySnapshot.OfActiveLayer(session)!; // 快照不靠原本的文件
    }

    private static SKColor PixelOf(SKImage? image)
    {
        Assert.NotNull(image);
        using var pixels = image.PeekPixels();
        return pixels.GetPixelColor(299, 199);
    }

    [Fact]
    public void 剛複製就關程式_重開之後貼上_透明的地方還是透明()
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new ClosedWindow());
        try
        {
            _ = ClipboardImage.CopyAsync(Copy(SKColors.Red.WithAlpha(128)));
            ClipboardImage.WaitUntilPlaced();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }

        using var pasted = ClipboardImage.TryGetImage(); // 重開的程式沒有留著的那份，只看得到剪貼簿上的
        Assert.Equal(128, PixelOf(pasted).Alpha); // 255＝結束前沒等 PNG，只剩鋪了白底的 DIB
    }

    [Fact]
    public async Task 連按兩次複製_放上去的是後一次()
    {
        _clipboard.TryOpen(); // 別的程式正佔著，兩次都還放不上去
        var first = ClipboardImage.CopyAsync(Copy(SKColors.Red));
        var second = ClipboardImage.CopyAsync(Copy(SKColors.Blue));
        _clipboard.Close();

        Assert.False(await first, "放上去的不是這份，不能說它貼得到別的程式了");
        Assert.True(await second);
        using var pasted = ClipboardImage.TryGetImage();
        Assert.Equal(SKColors.Blue, PixelOf(pasted));
    }

    [Fact]
    public async Task 影像算得久要講一聲_不然貼到別的程式會是上一次的內容()
    {
        static async Task<List<string>> Said(bool placed)
        {
            var said = new List<string>();
            var placing = new TaskCompletionSource<bool>();
            await MainWindow.SayWhenPlacedAsync(placing.Task, message =>
            {
                said.Add(message);
                placing.TrySetResult(placed); // 講了第一句才算好
            }).WaitAsync(TimeSpan.FromSeconds(30));
            return said;
        }

        var slow = await Said(placed: true);
        Assert.Equal(["影像還在準備，好了才能貼到別的程式", "可以貼到別的程式了"], slow);
        var superseded = await Said(placed: false);
        Assert.Single(superseded); // 這中間又複製了別的：放上去的不是這份，不能說可以貼了

        var quick = new List<string>();
        await MainWindow.SayWhenPlacedAsync(Task.FromResult(true), quick.Add);
        Assert.Empty(quick);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 記憶體不夠畫不出來_貼上的是剪貼簿上原本的影像(bool flattened)
    {
        _ = ClipboardImage.CopyAsync(Copy(SKColors.Red));
        ClipboardImage.WaitUntilPlaced();

        // 寬到超過 Skia 的上限：一定配不到，又不必真的把記憶體吃光
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 200, SKColors.Blue));
        session.Compositor.StopRendering();
        DocumentCommands.ResizeCanvas(session, 600_000_000, 1);
        var snapshot = flattened ? CopySnapshot.OfDocument(session.Document) : CopySnapshot.OfActiveLayer(session)!;
        await Assert.ThrowsAnyAsync<Exception>(() => ClipboardImage.CopyAsync(snapshot));

        Assert.Null(ClipboardImage.Own()); // 不是 null 的話，貼上會一直拿到這份空的，只說「影像讀不出來」
        Assert.Equal(new SKSizeI(300, 200), ClipboardImage.Peek()?.Size);
    }

    [Fact]
    public async Task 系統收不下影像_本程式裡還是貼得出來_直到別的程式換掉()
    {
        _clipboard.Refused = CF_DIB;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ClipboardImage.CopyAsync(Copy(SKColors.Red)));
        using (var pasted = await Task.Run(() => ClipboardImage.Own()?.Share()))
            Assert.Equal(SKColors.Red, PixelOf(pasted)); // 剪貼簿是自己清空的，不能當成別的程式換掉

        _clipboard.TryOpen();
        _clipboard.Empty();
        _clipboard.Close();
        Assert.Null(ClipboardImage.Own());
    }

    [Fact]
    public void 只有別的程式放了新東西才算被換掉()
    {
        var ours = ClipboardImage.BuildOrigin(new SKPointI(10, 20), new SKSizeI(300, 200));
        var anotherProcess = ours.ToArray();
        anotherProcess[20] ^= 1;

        Assert.False(ClipboardImage.TakenOver(5, 5, null), "沒人動過；自己的還沒放上去，看不到記號是正常的");
        Assert.False(ClipboardImage.TakenOver(5, 9, ours), "自己補 PNG 也會讓序號變，記號還在就還是自己的");
        Assert.True(ClipboardImage.TakenOver(5, 9, null), "別的程式放了新東西，貼上一定要用它的");
        Assert.True(ClipboardImage.TakenOver(5, 9, anotherProcess), "另一個 MinePainter 放的不是我們留著的這份");
        Assert.True(ClipboardImage.TakenOver(5, 9, ours[..16]), "舊版放的沒有識別碼，不能當成自己的");
    }

    [Fact]
    public void 尺寸只看檔頭()
    {
        using var bitmap = new SKBitmap(300, 200);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        Assert.Equal(new SKSizeI(300, 200), ClipboardImage.HeaderSize(png.ToArray()[..24], null));

        var dib = new byte[12];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(640).CopyTo(dib, 4);
        BitConverter.GetBytes(-480).CopyTo(dib, 8); // 負的＝由上而下存，尺寸照算
        Assert.Equal(new SKSizeI(640, 480), ClipboardImage.HeaderSize(null, dib));

        Assert.Null(ClipboardImage.HeaderSize(null, null));
        Assert.Null(ClipboardImage.HeaderSize(new byte[8], null)); // 抄到半個檔頭
        Assert.Null(ClipboardImage.HeaderSize(null, new byte[12]));
    }

    [Fact]
    public void 來源座標只有尺寸對得上才能信()
    {
        var origin = ClipboardImage.BuildOrigin(new SKPointI(-10, 20), new SKSizeI(300, 200));

        Assert.Equal(new SKPointI(-10, 20), ClipboardImage.ReadOrigin(origin, new SKSizeI(300, 200)));
        Assert.Null(ClipboardImage.ReadOrigin(origin, new SKSizeI(300, 201)));
        Assert.Null(ClipboardImage.ReadOrigin(null, new SKSizeI(300, 200)));
    }

    [Fact]
    public async Task 留著的那份放掉之後_拿走的照樣能用()
    {
        using var session = new EditorSession(ImageCodec.CreateBlankDocument(300, 200, SKColors.Red));
        var copy = new ClipboardImage.OwnCopy(CopySnapshot.OfActiveLayer(session)!, 0);
        Assert.Equal(new SKSizeI(300, 200), copy.Size);
        using var taken = await Task.Run(copy.Share); // 還在畫就等它畫完
        Assert.NotNull(taken);

        copy.Release(); // 又複製了別的，或剪貼簿被別的程式換掉；真的放掉在背景做
        var deadline = Environment.TickCount64 + 5000;
        while (await Task.Run(copy.Share) is { } still)
        {
            still.Dispose();
            Assert.True(Environment.TickCount64 < deadline, "放掉之後像素還一直留著");
            await Task.Delay(5);
        }

        using var pixels = taken.PeekPixels();
        Assert.Equal(SKColors.Red, pixels.GetPixelColor(299, 199));
    }
}
