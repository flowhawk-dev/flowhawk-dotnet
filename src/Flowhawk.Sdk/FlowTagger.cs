// Business-flow tagging: which flow and step every span belongs to. A span inherits business.flow and
// business.step from its parent span (same process) or from baggage (another process). A span that inherits
// nothing and matches a step itself is an entry (business.entry="true"), and so is a server request or queue
// consumer that inherits a flow and matches a later step of it (HandoffStep: the flow moved on to another service).
// Entries get the step metrics; an entry that continued a flow also records the time since the flow started
// (business.flow.elapsed), the flow's end-to-end time so far. Same rules as the Node, Python, Go and Java SDKs.
//
// ASP.NET Core adds the request's method and path to its activity just after the activity starts, so a
// server activity is matched when it is first needed: when a child starts, when the request's code asks for
// its flow (logs, metrics) or when it ends. Server and consumer activities that inherit a flow wait the same way,
// since whether they move the flow on depends on those tags (and the request's baggage is set after start too).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry;

namespace Flowhawk.Sdk;

internal sealed record StepInstruments(Histogram<double> Duration, Counter<long> Requests, Histogram<double>? Elapsed = null);

public sealed class FlowTagger : BaseProcessor<Activity>
{
    /// <summary>
    /// Every activity records, whatever the caller decided: with OpenTelemetry's default (parent-based) sampler a request
    /// whose caller sent <c>traceparent ...-00</c> records nothing, so a caller sampling 10% would hide 90% of this
    /// service's requests from the flow numbers. The tail sampler decides what is kept; step metrics count every
    /// request. Same in every SDK.
    /// </summary>
    public static readonly OpenTelemetry.Trace.Sampler Sampler = new OpenTelemetry.Trace.AlwaysOnSampler();

    public const string FlowKey = "business.flow";
    public const string StepKey = "business.step";
    public const string EntryKey = "business.entry";

    const int EndedMax = 10_000;
    // Flows of spans still open, and of recently ended ones: code keeps running in a span's context after
    // the span ends, and logs and metrics written there still belong to the flow.
    static readonly ConcurrentDictionary<ActivitySpanId, FlowStep> Open = new();
    static readonly Dictionary<ActivitySpanId, FlowStep> Ended = new();
    static readonly Queue<ActivitySpanId> EndedOrder = new();
    // When each open or recently ended span's flow started (epoch ms) and whether the span continued it into a new step.
    static readonly ConcurrentDictionary<ActivitySpanId, (double Start, bool Handoff)> Starts = new();
    // Server activities not matched yet, and the service each one was started in.
    static readonly ConcurrentDictionary<ActivitySpanId, (string Service, bool Inner)> Unresolved = new();

    readonly string service;
    readonly Func<StepInstruments?> instruments;

    internal FlowTagger(string service, Func<StepInstruments?> instruments)
    {
        this.service = service;
        this.instruments = instruments;
    }

    static FlowStep? Lookup(ActivitySpanId id)
    {
        if (Open.TryGetValue(id, out var fs)) return fs;
        lock (Ended) return Ended.TryGetValue(id, out fs) ? fs : null;
    }

    /// <summary>The business flow and step of an activity (resolving a server activity not matched yet), or null.</summary>
    public static FlowStep? FlowOf(Activity? a)
    {
        if (a is null) return null;
        if (Unresolved.TryRemove(a.SpanId, out var u)) Resolve(a, u.Service, u.Inner);
        return Lookup(a.SpanId);
    }

    /// <summary>The business flow and step of the current request, or null.</summary>
    public static FlowStep? Current => FlowOf(Activity.Current);

    /// <summary>
    /// The activity that stands for the request an activity runs in: the nearest one (itself included) that is a
    /// step's entry, else the first activity this process started for the trace (a server request, a consumer, a
    /// job). SetCustomer and RecordError write there, because that is the span the customer page and the flow's
    /// failure count read. Same in every SDK. Null outside a recording activity.
    /// </summary>
    internal static Activity? RequestActivity(Activity? a)
    {
        Activity? top = null;
        for (var x = a; x is not null; x = x.Parent)
        {
            if (!x.IsAllDataRequested || x.IsStopped) continue;
            FlowOf(x); // resolves a server activity that hasn't been matched yet, so its entry tag is set
            if (Str(x, EntryKey) == "true") return x;
            top = x;
        }
        return top;
    }

    internal static FlowStep? FlowOfSpanId(ActivitySpanId id) => Lookup(id);

    static string? Str(Activity a, params string[] keys)
    {
        foreach (var k in keys)
            if (a.GetTagItem(k) is string s && s.Length > 0) return s;
        return null;
    }

    internal static SpanFacts Facts(Activity a, string service)
    {
        var path = Str(a, "url.path", "http.target");
        var q = path?.IndexOf('?') ?? -1;
        if (q >= 0) path = path![..q];
        return new SpanFacts(service, Str(a, "http.request.method", "http.method"), path, a.DisplayName,
            Str(a, "messaging.destination.name", "messaging.destination"), StringAttributes(a));
    }

    /// <summary>Tags as strings for where matches: strings, numbers and booleans (lower-case); arrays left out.</summary>
    internal static Dictionary<string, string> StringAttributes(Activity a)
    {
        var out_ = new Dictionary<string, string>();
        foreach (var (k, v) in a.TagObjects)
        {
            switch (v)
            {
                case string s: out_[k] = s; break;
                case bool b: out_[k] = b ? "true" : "false"; break;
                case int or long or short or byte: out_[k] = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!; break;
                case double or float:
                    var d = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
                    out_[k] = double.IsFinite(d) && d == Math.Round(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(System.Globalization.CultureInfo.InvariantCulture) : d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                    break;
            }
        }
        return out_;
    }

    static string KindName(ActivityKind k) => k switch
    {
        ActivityKind.Server => "server",
        ActivityKind.Client => "client",
        ActivityKind.Producer => "producer",
        ActivityKind.Consumer => "consumer",
        _ => "internal",
    };

    /// <summary>
    /// Activities that may enter a step when they inherit no flow: a server request, a queue consumer, or a root internal
    /// activity (a job, a CLI command, a pipeline run). Every SDK and the collector use the same rule.
    /// </summary>
    internal static bool EntryKind(ActivityKind kind, bool hasParent) => Match.EntryMatch(KindName(kind), hasParent) == "all";

    static FlowStep? FromBaggage(Activity a)
    {
        string? flow = a.GetBaggageItem(FlowKey) ?? Baggage.Current.GetBaggage(FlowKey);
        string? step = a.GetBaggageItem(StepKey) ?? Baggage.Current.GetBaggage(StepKey);
        return !string.IsNullOrEmpty(flow) && !string.IsNullOrEmpty(step) ? new FlowStep(flow, step) : null;
    }

    /// <summary>When a span's flow started (epoch ms, 0 if unknown) and whether the span continued it into a new step.</summary>
    internal static (double Start, bool Handoff) StartOf(ActivitySpanId id) => Starts.TryGetValue(id, out var s) ? s : (0, false);

    static double StartMs(Activity a) => (a.StartTimeUtc - DateTime.UnixEpoch).TotalMilliseconds;

    /// <summary>The flow an activity inherits, with when it started: its local parent's, else the baggage's.</summary>
    static (FlowStep Fs, double Start)? Inherited(Activity a)
    {
        if (a.Parent is { } parent && !a.HasRemoteParent && FlowOf(parent) is { } local) return (local, StartOf(parent.SpanId).Start);
        if (FromBaggage(a) is not { } b) return null;
        var start = Match.ParseFlowStart(a.GetBaggageItem(Match.FlowStartKey) ?? Baggage.Current.GetBaggage(Match.FlowStartKey), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return (b, start ?? 0);
    }

    static void Tag(Activity a, FlowStep fs, bool entry, double start = 0, bool handoff = false)
    {
        a.SetTag(FlowKey, fs.Flow);
        a.SetTag(StepKey, fs.Step);
        if (entry) a.SetTag(EntryKey, "true");
        if (start > 0) Starts[a.SpanId] = (start, handoff);
        Open[a.SpanId] = fs;
    }

    /// <summary>
    /// Matches a server or consumer activity now that its request tags are set: it continues the flow it inherits
    /// (moving it on to a later step it matches), or enters the step it matches.
    /// </summary>
    static void Resolve(Activity a, string service, bool inner)
    {
        if (Lookup(a.SpanId) is not null) return;
        var c = State.Config; // matching needs the business map; until a config arrives nothing is matched
        if (Inherited(a) is { } inh)
        {
            if (c is not null && Match.HandoffStep(c.Map, inh.Fs, KindName(a.Kind), Facts(a, service)) is { } next) Tag(a, next, true, inh.Start, inh.Start > 0);
            else Tag(a, inh.Fs, false, inh.Start);
            return;
        }
        if (c is not null && Match.MatchStep(c.Map, Facts(a, service), inner) is { } fs) Tag(a, fs, true, StartMs(a));
    }

    // ------------------------------------------------------------ code location of database calls

    static volatile string[] codeSkip = [];

    /// <summary>Path fragments of the app's own query helpers, skipped when picking a query's code location (FLOWHAWK_CODE_SKIP).</summary>
    public static void SetCodeSkip(IEnumerable<string> paths) =>
        codeSkip = paths.Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();

    // Frames from .NET, OpenTelemetry, this SDK and common libraries are not the app's own code.
    static readonly string[] LibraryPrefixes =
    [
        "System.", "Microsoft.", "OpenTelemetry.", "Flowhawk.Sdk.", "Npgsql", "MySql", "MySqlConnector", "Pomelo.", "Oracle.", "Dapper",
        "StackExchange.", "MongoDB.", "Polly", "Grpc.", "Newtonsoft.", "Xunit", "xunit.", "Castle.", "Azure.", "Amazon.", "Google.", "Npgsql.",
        "Hangfire.", "MassTransit", "NServiceBus", "Confluent.", "RabbitMQ.", "Serilog", "NLog", "linq2db", "LinqToDB", "ServiceStack.",
    ];

    internal sealed record CodeFrame(string File, int Line);

    static bool IsLibrary(string? typeName) =>
        typeName is null || typeName.StartsWith('<') ||
        (LibraryPrefixes.Any(typeName.StartsWith) && !(typeName.StartsWith("Flowhawk.Sdk.Tests") || typeName.StartsWith("Flowhawk.Sdk.Test.")));

    static string Relative(string file)
    {
        file = file.Replace('\\', '/');
        var root = Environment.CurrentDirectory.Replace('\\', '/').TrimEnd('/') + "/";
        if (file.StartsWith(root)) return file[root.Length..];
        return file.StartsWith("/_/") ? file[3..] : file; // deterministic builds
    }

    /// <summary>Up to max app frames with source locations, innermost first.</summary>
    internal static List<CodeFrame> AppFrames(int max)
    {
        var outFrames = new List<CodeFrame>();
        foreach (var f in new StackTrace(1, true).GetFrames())
        {
            if (outFrames.Count >= max) break;
            var m = f.GetMethod();
            var t = m?.DeclaringType;
            // Async state machines and lambdas: judge by the type that declares them.
            while (t is { DeclaringType: not null } && t.Name.StartsWith('<')) t = t.DeclaringType;
            if (IsLibrary(t?.FullName)) continue;
            var file = f.GetFileName();
            if (string.IsNullOrEmpty(file) || f.GetFileLineNumber() <= 0) continue;
            outFrames.Add(new CodeFrame(Relative(file), f.GetFileLineNumber()));
        }
        return outFrames;
    }

    /// <summary>The innermost frame outside the skipped helpers, or the innermost frame when all are skipped.</summary>
    internal static CodeFrame? PickFrame(IReadOnlyList<CodeFrame> frames)
    {
        if (frames.Count == 0) return null;
        var skip = codeSkip;
        return frames.FirstOrDefault(f => !skip.Any(p => f.File.Contains(p))) ?? frames[0];
    }

    // ------------------------------------------------------------ processor

    /// <summary>Database clients that may set db.system only after the activity started.</summary>
    static readonly HashSet<string> DbSources = ["Npgsql", "MySqlConnector", "OpenTelemetry.Instrumentation.SqlClient", "OpenTelemetry.Instrumentation.EntityFrameworkCore"];

    public override void OnStart(Activity a)
    {
        if (a.Kind == ActivityKind.Client && (Str(a, "db.system", "db.system.name") is not null || DbSources.Contains(a.Source.Name)) && a.GetTagItem("code.file.path") is null)
        {
            var frames = AppFrames(3);
            if (PickFrame(frames) is { } at)
            {
                a.SetTag("code.file.path", at.File);
                a.SetTag("code.line.number", at.Line);
                a.SetTag("code.stacktrace", string.Join("\n", frames.Select(f => $"{f.File}:{f.Line}")));
            }
        }
        if (Str(a, FlowKey) is { } flow && Str(a, StepKey) is { } step)
        {
            // Set explicitly (WithStep): already an entry. It continues the flow it runs in when that is the same flow.
            var inh = Inherited(a);
            var cont = inh is { } i && i.Fs.Flow == flow && i.Fs.Step != step && i.Start > 0;
            Starts[a.SpanId] = (cont ? inh!.Value.Start : StartMs(a), cont);
            Open[a.SpanId] = new FlowStep(flow, step);
            return;
        }
        // Request and message tags (and a request's baggage) may be set after start, so server and consumer
        // activities are resolved when first needed (FlowOf, OnEnd).
        if (a.Kind is ActivityKind.Server or ActivityKind.Consumer)
        {
            Unresolved[a.SpanId] = (service, false);
            return;
        }
        if (Inherited(a) is { } fs)
        {
            Tag(a, fs.Fs, false, fs.Start);
            return;
        }
        // An internal activity takes span name and where matches only inside a request; a root one takes every match.
        var may = Match.EntryMatch(KindName(a.Kind), a.ParentSpanId != default);
        if (may != "none") Unresolved[a.SpanId] = (service, may == "inner");
    }

    public override void OnEnd(Activity a)
    {
        if (Unresolved.TryRemove(a.SpanId, out var u)) Resolve(a, u.Service, u.Inner);
        var (start, handoff) = StartOf(a.SpanId);
        if (Open.TryRemove(a.SpanId, out var ended))
        {
            lock (Ended)
            {
                Ended[a.SpanId] = ended;
                EndedOrder.Enqueue(a.SpanId);
                if (EndedOrder.Count > EndedMax)
                {
                    var oldest = EndedOrder.Dequeue();
                    Ended.Remove(oldest);
                    Starts.TryRemove(oldest, out _);
                }
            }
        }
        if (Str(a, EntryKey) != "true") return;
        var flow = Str(a, FlowKey);
        var step = Str(a, StepKey);
        var error = a.Status == ActivityStatusCode.Error;
        var failed = State.Config is { } c ? Match.StepFailed(c.Map, new FlowStep(flow ?? "", step ?? ""), StringAttributes(a), error) : error;
        // A run its step's rules failed (failWhen) is marked as an error here, before the tail sampler (registered after
        // this processor) decides and exports it, so traces agree with the step metrics.
        if (failed && !error) a.SetStatus(ActivityStatusCode.Error, "failed by the step's failWhen rule");
        if (State.PolicyFor(flow) is { Metrics.Enabled: false }) return;
        if (instruments() is not { } ins) return;
        var tags = new TagList
        {
            { FlowKey, flow },
            { StepKey, step },
            { "status", failed ? "error" : "ok" },
        };
        ins.Duration.Record(a.Duration.TotalMilliseconds, tags);
        ins.Requests.Add(1, tags);
        if (handoff && start > 0 && ins.Elapsed is { } elapsed)
            elapsed.Record(Match.FlowElapsedMs(start, StartMs(a) + a.Duration.TotalMilliseconds), tags);
    }

    internal static void Clear()
    {
        Open.Clear();
        Unresolved.Clear();
        Starts.Clear();
        lock (Ended)
        {
            Ended.Clear();
            EndedOrder.Clear();
        }
    }
}
