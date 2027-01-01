using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using MinePainter.Core.IO;

namespace MinePainter.Core.AI;

/// <summary>
/// 本機 AI 模型的共用部分：第一次用才下載、在顯示卡上跑（不行就改 CPU）、閒置就放掉。
/// 各功能自己的前後處理在 <see cref="SubjectModel"/>（去背）與 <see cref="RestoreModel"/>（修復畫質）。
/// </summary>
/// <param name="url">要釘住 commit：上游換檔也不會讓雜湊對不上。</param>
public sealed class LocalModel(string fileName, long sizeBytes, string url, string sha256)
{
    /// <summary>閒置這麼久就放掉模型：留著下一張只要半秒，但會佔住約 2 GB 記憶體。</summary>
    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 推論一次只跑一個：同一個 session 被多執行緒同時 Run 曾在原生層 AccessViolation。
    /// 所有模型共用一把，而且只留一個在記憶體裡 —— 8 GB 的顯示卡放不下兩個。
    /// </summary>
    private static readonly object Gate = new();
    private static readonly Timer UnloadTimer = new(_ => { lock (Gate) Unload(); });
    private static InferenceSession? _session;
    private static LocalModel? _loaded;

    /// <summary>下載大小（位元組）。</summary>
    public long SizeBytes => sizeBytes;

    /// <summary>模型檔的位置（解除安裝時要一起刪）。</summary>
    public string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MinePainter", "models", fileName);

    /// <summary>模型已經下載好。</summary>
    public bool IsInstalled => new FileInfo(FilePath) is { Exists: true } file && file.Length == sizeBytes;

    /// <summary>這次執行期間顯示卡跑不動，改用 CPU 了。</summary>
    internal bool OnCpu { get; private set; }

    /// <summary>下載模型（會擋住執行緒，請在背景跑）；進度 0..1。失敗或取消不留半截檔案。</summary>
    public void Install(IProgress<double>? progress, CancellationToken ct)
    {
        using var http = new HttpClient();
        Download(http, url, FilePath, sizeBytes, sha256, progress, ct);
    }

    internal static void Download(HttpClient http, string url, string path, long size, string sha256,
        IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var response = http.Send(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var abort = ct.Register(response.Dispose); // 同步 Read 不吃 ct，網路卡住時靠它中斷
            AtomicFile.Write(path, file =>
            {
                using var body = response.Content.ReadAsStream(ct);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 17];
                long done = 0;
                for (int read; (read = body.Read(buffer)) > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    file.Write(buffer, 0, read);
                    hash.AppendData(buffer, 0, read);
                    done += read;
                    progress?.Report(Math.Min(1, done / (double)size));
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("下載的模型不完整");
            });
        }
        catch (Exception e) when (ct.IsCancellationRequested && e is not OperationCanceledException)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>佔住模型做一件事（裡面才能 <see cref="Infer"/>）；顯示卡中途失敗就換 CPU 從頭再做一次。</summary>
    internal T Use<T>(Func<T> work, CancellationToken ct)
    {
        lock (Gate)
        {
            UnloadTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (_loaded != this) Unload();
            _loaded = this;
            try
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return work();
                }
                catch (OnnxRuntimeException) when (!OnCpu && !ct.IsCancellationRequested)
                {
                    // 顯示卡不支援、顯存不夠、驅動重置：這次執行期間都改用 CPU（慢，但一定跑得動）
                    Unload();
                    OnCpu = true;
                    return work();
                }
            }
            catch (OnnxRuntimeException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            finally
            {
                UnloadTimer.Change(IdleUnload, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>跑一次模型（一個輸入、一個輸出）。只能在 <see cref="Use"/> 裡呼叫。</summary>
    internal float[] Infer(float[] input, long[] shape, CancellationToken ct)
    {
        _session ??= CreateSession();
        using var run = new RunOptions();
        using var stop = ct.Register(() => run.Terminate = true);
        using var tensor = OrtValue.CreateTensorValueFromMemory(input, shape);
        using var results = _session.Run(run,
            new Dictionary<string, OrtValue> { [_session.InputNames[0]] = tensor }, [_session.OutputNames[0]]);
        return results[0].GetTensorDataAsSpan<float>().ToArray();
    }

    private static void Unload()
    {
        _session?.Dispose();
        _session = null;
    }

    private InferenceSession CreateSession()
    {
        using var options = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL };
        if (OnCpu)
        {
            // 記憶體池關掉：慢兩成，去背的峰值從 4.3 GB 降到 2.5 GB
            options.EnableCpuMemArena = false;
            options.EnableMemoryPattern = false;
        }
        else
        {
            // 雙顯卡筆電的裝置 0 多半是內顯，要指名高效能那張
            options.AppendExecutionProvider("DML", new Dictionary<string, string>
            {
                ["performance_preference"] = "high_performance",
                ["device_filter"] = "gpu",
            });
        }
        return new InferenceSession(FilePath, options);
    }
}
