using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace Flowhawk.Sdk;

/// <summary>
/// W3C baggage propagator that also writes business.flow/business.step for the current span, so the next
/// service inherits the flow. Use it instead of (not next to) the plain BaggagePropagator.
/// </summary>
public sealed class BusinessBaggagePropagator : TextMapPropagator
{
    readonly BaggagePropagator inner = new();

    public override ISet<string>? Fields => inner.Fields;

    public override void Inject<T>(PropagationContext context, T carrier, Action<T, string, string> setter)
    {
        var fs = FlowTagger.FlowOfSpanId(context.ActivityContext.SpanId);
        if (fs is null && Activity.Current is { } cur && cur.SpanId == context.ActivityContext.SpanId) fs = FlowTagger.FlowOf(cur);
        if (fs is not null)
        {
            var b = context.Baggage.SetBaggage(FlowTagger.FlowKey, fs.Flow).SetBaggage(FlowTagger.StepKey, fs.Step);
            var start = FlowTagger.StartOf(context.ActivityContext.SpanId).Start;
            b = start > 0
                ? b.SetBaggage(Match.FlowStartKey, Math.Round(start).ToString("F0", System.Globalization.CultureInfo.InvariantCulture))
                : b.RemoveBaggage(Match.FlowStartKey);
            context = new PropagationContext(context.ActivityContext, b);
        }
        inner.Inject(context, carrier, setter);
    }

    public override PropagationContext Extract<T>(PropagationContext context, T carrier, Func<T, string, IEnumerable<string>?> getter) =>
        inner.Extract(context, carrier, getter);
}
