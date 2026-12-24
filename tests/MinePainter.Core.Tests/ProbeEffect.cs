using MinePainter.Core.Effects;

namespace MinePainter.Core.Tests;

/// <summary>測試用的效果：輪到它算的時候，跑一段測試自己的程式。</summary>
internal sealed record ProbeEffect(
    Action<EffectContext> Body, int SourceMargin = 0, bool IsPositionIndependent = true) : IEffect
{
    public string Name => "探針";
    public string Category => "測試";
    public IReadOnlyList<ParamDef> Parameters => [];
    public void Render(EffectContext ctx) => Body(ctx);
}
