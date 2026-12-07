// Matching spans to business steps: a port of packages/schema/src/match.ts (like the Python, Go and Java
// SDKs), so a .NET service tags the same spans as a Node one.
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Flowhawk.Sdk;

/// <summary>What a step match looks at. Path is the request path without the query string.</summary>
public sealed record SpanFacts(string Service, string? Method = null, string? Path = null, string? SpanName = null, string? Queue = null, IReadOnlyDictionary<string, string>? Attributes = null);

/// <summary>The business flow and step a span belongs to.</summary>
public sealed record FlowStep(string Flow, string Step);

public static class Match
{
    sealed record Route(string? Method, Regex Re);

    static readonly ConcurrentDictionary<string, Route> Routes = new();

    // The characters JavaScript's /[.*+?^${}()|[\]\\]/g escapes.
    static readonly Regex JsSpecial = new(@"[.*+?^${}()|\[\]\\]", RegexOptions.Compiled);

    static Route Compile(string route) => Routes.GetOrAdd(route, r =>
    {
        var parts = r.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) parts = [""];
        var method = parts.Length > 1 ? parts[0].ToUpperInvariant() : null;
        var path = parts.Length > 1 ? parts[1] : parts[0];
        var pattern = string.Join("/", path.Split('/').Select(seg =>
            seg.StartsWith(':') ? "[^/]+" : seg == "*" ? ".*" : JsSpecial.Replace(seg, m => "\\" + m.Value)));
        // Anchored like JS ^...$ (\z: no match before a trailing newline).
        return new Route(method, new Regex("^(?:" + pattern + "/?)\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant));
    });

    internal static bool Matches(StepMatch m, SpanFacts f)
    {
        if (!string.IsNullOrEmpty(m.Service) && m.Service != f.Service) return false;
        if (!string.IsNullOrEmpty(m.Route))
        {
            if (string.IsNullOrEmpty(f.Path)) return false;
            var r = Compile(m.Route);
            if (r.Method is not null && f.Method?.ToUpperInvariant() != r.Method) return false;
            if (!r.Re.IsMatch(f.Path)) return false;
        }
        if (!string.IsNullOrEmpty(m.SpanName) && m.SpanName != f.SpanName) return false;
        if (!string.IsNullOrEmpty(m.Queue) && m.Queue != f.Queue) return false;
        if (m.Where is not null)
            foreach (var (k, v) in m.Where)
                if (!GlobMatch(v, f.Attributes is not null && f.Attributes.TryGetValue(k, out var a) ? a : null)) return false;
        return true;
    }

    static readonly ConcurrentDictionary<string, Regex> Globs = new();

    /// <summary>`*` is any characters (`"*"` alone: the attribute is set); everything else matches itself.</summary>
    internal static bool GlobMatch(string pattern, string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (!pattern.Contains('*')) return pattern == value;
        var re = Globs.GetOrAdd(pattern, p => new Regex("^(?:" + string.Join(".*", p.Split('*').Select(Regex.Escape)) + ")\\z", RegexOptions.Singleline | RegexOptions.CultureInvariant));
        return re.IsMatch(value);
    }

    /// <summary>A match with no route and no queue can start a step on a span inside a request.</summary>
    internal static bool InnerMatch(StepMatch m) => string.IsNullOrEmpty(m.Route) && string.IsNullOrEmpty(m.Queue);

    /// <summary>
    /// Which matches a span that inherits no flow may take: "all" for a server, a consumer or a root internal span;
    /// "inner" (span name and where only) for an internal span inside a request; "none" for client and producer spans.
    /// Same rule in every SDK and the collector (packages/schema/match-vectors.json).
    /// </summary>
    internal static string EntryMatch(string kind, bool hasParent) => kind switch
    {
        "server" or "consumer" => "all",
        "internal" => hasParent ? "inner" : "all",
        _ => "none",
    };

    /// <summary>The first step in the map whose rules match the span, in map order; null when none does.</summary>
    public static FlowStep? MatchStep(BusinessMap map, SpanFacts f) => MatchStep(map, f, false);

    /// <summary>With inner set, only span name and where matches count (a span inside a request).</summary>
    public static FlowStep? MatchStep(BusinessMap map, SpanFacts f, bool inner)
    {
        foreach (var flow in map.Flows)
            foreach (var step in flow.Steps)
                if (step.Match.Any(m => (!inner || InnerMatch(m)) && Matches(m, f))) return new FlowStep(flow.Id, step.Id);
        return null;
    }

    /// <summary>
    /// The step a span that inherits a flow moves on to: a server request or queue consumer whose own match is another
    /// step of the same flow; null otherwise. The caller's flow wins over a match in another flow; the inherited step
    /// stays where it is. Same rule in every SDK and the collector (packages/schema/match-vectors.json).
    /// </summary>
    internal static FlowStep? HandoffStep(BusinessMap map, FlowStep inherited, string kind, SpanFacts f)
    {
        if (kind != "server" && kind != "consumer") return null;
        var flow = map.Flows.FirstOrDefault(x => x.Id == inherited.Flow);
        var step = flow?.Steps.FirstOrDefault(s => s.Match.Any(m => Matches(m, f)));
        return step is not null && step.Id != inherited.Step ? new FlowStep(inherited.Flow, step.Id) : null;
    }

    /// <summary>Baggage key for the time a flow started (epoch milliseconds), set at its first entry and carried with the flow.</summary>
    public const string FlowStartKey = "business.flow.start";

    static readonly Regex StartDigits = new("^[0-9]{1,15}$", RegexOptions.CultureInvariant);

    /// <summary>The flow start a span carries on: whole epoch milliseconds, else null (missing, garbled or more than a minute ahead).</summary>
    internal static long? ParseFlowStart(string? value, long nowMs)
    {
        if (value is null || !StartDigits.IsMatch(value)) return null;
        var n = long.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        return n > 0 && n <= nowMs + 60_000 ? n : null;
    }

    /// <summary>End-to-end time of a step entry that continued a flow, never negative (clock skew).</summary>
    internal static double FlowElapsedMs(double startMs, double endMs) => Math.Max(0, endMs - startMs);

    /// <summary>
    /// stepFailed in packages/schema/src/match.ts: a run fails when its entry span is an error, or when one of its step's
    /// failWhen rules (all of a rule's attributes, matched like where) matches the attributes it ended with.
    /// </summary>
    public static bool StepFailed(BusinessMap map, FlowStep fs, IReadOnlyDictionary<string, string> attrs, bool error)
    {
        if (error) return true;
        foreach (var flow in map.Flows)
        {
            if (flow.Id != fs.Flow) continue;
            foreach (var step in flow.Steps)
            {
                if (step.Id != fs.Step || step.FailWhen is null) continue;
                foreach (var rule in step.FailWhen)
                    if (rule.Count > 0 && rule.All(kv => GlobMatch(kv.Value, attrs.TryGetValue(kv.Key, out var v) ? v : null))) return true;
            }
        }
        return false;
    }
}
