// Per-process tail decision. Spans are buffered per trace until the trace's local root (no parent, or a
// remote parent) ends; then the whole trace is kept or dropped by the flow's collection policy and
// forwarded to the export processor. Same rules as the Node, Python, Go and Java SDKs.
using System.Diagnostics;
using System.Globalization;
using OpenTelemetry;

namespace Flowhawk.Sdk;

/// <summary>The keep/drop decision for a trace (or one span of it). Reason: error, slow, sampled or ai.</summary>
public sealed record Decision(bool Keep, string? Reason = null, int SampleRate = 1);

// A composite with the export processor as its only child, so the SDK hands the export processor its
// provider (and so its resource) as usual; OnEnd forwards only the spans that are kept.
public sealed class TailSampler : CompositeProcessor<Activity>
{
    internal static readonly Decision Drop = new(false);

    /// <summary>Deterministic position of a trace id in [0, 1): every service decides the same for a trace.</summary>
    public static double TraceHash(string traceId) =>
        // The low 52 bits of the (random) trace id; exact in a double.
        ulong.Parse(traceId[^13..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / (double)(1UL << 52);

    /// <summary>Math.round: halves round up.</summary>
    internal static int JsRound(double x) => (int)Math.Floor(x + 0.5);

    /// <summary>The keep/drop decision for one trace. A null policy means no config yet: keep everything.</summary>
    public static Decision Decide(string traceId, IReadOnlyList<Activity> spans, Activity? root, Policy? p, double rate)
    {
        if (p is null) return new Decision(true, "sampled", 1);
        var errored = spans.Any(s => s.Status == ActivityStatusCode.Error);
        if (!p.Traces.Enabled) return errored ? new Decision(true, "error", 1) : Drop;
        if (errored && p.Traces.KeepErrors) return new Decision(true, "error", 1);
        if (root is not null && p.Traces.KeepSlowerThanMs is { } slow && root.Duration.TotalMilliseconds > slow) return new Decision(true, "slow", 1);
        if (rate > 0 && TraceHash(traceId) < rate) return new Decision(true, "sampled", Math.Max(1, JsRound(1 / rate)));
        return Drop;
    }

    /// <summary>Model calls (gen_ai spans) are small and carry the AI cost, so each one is kept, at weight 1, whatever the trace's decision.</summary>
    // Spans of an AI run: model calls, and an agent's tool calls and agent spans. They are small and carry the AI cost
    // and the steps of an agent run, so each one is kept, at weight 1, whatever the trace's decision (same rule in every SDK).
    internal static bool IsAiSpan(Activity s) =>
        s.GetTagItem("gen_ai.system") is string { Length: > 0 } || s.GetTagItem("gen_ai.provider.name") is string { Length: > 0 }
        || s.GetTagItem("gen_ai.tool.name") is string { Length: > 0 } || s.GetTagItem("ai.toolCall.name") is string { Length: > 0 }
        || s.GetTagItem("gen_ai.operation.name") is "execute_tool" or "invoke_agent" or "create_agent" or "invoke_workflow"
        || s.GetTagItem("traceloop.span.kind") is "tool" or "agent" or "workflow";

    internal static Decision SpanDecision(Activity s, Decision d) =>
        !IsAiSpan(s) ? d : new Decision(true, d.Keep ? d.Reason : "ai", 1);

    /// <summary>Applies a policy's attribute drop/redact (the default redaction without one) and the decision's tags to an ended span.</summary>
    internal static void Finalize(Activity s, Policy? p, Decision d)
    {
        var a = AttributesPolicy.Of(p);
        foreach (var k in a.Drop) if (s.GetTagItem(k) is not null) s.SetTag(k, null);
        foreach (var k in a.Redact) if (s.GetTagItem(k) is not null) s.SetTag(k, "[redacted]");
        s.SetTag("SampleRate", d.SampleRate.ToString(CultureInfo.InvariantCulture));
        // With no config yet nothing was decided: no keep reason, so a collector with the config applies its rules.
        s.SetTag("flowhawk.keep_reason", p is null ? null : d.Reason ?? "sampled");
    }

    static bool IsLocalRoot(Activity s) => s.ParentSpanId == default || s.HasRemoteParent;

    sealed class Pending
    {
        public readonly long FirstAt = Stopwatch.GetTimestamp();
        public readonly List<Activity> Spans = [];
    }

    sealed record Decided(Decision D, string? Flow, long At);

    sealed record Settled(List<Activity> Spans, Decision D, string? Flow);

    readonly Func<RemoteConfig?> config;
    readonly int maxTraces = 5000;
    readonly int maxSpans = 500;
    readonly TimeSpan maxAge = TimeSpan.FromSeconds(30);
    readonly Dictionary<ActivityTraceId, Pending> pending = [];
    readonly List<ActivityTraceId> order = [];
    // Decisions already taken, for spans that end after their root (kept briefly).
    readonly Dictionary<ActivityTraceId, Decided> decided = [];
    readonly Timer? sweeper;
    readonly object gate = new();

    /// <summary>Wraps the export processor. config defaults to the applied remote config.</summary>
    internal TailSampler(BaseProcessor<Activity> next, Func<RemoteConfig?>? config, bool sweep) : base([next])
    {
        this.config = config ?? (() => State.Config);
        if (sweep)
        {
            sweeper = new Timer(_ =>
            {
                try { Sweep(); }
                catch { /* never take the host app down */ }
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    public TailSampler(BaseProcessor<Activity> next) : this(next, null, true) { }

    public override void OnEnd(Activity span)
    {
        var outList = new List<Settled>();
        lock (gate)
        {
            var tid = span.TraceId;
            if (decided.TryGetValue(tid, out var late))
            {
                outList.Add(new Settled([span], late.D, late.Flow));
            }
            else
            {
                if (!pending.TryGetValue(tid, out var p))
                {
                    if (pending.Count >= maxTraces && order.Count > 0) outList.Add(Settle(order[0], null));
                    p = new Pending();
                    pending[tid] = p;
                    order.Add(tid);
                }
                p.Spans.Add(span);
                var root = IsLocalRoot(span);
                if (root || p.Spans.Count >= maxSpans) outList.Add(Settle(tid, root ? span : null));
            }
        }
        foreach (var x in outList) Emit(x);
    }

    /// <summary>Takes the decision for a buffered trace. Called holding the lock.</summary>
    Settled Settle(ActivityTraceId tid, Activity? root)
    {
        var p = pending[tid];
        pending.Remove(tid);
        order.Remove(tid);
        var cfg = config();
        var flow = root is not null
            ? root.GetTagItem(FlowTagger.FlowKey) as string
            : p.Spans.Select(s => s.GetTagItem(FlowTagger.FlowKey) as string).FirstOrDefault(f => !string.IsNullOrEmpty(f));
        var d = Decide(tid.ToHexString(), p.Spans, root, cfg?.PolicyFor(flow), cfg?.RateFor(flow, DateTimeOffset.UtcNow) ?? 1);
        if (decided.Count >= maxTraces * 4) decided.Remove(decided.Keys.First());
        decided[tid] = new Decided(d, flow, Stopwatch.GetTimestamp());
        return new Settled(p.Spans, d, flow);
    }

    void Emit(Settled x)
    {
        var policy = config()?.PolicyFor(x.Flow);
        foreach (var s in x.Spans)
        {
            var sd = SpanDecision(s, x.D);
            if (!sd.Keep)
            {
                Interlocked.Increment(ref State.Dropped);
                continue;
            }
            Interlocked.Increment(ref State.Kept);
            Finalize(s, policy, sd);
            base.OnEnd(s);
        }
    }

    internal void Sweep()
    {
        var outList = new List<Settled>();
        lock (gate)
        {
            foreach (var tid in order.ToList())
                if (Stopwatch.GetElapsedTime(pending[tid].FirstAt) > maxAge) outList.Add(Settle(tid, null));
            foreach (var (tid, d) in decided.ToList())
                if (Stopwatch.GetElapsedTime(d.At) > maxAge) decided.Remove(tid);
        }
        foreach (var x in outList) Emit(x);
    }

    /// <summary>Number of traces currently buffered (tests).</summary>
    internal int Buffered
    {
        get { lock (gate) return pending.Count; }
    }

    void SettleAll()
    {
        List<Settled> outList;
        lock (gate) outList = order.ToList().Select(t => Settle(t, null)).ToList();
        foreach (var x in outList) Emit(x);
    }

    protected override bool OnForceFlush(int timeoutMilliseconds)
    {
        SettleAll();
        return base.OnForceFlush(timeoutMilliseconds);
    }

    protected override bool OnShutdown(int timeoutMilliseconds)
    {
        sweeper?.Dispose();
        SettleAll();
        return base.OnShutdown(timeoutMilliseconds);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) sweeper?.Dispose();
        base.Dispose(disposing);
    }
}
