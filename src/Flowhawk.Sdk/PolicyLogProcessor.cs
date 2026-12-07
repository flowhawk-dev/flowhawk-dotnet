// Wraps the log export processor: drops records below the flow's log level, adds business.flow and
// business.step, and applies the policy's attribute drop/redact, for everything written through ILogger.
// A composite with the export processor as its only child, so the export processor gets its provider.
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Flowhawk.Sdk;

internal sealed class PolicyLogProcessor(BaseProcessor<LogRecord> next) : CompositeProcessor<LogRecord>([next])
{
    static readonly Dictionary<string, int> Rank = new() { ["debug"] = 0, ["info"] = 1, ["warn"] = 2, ["error"] = 3 };

    internal static int RankOf(LogLevel l) => l switch
    {
        LogLevel.Trace or LogLevel.Debug => 0,
        LogLevel.Information or LogLevel.None => 1,
        LogLevel.Warning => 2,
        _ => 3,
    };

    // No config yet: everything goes out (still with the default redaction).
    internal static bool Allowed(LogLevel l, Policy? p) => p is null || (p.Logs.Enabled && RankOf(l) >= Rank[p.Logs.Level]);

    public override void OnEnd(LogRecord r)
    {
        try
        {
            var fs = r.SpanId != default ? FlowTagger.FlowOfSpanId(r.SpanId) : null;
            if (fs is null && System.Diagnostics.Activity.Current is { } cur && cur.SpanId == r.SpanId) fs = FlowTagger.FlowOf(cur);
            var p = State.PolicyFor(fs?.Flow);
            if (!Allowed(r.LogLevel, p)) return;
            var rules = AttributesPolicy.Of(p); // the default redaction when there is no policy
            if (fs is not null || r.Attributes?.Any(kv => rules.Drop.Contains(kv.Key) || rules.Redact.Contains(kv.Key)) == true)
            {
                var attrs = new List<KeyValuePair<string, object?>>();
                foreach (var kv in r.Attributes ?? [])
                {
                    if (rules.Drop.Contains(kv.Key)) continue;
                    attrs.Add(rules.Redact.Contains(kv.Key) ? new(kv.Key, "[redacted]") : kv);
                }
                if (fs is not null)
                {
                    attrs.Add(new(FlowTagger.FlowKey, fs.Flow));
                    attrs.Add(new(FlowTagger.StepKey, fs.Step));
                }
                r.Attributes = attrs;
            }
        }
        catch
        {
            // never lose a log to a bug here
        }
        base.OnEnd(r);
    }
}
