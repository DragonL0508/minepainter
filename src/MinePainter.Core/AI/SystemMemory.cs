using System.Runtime.InteropServices;

namespace MinePainter.Core.AI;

/// <summary>
/// 系統記憶體查詢（GlobalMemoryStatusEx）。history 的記憶體上限依總量決定。
/// 非 Windows 一律回報 0（不知道）。
/// </summary>
public static class SystemMemory
{
    /// <summary>實體記憶體總量；查不到回 0。</summary>
    public static ulong TotalPhysicalBytes => Query()?.TotalPhys ?? 0;

    /// <summary>
    /// 一口氣要這麼多還撐得住：現在空著的實體記憶體；空的不多時放寬到總量的 1/4（系統會請閒置的程式讓位）。
    /// 再多就是整台電腦一起變慢。查不到回 <see cref="long.MaxValue"/>。
    /// </summary>
    public static long SafeRequestBytes =>
        Query() is { } status ? (long)Math.Max(status.AvailPhys, status.TotalPhys / 4) : long.MaxValue;

    private static MemoryStatusEx? Query()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? status : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
}
