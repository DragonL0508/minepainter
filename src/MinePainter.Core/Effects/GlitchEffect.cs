using static MinePainter.Core.Effects.EffectMath;

namespace MinePainter.Core.Effects;

/// <summary>
/// 故障（glitch）：訊號壞掉的樣子 —— 橫向切片錯位、色版分離、區塊錯位、掃描線、雜訊，
/// 全部吃同一個種子，不要的那一項拉到 0 就沒有。
///
/// 圖樣以「內容原點」定位（同 Minecraft 附魔效果，見 <see cref="EffectContext.ContentOrigin"/>）：
/// 用圖層座標當雜湊鍵的話，快速模式輸出的切片會跟代理畫布上調好的不是同一批。
/// 原點要掃完整來源，所以來源是整層；切片會被推到內容之外，另外回報 <see cref="OutputMargin"/>。
/// </summary>
public sealed record GlitchEffect : IEffect
{
    public float Shift { get; init; } = 30f;       // 0..300 切片最遠推多遠
    public float SliceHeight { get; init; } = 20f; // 2..200 切片平均高度
    public int Density { get; init; } = 40;        // 0..100 被推走的切片比例
    public float Split { get; init; } = 6f;        // 0..100 紅／藍色版各往兩邊拉開多遠
    public int Blocks { get; init; } = 5;          // 0..100 錯位的區塊比例
    public int Scanlines { get; init; } = 25;      // 0..100 掃描線壓暗多少
    public float ScanSize { get; init; } = 2f;     // 1..20 掃描線粗細
    public int Noise { get; init; } = 10;          // 0..100
    public int Edge { get; init; } = 3;            // EdgeSampling.Options，預設透明
    public int Seed { get; init; }

    public string Name => "故障";
    public string Category => "風格化";
    public int SourceMargin => EffectContext.WholeLayer;

    /// <summary>切片位移＋色版分離＋區塊錯位（橫向最多兩個切片高）加起來能把內容推多遠。</summary>
    public int OutputMargin =>
        (int)MathF.Ceiling(Math.Max(0f, Shift) + Math.Max(0f, Split) + (Blocks > 0 ? 2f * Math.Max(1f, SliceHeight) : 0f)) + 1;

    /// <summary>
    /// 邊界選「透明」時推出去的地方就是空的，跟範圍無關；夾住／反射／環繞要有邊可以對 ——
    /// 那個邊是畫布（滿版相片切片推走後不留洞），所以以畫布為範圍整層重算。
    /// </summary>
    public bool IsPositionIndependent => Edge == 3;

    private static readonly ParamDef[] Params =
    [
        new SliderParam("shift", "切片位移", 0, 300, o => ((GlitchEffect)o).Shift,
            (o, v) => ((GlitchEffect)o) with { Shift = (float)v }, "px") { Geometric = true },
        new SliderParam("slice", "切片高度", 2, 200, o => ((GlitchEffect)o).SliceHeight,
            (o, v) => ((GlitchEffect)o) with { SliceHeight = (float)v }, "px") { Geometric = true },
        new SliderParam("density", "切片比例", 0, 100, o => ((GlitchEffect)o).Density,
            (o, v) => ((GlitchEffect)o) with { Density = (int)v }, "%"),
        new SliderParam("split", "色版分離", 0, 100, o => ((GlitchEffect)o).Split,
            (o, v) => ((GlitchEffect)o) with { Split = (float)v }, "px") { Geometric = true },
        new SliderParam("blocks", "區塊錯位", 0, 100, o => ((GlitchEffect)o).Blocks,
            (o, v) => ((GlitchEffect)o) with { Blocks = (int)v }, "%"),
        new SliderParam("scanlines", "掃描線", 0, 100, o => ((GlitchEffect)o).Scanlines,
            (o, v) => ((GlitchEffect)o) with { Scanlines = (int)v }, "%"),
        new SliderParam("scanSize", "掃描線粗細", 1, 20, o => ((GlitchEffect)o).ScanSize,
            (o, v) => ((GlitchEffect)o) with { ScanSize = (float)v }, "px") { Geometric = true },
        new SliderParam("noise", "雜訊", 0, 100, o => ((GlitchEffect)o).Noise,
            (o, v) => ((GlitchEffect)o) with { Noise = (int)v }, "%"),
        new ChoiceParam("edge", "邊界", EdgeSampling.Options, o => ((GlitchEffect)o).Edge,
            (o, v) => ((GlitchEffect)o) with { Edge = v }),
        new SliderParam("seed", "種子", 0, 255, o => ((GlitchEffect)o).Seed,
            (o, v) => ((GlitchEffect)o) with { Seed = (int)v }) { IsSeed = true },
    ];
    public IReadOnlyList<ParamDef> Parameters => Params;

    public void Render(EffectContext ctx)
    {
        // 幾何縮放可把像素長度縮到滑桿下限以下，這裡只擋零與負值，不夾回滑桿範圍。
        var sliceH = Math.Max(ctx.Scale, SliceHeight);
        var scanSize = Math.Max(ctx.Scale, ScanSize);
        var shift = Math.Max(0f, Shift);
        var split = (int)MathF.Round(Math.Max(0f, Split));
        var density = Density / 100f;
        var blocks = Blocks / 100f;
        var scanKeep = 1f - Math.Clamp(Scanlines, 0, 100) / 100f;
        var noiseAmp = Math.Clamp(Noise, 0, 100) / 200f * ctx.Scale; // 100% ＝ ±一半亮度；縮小了算時一格是好幾顆的平均
        var rows = (int)MathF.Round(1f / ctx.Scale); // 這裡的一列抵正式的幾列
        var seed = (uint)Seed * 0x9E3779B1u + 1u;
        var origin = ctx.ContentOrigin();
        var ox = ctx.Region.Left - origin.X;
        var oy = ctx.Region.Top - origin.Y;
        var w = ctx.Width;
        var h = ctx.Height;
        var edge = Edge;

        uint Sample(int x, int y)
        {
            if (edge == 3) return ctx.SrcOrTransparent(x, y);
            var fx = x + 0.5f;
            var fy = y + 0.5f;
            EdgeSampling.Map(ref fx, ref fy, w, h, edge);
            return ctx.SrcAt((int)fx, (int)fy);
        }

        ctx.ForRows(y =>
        {
            float cy = y + oy;
            // 每 2H 高的格子裡再切一刀，切片才有高有矮 —— 等高的切片看起來像百葉窗，不像故障。
            var cell = (int)MathF.Floor(cy / (sliceH * 2f));
            var cut = 0.25f + (Hash(cell, 0, seed) & 0xFFFF) / 65536f * 0.5f;
            var hs = Hash(cell, cy - cell * sliceH * 2f < cut * sliceH * 2f ? 1 : 2, seed);
            var dx = (hs & 0xFFFF) / 65536f < density ? (int)MathF.Round(((hs >> 16) / 32768f - 1f) * shift) : 0;
            // 縮小了算時掃描線可能比一列還細：照蓋到的比例壓暗，隨便挑一條來代表會變成粗粗的假條紋
            var dark = 0;
            for (var i = 0; i < rows; i++) dark += (int)MathF.Floor((cy + i * ctx.Scale) / scanSize) & 1;
            var gain = (rows - dark + dark * scanKeep) / rows;

            for (var x = 0; x < w; x++)
            {
                var sx = x - dx;
                var sy = y;
                if (blocks > 0f)
                {
                    // 區塊：6H×2H 的格子，中了就整塊從旁邊搬一份過來（橫向 ±2H、直向 ±H）
                    var hb = Hash((int)MathF.Floor((x + ox) / (sliceH * 6f)), cell, seed ^ 0xB10C5u);
                    if ((hb & 0xFFFF) / 65536f < blocks)
                    {
                        sx -= (int)MathF.Round((((hb >> 16) & 0xFF) / 127.5f - 1f) * sliceH * 2f);
                        sy -= (int)MathF.Round(((hb >> 24) / 127.5f - 1f) * sliceH);
                    }
                }

                var pg = Sample(sx, sy);
                int b = B(pg), g = G(pg), r = R(pg), a = A(pg);
                if (split > 0)
                {
                    // premul 下各色版直接拿各自那一份；alpha 取最大，色邊才會露在物件外面、
                    // 每個色版也一定不超過 alpha。
                    var pr = Sample(sx - split, sy);
                    var pb = Sample(sx + split, sy);
                    r = R(pr);
                    b = B(pb);
                    a = Math.Max(a, Math.Max(A(pr), A(pb)));
                }

                if (a != 0 && (gain < 1f || noiseAmp > 0f))
                {
                    var add = noiseAmp > 0f
                        ? ((Hash(x + ox, y + oy, seed + 7u) & 0xFF) / 127.5f - 1f) * noiseAmp * a
                        : 0f;
                    b = Math.Clamp((int)((b + add) * gain), 0, a);
                    g = Math.Clamp((int)((g + add) * gain), 0, a);
                    r = Math.Clamp((int)((r + add) * gain), 0, a);
                }
                ctx.Dst[y * w + x] = (uint)(b | (g << 8) | (r << 16) | (a << 24));
            }
        });
    }
}
