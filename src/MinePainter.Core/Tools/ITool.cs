using SkiaSharp;

namespace MinePainter.Core.Tools;

[Flags]
public enum ToolModifiers
{
    None = 0,
    Shift = 1,
    Ctrl = 2,
    Alt = 4,
}

/// <summary>
/// UI 框架無關的 pointer 事件（座標已轉為 doc 空間）。
/// ClickCount 為此次按下的連擊數（1 = 單擊、2 = 雙擊），move/up 沿用該次按下的值。
/// ViewScale 為當時的檢視倍率（view px / doc px），讓筆刷知道「一個螢幕像素」等於幾個文件像素。
/// </summary>
public readonly record struct ToolPointerEvent(
    SKPoint DocPosition,
    float Pressure,
    ToolModifiers Modifiers = ToolModifiers.None,
    int ClickCount = 1,
    float ViewScale = 1f);

/// <summary>工具進行中的幾何預覽（doc 座標折線；immutable，render thread 直接讀）。</summary>
/// <summary>
/// 工具幾何預覽：Element 非 null 時用元素本身的渲染畫（形狀工具的所見即所得預覽），
/// 否則畫 Points 折線（選取框／套索軌跡）。
/// </summary>
public sealed record OverlayPreview(IReadOnlyList<SKPoint> Points, bool Closed, Vectors.VectorElement? Element = null);

/// <summary>
/// 工具：接收 doc 空間的 pointer 事件流，透過 EditorSession 改動文件。
/// 實作不持 UI 依賴，可 headless 測試。
/// </summary>
public interface ITool
{
    string Name { get; }

    void OnPointerDown(ToolPointerEvent e, EditorSession session);
    void OnPointerMove(ToolPointerEvent e, EditorSession session);

    /// <summary>
    /// 一次收到攢在一起的移動（系統合併的中間點、介面卡住時積下來的），由舊到新，至少一個。
    /// 大部分工具只看游標現在在哪：框選重播 16 個中間點，就是把整塊遮罩重做 16 遍、只有最後一遍看得到。
    /// 畫軌跡的工具（筆刷類、套索）才要覆寫，把每一點都吃進去。
    /// </summary>
    void OnPointerMoves(ReadOnlySpan<ToolPointerEvent> points, EditorSession session) =>
        OnPointerMove(points[^1], session);

    void OnPointerUp(ToolPointerEvent e, EditorSession session);
}

/// <summary>
/// 畫筆型工具：游標畫成筆刷實際大小的圈，而不是一個固定的十字。
/// 落筆前就看得到會蓋到哪裡，是這類工具唯一能預期下筆結果的方式。
/// </summary>
public interface IBrushCursorTool
{
    /// <summary>筆刷半徑（doc px）。</summary>
    float CursorRadius { get; }
}
