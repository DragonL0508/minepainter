using System.Collections.Concurrent;
using MinePainter.Core.Compositing;
using Xunit;

namespace MinePainter.Core.Tests;

public class BackgroundCoresTests
{
    /// <summary>兩份工作同時做、每一份裡面又再分一次：不會互相等到卡死，動用的執行緒也不超過說好的幾條加上叫的人。</summary>
    [Fact]
    public void 同時做兩份又層層分下去_做得完_執行緒不會愈開愈多()
    {
        var threads = new ConcurrentDictionary<int, bool>();
        var done = 0;
        void Work() => Parallel.For(0, 100, BackgroundCores.Options(), _ =>
            Parallel.For(0, 50, BackgroundCores.Options(), _ =>
            {
                threads[Environment.CurrentManagedThreadId] = true;
                Thread.SpinWait(5000);
                Interlocked.Increment(ref done);
            }));

        Parallel.Invoke(Work, Work);

        Assert.Equal(2 * 100 * 50, done);
        Assert.InRange(threads.Count, 1, Math.Max(1, Environment.ProcessorCount - 2) + 2);
    }

    [Fact]
    public void 取消與例外照樣傳回給叫的人()
    {
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => Parallel.For(0, 1000, BackgroundCores.Options(cancel.Token), _ => cancel.Cancel()));
        Assert.Throws<AggregateException>(() => Parallel.For(0, 1000, BackgroundCores.Options(), _ => throw new InvalidOperationException()));
    }
}
