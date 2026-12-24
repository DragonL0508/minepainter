using System.Runtime.InteropServices;

namespace MinePainter.App.Platform;

/// <summary>
/// 系統剪貼簿（Win32；其他平台一律打不開）。不挑執行緒，但開與關要在同一條。
/// 碰得到剪貼簿的成員都能覆寫，只為了測試換成假的：那是使用者的東西，測試不能動。
/// </summary>
internal class SystemClipboard
{
    private const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>內容每變一次就往前走的號碼，不必打開就看得到。</summary>
    public virtual uint SequenceNumber => OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0;

    /// <summary>剪貼簿可能被別的程式短暫鎖住，重試幾次。</summary>
    public virtual bool TryOpen()
    {
        for (var i = 0; OperatingSystem.IsWindows() && i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    public virtual void Close() => CloseClipboard();

    public virtual bool Empty() => EmptyClipboard();

    /// <summary>交出一塊 <see cref="Allocate"/> 配的記憶體；成功之後擁有權在系統，失敗還是呼叫端的。</summary>
    public virtual bool Set(uint format, IntPtr memory) => SetClipboardData(format, memory) != IntPtr.Zero;

    /// <param name="limit">最多抄幾個位元組（只要檔頭的時候）。</param>
    public virtual byte[]? Get(uint format, int limit = int.MaxValue) =>
        format != 0 && IsClipboardFormatAvailable(format) ? Read(GetClipboardData(format), limit) : null;

    public static uint Register(string format) => OperatingSystem.IsWindows() ? RegisterClipboardFormatW(format) : 0;

    /// <summary>配一塊要交給剪貼簿的記憶體，內容由 <paramref name="write"/> 直接寫進去；配不到回 <see cref="IntPtr.Zero"/>。</summary>
    public static IntPtr Allocate(long size, Action<IntPtr> write)
    {
        var memory = OperatingSystem.IsWindows() && size <= int.MaxValue
            ? GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(ulong)size) : IntPtr.Zero;
        if (memory == IntPtr.Zero) return IntPtr.Zero;
        var pointer = GlobalLock(memory);
        if (pointer == IntPtr.Zero)
        {
            GlobalFree(memory);
            return IntPtr.Zero;
        }
        write(pointer);
        GlobalUnlock(memory);
        return memory;
    }

    public static void Free(IntPtr memory) => GlobalFree(memory);

    /// <summary>抄出一塊剪貼簿記憶體的內容。</summary>
    protected static byte[]? Read(IntPtr memory, int limit = int.MaxValue)
    {
        var pointer = memory == IntPtr.Zero ? IntPtr.Zero : GlobalLock(memory);
        if (pointer == IntPtr.Zero) return null;
        try
        {
            var size = (int)Math.Min((ulong)GlobalSize(memory), (ulong)limit);
            if (size <= 0) return null;
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, size);
            return bytes;
        }
        finally
        {
            GlobalUnlock(memory);
        }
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
