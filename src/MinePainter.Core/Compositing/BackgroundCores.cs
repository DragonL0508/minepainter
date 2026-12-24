using System.Collections.Concurrent;

namespace MinePainter.Core.Compositing;

/// <summary>
/// 沒有握著文件鎖、把像素分給多個核心搬或算的工作（效果、去背、落地、存檔）都用這份設定。
///
/// 為什麼不用 ThreadPool：兩份效果同時算就是兩倍於核心數的執行緒，介面、上屏、握著文件鎖的人都得跟它們
/// 輪流分時間片，操作就一頓一頓的。這裡整個行程共用固定幾條，不管同時算幾份，都留得出核心給畫面。
/// 為什麼不是 <see cref="CompositeWorkers"/>：那些留給握著鎖、等不得的人；這裡可能要排在別的工作後面。
/// </summary>
internal sealed class BackgroundCores : TaskScheduler
{
    private static readonly int ThreadCount = Math.Max(1, Environment.ProcessorCount - 2);
    private static readonly BackgroundCores Shared = new();

    private readonly BlockingCollection<Task> _tasks = [];

    private BackgroundCores()
    {
        for (var i = 0; i < ThreadCount; i++)
            new Thread(Loop) { Name = $"MinePainter.Background.{i}", IsBackground = true }.Start();
    }

    /// <param name="cores">最多用幾個核心；省略＝能用的都用。</param>
    public static ParallelOptions Options(CancellationToken cancel = default, int cores = -1) =>
        new() { CancellationToken = cancel, TaskScheduler = Shared, MaxDegreeOfParallelism = cores };

    /// <summary>叫它做事的那條執行緒自己也是一份人力。</summary>
    public override int MaximumConcurrencyLevel => ThreadCount + 1;

    private void Loop()
    {
        foreach (var task in _tasks.GetConsumingEnumerable()) TryExecuteTask(task);
    }

    protected override void QueueTask(Task task) => _tasks.Add(task);

    /// <summary>叫的人馬上自己動手，不必等別的工作讓出執行緒；巢狀的平行迴圈也才不會大家互相等。</summary>
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => _tasks;
}
