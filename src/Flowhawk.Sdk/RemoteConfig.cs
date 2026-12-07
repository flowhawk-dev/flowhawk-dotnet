// The remote config the control plane serves on /v1/opamp: SdkRemoteConfig in packages/schema/src/api.ts,
// validated with the same rules and defaults as the zod schemas in packages/schema/src/config.ts (and the
// Python SDK's config.py).
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flowhawk.Sdk;

/// <summary>Where: span attributes that must all match; `*` is any characters.</summary>
public sealed record StepMatch(string? Service, string? Route, string? SpanName, string? Queue, IReadOnlyDictionary<string, string>? Where = null);

/// <summary>FailWhen: rules on an entry span's attributes that fail the run without an error status (Match.StepFailed).</summary>
public sealed record Step(string Id, string Name, IReadOnlyList<StepMatch> Match, IReadOnlyList<IReadOnlyDictionary<string, string>>? FailWhen = null);

public sealed record Flow(string Id, string Name, string Criticality, IReadOnlyList<Step> Steps);

public sealed record BusinessMap(IReadOnlyList<Flow> Flows);

public sealed record TracesPolicy(bool Enabled, double SampleRate, bool KeepErrors, double? KeepSlowerThanMs);

public sealed record LogsPolicy(bool Enabled, string Level);

public sealed record MetricsPolicy(bool Enabled, bool Custom);

public sealed record AttributesPolicy(IReadOnlyList<string> Drop, IReadOnlyList<string> Redact)
{
    /// <summary>The attributes redacted by default (DEFAULT_REDACT_ATTRIBUTES in packages/schema/src/index.ts). They apply
    /// when no policy is loaded (before the first config, or after the control plane has been unreachable), so redaction
    /// fails closed.</summary>
    public static readonly IReadOnlyList<string> DefaultRedact = ["user.email", "card.number", "http.request.header.authorization", "http.request.header.cookie", "http.response.header.set-cookie", "http.request.header.x-api-key"];

    static readonly AttributesPolicy NoPolicy = new([], DefaultRedact);

    /// <summary>The attributes a policy drops and redacts; with no policy, nothing is dropped and the default redaction applies.</summary>
    internal static AttributesPolicy Of(Policy? p) => p?.Attributes ?? NoPolicy;
}

public sealed record LlmPolicy(bool CapturePrompts);

/// <summary>A flow's collection policy (CollectionPolicy in packages/schema/src/config.ts).</summary>
public sealed record Policy(string Flow, TracesPolicy Traces, LogsPolicy Logs, MetricsPolicy Metrics, AttributesPolicy Attributes, LlmPolicy Llm);

public sealed record Boost(double Rate, string Until);

/// <summary>The metrics block: runtime level, per-service overrides, label allowlists, metrics turned off.</summary>
public sealed record MetricsConfig(
    string Runtime,
    IReadOnlyDictionary<string, string> Services,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Keep,
    IReadOnlyList<string> Drop);

/// <summary>A remote config that failed validation.</summary>
public sealed class ConfigException(string message) : Exception(message);

/// <summary>The config applied in this process.</summary>
public sealed record RemoteConfig(
    BusinessMap Map,
    IReadOnlyDictionary<string, Policy> Policies,
    Policy DefaultPolicy,
    IReadOnlyDictionary<string, Boost> Boosts,
    MetricsConfig Metrics)
{
    static readonly Regex IdRe = new("^[a-z0-9][a-z0-9-]*$", RegexOptions.Compiled);
    static readonly string[] Criticalities = ["critical", "important", "background"];
    static readonly string[] Levels = ["debug", "info", "warn", "error"];
    static readonly string[] MetricLevels = ["off", "standard", "full"];

    /// <summary>Validates a received config (JSON text) and fills the schema's defaults.</summary>
    public static RemoteConfig Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException e)
        {
            throw new ConfigException("config: " + e.Message);
        }
        using (doc) return Parse(doc.RootElement);
    }

    public static RemoteConfig Parse(JsonElement o)
    {
        Obj(o, "config");
        var policies = new Dictionary<string, Policy>();
        if (o.TryGetProperty("policies", out var ps) && ps.ValueKind != JsonValueKind.Null)
        {
            Obj(ps, "policies");
            foreach (var p in ps.EnumerateObject()) policies[p.Name] = ParsePolicy(p.Value, "policies." + p.Name);
        }
        var boosts = new Dictionary<string, Boost>();
        if (o.TryGetProperty("boosts", out var bs) && bs.ValueKind == JsonValueKind.Object)
        {
            foreach (var b in bs.EnumerateObject())
            {
                if (b.Value.ValueKind != JsonValueKind.Object) continue;
                double rate = b.Value.TryGetProperty("rate", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0;
                string until = b.Value.TryGetProperty("until", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString()! : "";
                boosts[b.Name] = new Boost(rate, until);
            }
        }
        return new RemoteConfig(
            ParseMap(Get(o, "map")),
            policies,
            ParsePolicy(Get(o, "defaultPolicy"), "defaultPolicy"),
            boosts,
            ParseMetrics(Get(o, "metrics")));
    }

    static JsonElement? Get(JsonElement o, string k) =>
        o.TryGetProperty(k, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    static JsonElement Obj(JsonElement? v, string where)
    {
        if (v is not { ValueKind: JsonValueKind.Object } e) throw new ConfigException($"{where}: expected object");
        return e;
    }

    static JsonElement ObjOr(JsonElement o, string k, string where) =>
        Get(o, k) is { } v ? Obj(v, where) : JsonDocument.Parse("{}").RootElement;

    static string Str(JsonElement? v, string where)
    {
        if (v is not { ValueKind: JsonValueKind.String } e) throw new ConfigException($"{where}: expected string");
        return e.GetString()!;
    }

    static string? OptStr(JsonElement o, string k, string where) => Get(o, k) is { } v ? Str(v, $"{where}.{k}") : null;

    static bool Bool(JsonElement o, string k, string where, bool def)
    {
        if (Get(o, k) is not { } v) return def;
        if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ConfigException($"{where}.{k}: expected boolean");
        return v.GetBoolean();
    }

    static double Num(JsonElement? v, string where)
    {
        if (v is not { ValueKind: JsonValueKind.Number } e) throw new ConfigException($"{where}: expected number");
        return e.GetDouble();
    }

    static string Id(JsonElement? v, string where)
    {
        var s = Str(v, where);
        if (!IdRe.IsMatch(s)) throw new ConfigException($"{where}: ids are lowercase letters, digits and dashes");
        return s;
    }

    static IReadOnlyList<string> StrList(JsonElement? v, string where)
    {
        if (v is not { } e) return [];
        if (e.ValueKind != JsonValueKind.Array) throw new ConfigException($"{where}: expected array");
        return e.EnumerateArray().Select((x, i) => Str(x, $"{where}[{i}]")).ToList();
    }

    internal static Policy ParsePolicy(JsonElement? raw, string where)
    {
        var p = Obj(raw, where);
        var t = Obj(Get(p, "traces"), where + ".traces");
        double rate = Num(Get(t, "sampleRate"), where + ".traces.sampleRate");
        if (rate is < 0 or > 1) throw new ConfigException($"{where}.traces.sampleRate: must be in 0..1");
        double? slow = null;
        if (Get(t, "keepSlowerThanMs") is { } s)
        {
            slow = Num(s, where + ".traces.keepSlowerThanMs");
            if (slow <= 0) throw new ConfigException($"{where}.traces.keepSlowerThanMs: must be positive");
        }
        var lg = Obj(Get(p, "logs"), where + ".logs");
        var level = Get(lg, "level") is { } l ? Str(l, where + ".logs.level") : "info";
        if (!Levels.Contains(level)) throw new ConfigException($"{where}.logs.level: expected one of debug, info, warn, error");
        var m = ObjOr(p, "metrics", where + ".metrics");
        var a = ObjOr(p, "attributes", where + ".attributes");
        var llm = ObjOr(p, "llm", where + ".llm");
        return new Policy(
            Id(Get(p, "flow"), where + ".flow"),
            new TracesPolicy(Bool(t, "enabled", where + ".traces", true), rate, Bool(t, "keepErrors", where + ".traces", true), slow),
            new LogsPolicy(Bool(lg, "enabled", where + ".logs", true), level),
            new MetricsPolicy(Bool(m, "enabled", where + ".metrics", true), Bool(m, "custom", where + ".metrics", true)),
            new AttributesPolicy(StrList(Get(a, "drop"), where + ".attributes.drop"), StrList(Get(a, "redact"), where + ".attributes.redact")),
            new LlmPolicy(Bool(llm, "capturePrompts", where + ".llm", false)));
    }

    internal static BusinessMap ParseMap(JsonElement? raw)
    {
        var o = Obj(raw, "map");
        if (Get(o, "flows") is not { ValueKind: JsonValueKind.Array } flows) throw new ConfigException("map.flows: expected array");
        var outFlows = new List<Flow>();
        var seen = new HashSet<string>();
        int i = 0;
        foreach (var fe in flows.EnumerateArray())
        {
            var where = $"map.flows[{i++}]";
            var f = Obj(fe, where);
            var crit = Get(f, "criticality") is { ValueKind: JsonValueKind.String } c ? c.GetString()! : "";
            if (!Criticalities.Contains(crit)) throw new ConfigException($"{where}.criticality: expected one of critical, important, background");
            if (Get(f, "steps") is not { ValueKind: JsonValueKind.Array } steps || steps.GetArrayLength() == 0)
                throw new ConfigException($"{where}.steps: expected a non-empty array");
            var fid = Id(Get(f, "id"), where + ".id");
            if (!seen.Add(fid)) throw new ConfigException($"duplicate flow id {fid}");
            var stepIds = new HashSet<string>();
            var ss = new List<Step>();
            int j = 0;
            foreach (var se in steps.EnumerateArray())
            {
                var sw = $"{where}.steps[{j++}]";
                var s = Obj(se, sw);
                if (Get(s, "match") is not { ValueKind: JsonValueKind.Array } match || match.GetArrayLength() == 0)
                    throw new ConfigException($"{sw}.match: expected a non-empty array");
                var ms = new List<StepMatch>();
                int k = 0;
                foreach (var me in match.EnumerateArray())
                {
                    var mw = $"{sw}.match[{k++}]";
                    var mo = Obj(me, mw);
                    var wh = new Dictionary<string, string>();
                    if (Get(mo, "where") is { } we)
                        foreach (var p in Obj(we, $"{mw}.where").EnumerateObject()) wh[p.Name] = Str(p.Value, $"{mw}.where.{p.Name}");
                    var sm = new StepMatch(OptStr(mo, "service", mw), OptStr(mo, "route", mw), OptStr(mo, "spanName", mw), OptStr(mo, "queue", mw), wh);
                    if (string.IsNullOrEmpty(sm.Route) && string.IsNullOrEmpty(sm.SpanName) && string.IsNullOrEmpty(sm.Queue) && wh.Count == 0)
                        throw new ConfigException($"{mw}: a match needs a route, spanName, queue or where");
                    ms.Add(sm);
                }
                var sid = Id(Get(s, "id"), sw + ".id");
                if (!stepIds.Add(sid)) throw new ConfigException($"duplicate step {fid}.{sid}");
                var fail = new List<IReadOnlyDictionary<string, string>>();
                if (Get(s, "failWhen") is { } fw)
                {
                    if (fw.ValueKind != JsonValueKind.Array) throw new ConfigException($"{sw}.failWhen: expected array");
                    int r = 0;
                    foreach (var re in fw.EnumerateArray())
                    {
                        var rw = $"{sw}.failWhen[{r++}]";
                        var rule = new Dictionary<string, string>();
                        foreach (var p in Obj(re, rw).EnumerateObject()) rule[p.Name] = Str(p.Value, $"{rw}.{p.Name}");
                        fail.Add(rule);
                    }
                }
                ss.Add(new Step(sid, Str(Get(s, "name"), sw + ".name"), ms, fail));
            }
            outFlows.Add(new Flow(fid, Str(Get(f, "name"), where + ".name"), crit, ss));
        }
        return new BusinessMap(outFlows);
    }

    static string? Level(JsonElement o, string k, string where)
    {
        if (Get(o, k) is not { } v) return null;
        var s = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (s is null || !MetricLevels.Contains(s)) throw new ConfigException($"{where}.{k}: expected one of off, standard, full");
        return s;
    }

    /// <summary>The metrics block (optional: older servers send none).</summary>
    static MetricsConfig ParseMetrics(JsonElement? raw)
    {
        if (raw is null) return new MetricsConfig("standard", new Dictionary<string, string>(), new Dictionary<string, IReadOnlyList<string>>(), []);
        var o = Obj(raw, "metrics");
        var services = new Dictionary<string, string>();
        foreach (var s in ObjOr(o, "services", "metrics.services").EnumerateObject())
        {
            var l = Level(Obj(s.Value, "metrics.services." + s.Name), "runtime", "metrics.services." + s.Name);
            if (l is not null) services[s.Name] = l;
        }
        var keep = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var k in ObjOr(o, "keep", "metrics.keep").EnumerateObject()) keep[k.Name] = StrList(k.Value, "metrics.keep." + k.Name);
        return new MetricsConfig(Level(o, "runtime", "metrics") ?? "standard", services, keep, StrList(Get(o, "drop"), "metrics.drop"));
    }

    /// <summary>The flow's policy, or the default policy for unmatched telemetry.</summary>
    public Policy PolicyFor(string? flow) =>
        !string.IsNullOrEmpty(flow) && Policies.TryGetValue(flow, out var p) ? p : DefaultPolicy;

    /// <summary>The flow's sample rate or an active boost, whichever is higher.</summary>
    public double RateFor(string? flow, DateTimeOffset now)
    {
        double boosted = 0;
        if (!string.IsNullOrEmpty(flow) && Boosts.TryGetValue(flow, out var b)
            && DateTimeOffset.TryParse(b.Until, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until) && until > now)
        {
            boosted = b.Rate;
        }
        return Math.Min(1, Math.Max(PolicyFor(flow).Traces.SampleRate, boosted));
    }

    /// <summary>The runtime metrics level for a service: off, standard or full.</summary>
    public string RuntimeLevel(string service) => Metrics.Services.TryGetValue(service, out var l) ? l : Metrics.Runtime;
}
