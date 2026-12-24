using Avalonia.Controls;

namespace MinePainter.App.Views;

internal enum UnsavedChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>
/// 關主視窗：沒存的文件一份一份問完才真的關。
///
/// 問的時候外面還在動（別的程式送檔案過來、復原還沒掛完、背景存檔、浮動面板照樣點得到），
/// 少問一份，那份就連同它的自動備份一起沒了。所以：拿到開檔的鎖才開始問，關掉之前不還；
/// 每等一次、每答一份就重新看還有誰沒存；「問過了」只在呼叫 Close() 的那一下算數，沒關成就重新問。
/// </summary>
/// <param name="openGate">開檔一次一個的鎖，啟動時復原備份也全程拿著它。</param>
/// <param name="busy">背景作業或存檔還沒做完。</param>
/// <param name="unsaved">此刻有未儲存變更的文件。</param>
/// <param name="ask">問一份要不要存，要存就存好；沒存成要回 <see cref="UnsavedChoice.Cancel"/>。</param>
/// <param name="backup">最近一次的自動備份，可能還在寫。</param>
/// <param name="notClosed">取消了，或被不肯關的子視窗擋了下來。</param>
internal sealed class ClosingFlow<T>(Window window, SemaphoreSlim openGate, Func<bool> busy,
    Func<IEnumerable<T>> unsaved, Func<T, Task<UnsavedChoice>> ask, Func<Task> backup, Action notClosed) where T : class
{
    private bool _confirmed;

    /// <summary>按了關閉，正在等或正在問。</summary>
    public bool Asking { get; private set; }

    /// <summary>接在視窗的 Closing 上。</summary>
    public async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_confirmed) return;
        // 沒有要問的、也沒有東西在寫就直接放行：Windows 關機時不能無故擋著
        if (!Asking && !busy() && backup().IsCompleted && !unsaved().Any()) return;

        e.Cancel = true;
        if (Asking) return;
        Asking = true;
        await openGate.WaitAsync(); // 開到一半的檔、復原到一半的文件先掛好，才問得到；之後送來的排在後面
        try
        {
            var discarded = new HashSet<T>();
            while (true)
            {
                if (busy())
                {
                    await Task.Delay(50); // 存到一半：等它寫完，剛存好的就不必問
                }
                else if (unsaved().FirstOrDefault(d => !discarded.Contains(d)) is { } next)
                {
                    var choice = await ask(next);
                    if (choice == UnsavedChoice.Cancel) return;
                    if (choice == UnsavedChoice.Discard) discarded.Add(next); // 存過的不記：存的途中又改了就再問
                }
                else if (!backup().IsCompleted)
                {
                    await backup(); // 關閉後才寫完的備份，下次啟動會被當成當機復原
                }
                else
                {
                    break; // 從這裡到 Close() 沒有 await，不會又冒出一份沒問過的
                }
            }
            _confirmed = true;
            window.Close();
        }
        finally
        {
            _confirmed = false;
            if (window.IsVisible)
            {
                Asking = false;
                openGate.Release();
                notClosed();
            }
        }
    }
}
