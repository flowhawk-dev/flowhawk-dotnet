using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenTelemetry.Context.Propagation;

namespace Flowhawk.Sdk;

/// <summary>
/// Continues traces started by Sentry's SDKs (the mobile SDKs, or a web app on @sentry/browser), which send
/// <c>sentry-trace: &lt;trace id&gt;-&lt;span id&gt;[-&lt;sampled&gt;]</c> instead of W3C traceparent. The trace ids are the
/// same 32-hex ids the server stores for Sentry events, so the phone's transaction and this service's spans join.
/// List it after TraceContextPropagator: a context already extracted (a traceparent sent too) wins, as .NET's
/// propagators do. The parent always counts as sampled: Flowhawk's sampling decides what is kept, not the app's
/// tracesSampleRate. It injects nothing (outgoing calls carry traceparent).
/// </summary>
public sealed class SentryTracePropagator : TextMapPropagator
{
    static readonly Regex SentryTrace = new("^([0-9a-f]{32})-([0-9a-f]{16})(?:-([01]))?$", RegexOptions.CultureInvariant);

    /// <summary>The trace and span id of a sentry-trace header, or null (pinned by packages/schema/sentry-trace-vectors.json).</summary>
    public static (string TraceId, string SpanId)? Parse(string? header)
    {
        var m = SentryTrace.Match((header ?? "").Trim().ToLowerInvariant());
        if (!m.Success || m.Groups[1].Value.Trim('0').Length == 0 || m.Groups[2].Value.Trim('0').Length == 0) return null;
        return (m.Groups[1].Value, m.Groups[2].Value);
    }

    public override ISet<string>? Fields => new HashSet<string>();

    public override void Inject<T>(PropagationContext context, T carrier, Action<T, string, string> setter) { }

    public override PropagationContext Extract<T>(PropagationContext context, T carrier, Func<T, string, IEnumerable<string>?> getter)
    {
        if (context.ActivityContext.TraceId != default || carrier is null) return context;
        var ids = Parse(getter(carrier, "sentry-trace")?.FirstOrDefault());
        if (ids is null) return context;
        var ac = new ActivityContext(
            ActivityTraceId.CreateFromString(ids.Value.TraceId.AsSpan()),
            ActivitySpanId.CreateFromString(ids.Value.SpanId.AsSpan()),
            ActivityTraceFlags.Recorded,
            isRemote: true);
        return new PropagationContext(ac, context.Baggage);
    }
}
