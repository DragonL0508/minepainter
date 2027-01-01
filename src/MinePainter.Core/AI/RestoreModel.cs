namespace MinePainter.Core.AI;

/// <summary>
/// AI 修復畫質的本機模型：Real-ESRGAN x4plus（BSD-3-Clause，SceneWorks 轉的 ONNX）。
///
/// 2027-01-01 用同一組「縮小＋JPEG 壓過」的照片比過六個。分勝負的是已經被放大、糊掉的圖（使用者最常遇到的）：
/// 只有它真的變清楚，general-x4v3、RealPLKSR、Nomos ESRGAN 幾乎沒動；DAT2 一張 1152×768 要 42 秒（它 8 秒）。
/// 半精度版反而比較慢。
/// </summary>
public static class RestoreModel
{
    public static LocalModel Local { get; } = new("realesrgan-x4plus.onnx", 67_051_616,
        "https://huggingface.co/SceneWorks/real-esrgan-onnx/resolve/09f741bac80a246b407da3ee902bf5f3291b602f/real_esrgan_x4.onnx",
        "5c586662929cbc686c1a5c38d9c060dbdb4ea5863a1f7672b8c0761e6b89c033");

    /// <summary>一小塊的邊長。模型吃任意大小，但固定一種才不用每塊重新編譯，顯存也固定。</summary>
    internal const int Side = 256;

    /// <summary>模型固定放大四倍。</summary>
    internal const int Scale = 4;

    /// <summary>Side×Side 的平面 RGB（0..1）→ 四倍邊長的平面 RGB。</summary>
    public static float[] Upscale(float[] tile, CancellationToken ct) =>
        Local.Use(() => Local.Infer(tile, [1, 3, Side, Side], ct), ct);
}
