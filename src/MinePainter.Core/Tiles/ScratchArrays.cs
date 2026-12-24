using System.Numerics;
using System.Runtime.CompilerServices;

namespace MinePainter.Core.Tiles;

/// <summary>
/// 影像運算的大塊暫存，用完還回來給下一個人。拖效果的滑桿時一秒重畫幾十張預覽，一張要用上好幾塊、一塊好幾 MB，
/// 每次都新配的話，垃圾回收一秒要停住整個程式一、二十次，有時一停就是十幾毫秒。
/// 剛還的要抓著不放：只用弱參考的話，途中一次回收就把整套收走，重配又逼出下一次，停不下來。
/// 過幾秒沒有人再用就放手，之後跟一般的垃圾一樣。
/// </summary>
internal static class ScratchArrays
{
    /// <summary>比這小的（位元組）不進大物件堆，收起來很便宜，直接配。</summary>
    private const int Smallest = 85_000;

    /// <summary>
    /// 比這長的（幾個元素，一個最多 4 位元組）不抓著，只用弱參考記：那是整張大圖在算正式結果，
    /// 隔好幾秒才一次，一塊一百多 MB 留著太佔記憶體。
    /// </summary>
    private const int LongestHeld = 16 << 20;

    /// <summary>最多抓著幾塊：粗細兩種解析度的預覽各一套。</summary>
    private const int MostHeld = 16;

    private const int HoldMs = 10_000;

    /// <summary>還回來、借得到的。</summary>
    private static readonly List<WeakReference> Idle = [];

    /// <summary>最近還的幾塊，越後面越新；只是不讓垃圾回收收走，有沒有人在用不看這裡。</summary>
    private static readonly List<Array> Held = [];

    private static readonly Timer LetGo = new(_ => { lock (Idle) Held.Clear(); });

    /// <summary>這條執行緒在 <see cref="Reclaim"/> 裡借走、還沒還的。null＝不在裡面：借了不還，就是一個普通的陣列。</summary>
    [ThreadStatic]
    private static List<Array>? _borrowed;

    /// <summary>借一塊剛好這麼長的。內容是上一個人留下來的。</summary>
    public static T[] Rent<T>(int length) where T : unmanaged
    {
        if (IsSmall<T>(length)) return GC.AllocateUninitializedArray<T>(length);
        T[]? array = null;
        lock (Idle)
        {
            var at = Idle.FindLastIndex(idle =>
                idle.Target is Array one && one.Length == length && one.GetType() == typeof(T[]));
            if (at >= 0)
            {
                array = (T[]?)Idle[at].Target;
                Idle.RemoveAt(at);
            }
        }
        array ??= GC.AllocateUninitializedArray<T>(length);
        _borrowed?.Add(array);
        return array;
    }

    /// <summary>
    /// 借一塊至少這麼長的，給只用索引、不看 Length 的演算法。長度進位到八分之一個倍頻：
    /// 拖滑桿時每一步要的都差一點點，進位之後才撿得回上一步用過的那塊。
    /// </summary>
    public static T[] RentAtLeast<T>(int length) where T : unmanaged
    {
        var step = Math.Max(1, (1 << BitOperations.Log2((uint)length | 1)) / 8);
        return Rent<T>((length + step - 1) / step * step);
    }

    /// <summary>提早還：後面還要再借好幾塊的時候，記憶體才不會一路疊上去。還了就不能再碰。</summary>
    public static void Return<T>(T[] array) where T : unmanaged
    {
        if (IsSmall<T>(array.Length)) return;
        _borrowed?.Remove(array);
        Keep(array);
    }

    /// <summary>做一件事。它在這條執行緒上借的，做完（算壞、被叫停也一樣）全部還回來，所以它自己不必還。</summary>
    public static void Reclaim(Action work)
    {
        var outer = _borrowed;
        List<Array> mine = [];
        _borrowed = mine;
        try
        {
            work();
        }
        finally
        {
            _borrowed = outer;
            foreach (var array in mine) Keep(array);
        }
    }

    private static bool IsSmall<T>(int length) => (long)length * Unsafe.SizeOf<T>() < Smallest;

    private static void Keep(Array array)
    {
        lock (Idle)
        {
            Idle.RemoveAll(idle => !idle.IsAlive);
            Idle.Add(new WeakReference(array));
            if (array.Length > LongestHeld) return;
            Held.Remove(array);
            Held.Add(array);
            if (Held.Count > MostHeld) Held.RemoveAt(0);
        }
        LetGo.Change(HoldMs, Timeout.Infinite);
    }
}
