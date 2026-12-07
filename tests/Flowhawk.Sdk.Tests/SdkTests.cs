// Parity tests with packages/sdk-node/src/sdk.test.ts, packages/sdk-python/tests/test_sdk.py,
// packages/sdk-go/sdk_test.go and the Java SdkTest: the same hashes, sample rates, route cases and tagging rules.
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace Flowhawk.Sdk.Tests;

// Tests share the process-wide applied config, so they run one at a time.
[CollectionDefinition("sdk", DisableParallelization = true)]
public class SdkCollection;

[Collection("sdk")]
public class SdkTests : IDisposable
{
    const string MapJson = """
        {"flows": [{"id": "checkout", "name": "Checkout", "criticality": "critical", "steps": [
          {"id": "place-order", "name": "Place order", "match": [{"route": "POST /checkout"}]},
          {"id": "create-order", "name": "Create order", "match": [{"service": "orders", "route": "POST /orders"}]}]}]}
        """;
    // defaultPolicy() from packages/schema/src/index.ts, for a critical and a background flow.
    const string CheckoutPolicy = """
        {"flow": "checkout", "traces": {"enabled": true, "sampleRate": 0.25, "keepErrors": true, "keepSlowerThanMs": 1000},
         "logs": {"enabled": true, "level": "info"}, "attributes": {"drop": [], "redact": ["user.email", "card.number"]}}
        """;
    const string BackgroundPolicy = """
        {"flow": "default", "traces": {"enabled": true, "sampleRate": 0, "keepErrors": true},
         "logs": {"enabled": true, "level": "warn"}, "attributes": {"drop": [], "redact": ["user.email"]}}
        """;
    const string Low = "0af7651916cd43dd8000000000000001";
    const string High = "0af7651916cd43ddffffffffffffffff";

    static readonly ActivitySource Fakes = new("flowhawk-test-fakes");
    static readonly ActivityListener Listener = new()
    {
        ShouldListenTo = s => s.Name == "flowhawk-test-fakes",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };

    static SdkTests() => ActivitySource.AddActivityListener(Listener);

    public void Dispose()
    {
        State.Applied = null;
        FlowTagger.Clear();
        FlowTagger.SetCodeSkip([]);
        SqlComment.Set(true, "");
        Activity.Current = null;
    }

    static RemoteConfig Config(string extra = "") =>
        RemoteConfig.Parse($$$"""{"map": {{{MapJson}}}, "policies": {"checkout": {{{CheckoutPolicy}}}}, "defaultPolicy": {{{BackgroundPolicy}}}{{{extra}}}}""");

    static void Apply(RemoteConfig c) => State.Applied = new Applied("h", c);

    /// <summary>A minimal ended span for the decision functions; parent: none (a root), "local" or "remote".</summary>
    static Activity Fake(string traceId, double ms = 10, bool error = false, Dictionary<string, object?>? tags = null, string parent = "none")
    {
        var prev = Activity.Current;
        Activity.Current = null;
        var ctx = parent == "none"
            ? new ActivityContext(ActivityTraceId.CreateFromString(traceId), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: true)
            : new ActivityContext(ActivityTraceId.CreateFromString(traceId), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: parent == "remote");
        var t = new ActivityTagsCollection { ["business.flow"] = "checkout" };
        foreach (var kv in tags ?? []) t[kv.Key] = kv.Value;
        var a = Fakes.StartActivity("x", ActivityKind.Server, ctx, t)!;
        if (error) a.SetStatus(ActivityStatusCode.Error);
        var start = DateTime.UtcNow;
        a.SetStartTime(start);
        a.SetEndTime(start.AddMilliseconds(ms));
        a.Stop();
        Activity.Current = prev;
        return a;
    }

    // ---------- hash and tail decision ----------

    [Theory]
    [InlineData("0af7651916cd43dd8448eb211c80319c", 0.5574046243010349)]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736", 0.9107943104795146)]
    [InlineData("00000000000000000000000000000001", 2.220446049250313e-16)]
    [InlineData("ffffffffffffffffffffffffffffffff", 0.9999999999999998)]
    [InlineData("5b8efff798038103d269b633813fc60c", 0.6069827126306135)]
    [InlineData("a3ce929d0e0e47364bf92f3577b34da6", 0.5740256000325217)]
    public void TraceHashMatchesNode(string id, double expected) => Assert.Equal(expected, TailSampler.TraceHash(id)); // exact

    [Fact]
    public void Decisions()
    {
        var p = Config().PolicyFor("checkout");
        var e = Fake(High, error: true);
        Assert.Equal(new Decision(true, "error", 1), TailSampler.Decide(High, [e], e, p, 0.25));
        var slow = Fake(High, ms: 1500);
        Assert.Equal(new Decision(true, "slow", 1), TailSampler.Decide(High, [slow], slow, p, 0.25));
        Activity a = Fake(Low), b = Fake(High);
        Assert.Equal(new Decision(true, "sampled", 4), TailSampler.Decide(Low, [a], a, p, 0.25));
        Assert.False(TailSampler.Decide(High, [b], b, p, 0.25).Keep);
        Assert.True(TailSampler.Decide(High, [b], b, null, 1).Keep); // no config: keep everything
        var off = RemoteConfig.Parse("""{"map": {"flows": []}, "defaultPolicy": {"flow": "d", "traces": {"enabled": false, "sampleRate": 1}, "logs": {}}}""").DefaultPolicy;
        Assert.False(TailSampler.Decide(Low, [a], a, off, 1).Keep);
        Assert.True(TailSampler.Decide(High, [e], e, off, 1).Keep);
        var noKeep = RemoteConfig.Parse("""{"map": {"flows": []}, "defaultPolicy": {"flow": "d", "traces": {"keepErrors": false, "sampleRate": 0.25}, "logs": {}}}""").DefaultPolicy;
        Assert.False(TailSampler.Decide(High, [e], null, noKeep, 0.25).Keep);
    }

    // Math.max(1, Math.round(1 / rate)) from Node; 0.4 -> 2.5 rounds up.
    [Theory]
    [InlineData(0.3, 3)]
    [InlineData(0.25, 4)]
    [InlineData(0.1, 10)]
    [InlineData(0.15, 7)]
    [InlineData(0.4, 3)]
    [InlineData(0.6, 2)]
    [InlineData(0.07, 14)]
    [InlineData(1.0 / 3, 3)]
    [InlineData(0.0001, 10000)]
    [InlineData(1, 1)]
    public void SampleRateIsJsRoundOfInverse(double rate, int expected)
    {
        var a = Fake(Low);
        Assert.Equal(expected, TailSampler.Decide(Low, [a], a, Config().PolicyFor("checkout"), rate).SampleRate);
    }

    [Fact]
    public void AgentToolAndAgentSpansKeptLikeModelCalls()
    {
        var p = Config().PolicyFor("checkout");
        var dropped = TailSampler.Decide(High, [Fake(High)], null, p, 0.25);
        foreach (var tags in new[]
        {
            new Dictionary<string, object?> { ["gen_ai.operation.name"] = "execute_tool", ["gen_ai.tool.name"] = "lookup_order" },
            new Dictionary<string, object?> { ["gen_ai.operation.name"] = "invoke_agent" },
            new Dictionary<string, object?> { ["traceloop.span.kind"] = "tool" },
            new Dictionary<string, object?> { ["ai.toolCall.name"] = "search" },
        })
            Assert.Equal(new Decision(true, "ai", 1), TailSampler.SpanDecision(Fake(High, tags: tags), dropped));
        Assert.False(TailSampler.SpanDecision(Fake(High, tags: new() { ["traceloop.span.kind"] = "task" }), dropped).Keep);
    }

    [Fact]
    public void ModelCallsKeptAtWeight1()
    {
        var p = Config().PolicyFor("checkout");
        var ai = Fake(High, tags: new() { ["gen_ai.system"] = "anthropic" });
        var plain = Fake(High);
        var dropped = TailSampler.Decide(High, [ai, plain], null, p, 0.25);
        Assert.False(dropped.Keep);
        Assert.Equal(new Decision(true, "ai", 1), TailSampler.SpanDecision(ai, dropped));
        Assert.False(TailSampler.SpanDecision(plain, dropped).Keep);
        var sampled = TailSampler.Decide(Low, [Fake(Low)], null, p, 0.25);
        Assert.Equal(new Decision(true, "sampled", 1), TailSampler.SpanDecision(Fake(Low, tags: new() { ["gen_ai.provider.name"] = "openai" }), sampled));
    }

    [Fact]
    public void BoostRaisesRateUntilExpiry()
    {
        var c = Config(""", "boosts": {"checkout": {"rate": 1, "until": "2099-01-01T00:00:00.000Z"}, "x": {"rate": 1, "until": "2000-01-01T00:00:00Z"}}""");
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(1, c.RateFor("checkout", now));
        Assert.Equal(0, c.RateFor("x", now)); // expired boost; the default (background) policy's rate
        Assert.Equal(0.25, Config().RateFor("checkout", now));
    }

    static Dictionary<string, string?> Tags(Activity a) => a.TagObjects.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString());

    [Fact]
    public void FinalizeDropsRedactsAndTags()
    {
        var p = RemoteConfig.Parse("""{"map": {"flows": []}, "defaultPolicy": {"flow": "d", "traces": {"sampleRate": 1}, "logs": {}, "attributes": {"drop": ["secret"], "redact": ["user.email"]}}}""").DefaultPolicy;
        var s = Fake(Low, tags: new() { ["user.email"] = "a@b.c", ["secret"] = "x", ["keep"] = "y" });
        TailSampler.Finalize(s, p, new Decision(true, "sampled", 4));
        var t = Tags(s);
        Assert.Equal("[redacted]", t["user.email"]);
        Assert.False(t.ContainsKey("secret"));
        Assert.Equal("y", t["keep"]);
        Assert.Equal("4", t["SampleRate"]);
        Assert.Equal("sampled", t["flowhawk.keep_reason"]);
        // no config yet: nothing was decided, so no keep reason and a collector applies its rules
        var early = Fake(Low);
        TailSampler.Finalize(early, null, new Decision(true, "sampled", 1));
        Assert.Equal("1", Tags(early)["SampleRate"]);
        Assert.False(Tags(early).ContainsKey("flowhawk.keep_reason"));
    }

    sealed class Collect : BaseProcessor<Activity>
    {
        public readonly List<Activity> Out = [];
        public override void OnEnd(Activity data) => Out.Add(data);
    }

    static readonly Dictionary<string, object?> SecretTags = new()
    {
        ["user.email"] = "a@b.c", ["card.number"] = "4242424242424242", ["http.request.header.authorization"] = "Bearer s3cret", ["http.request.header.cookie"] = "sid=s3cret", ["http.response.header.set-cookie"] = "sid=s3cret", ["http.request.header.x-api-key"] = "s3cret", ["keep"] = "y",
    };

    static void AssertRedacted(Dictionary<string, string?> t)
    {
        foreach (var k in SecretTags.Keys) if (k != "keep") Assert.Equal("[redacted]", t[k]);
        Assert.Equal("y", t["keep"]);
    }

    // Redaction fails closed: with no policy loaded (before the first config, or dropped as stale) spans and logs
    // still get the default redaction.
    [Fact]
    public void NoPolicyLoadedStillRedactsSpansAndLogs()
    {
        Assert.Equal(["user.email", "card.number", "http.request.header.authorization", "http.request.header.cookie", "http.response.header.set-cookie", "http.request.header.x-api-key"], AttributesPolicy.DefaultRedact);
        var s = Fake(High, tags: SecretTags);
        TailSampler.Finalize(s, null, new Decision(true, "sampled", 1));
        AssertRedacted(Tags(s));

        var next = new Collect();
        var ts = new TailSampler(next, () => null, false);
        ts.OnEnd(Fake(High, tags: SecretTags));
        Assert.Single(next.Out); // no config keeps everything
        AssertRedacted(Tags(next.Out[0]));

        var logs = new CollectLogs();
        using (var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o => o.AddProcessor(new PolicyLogProcessor(logs)))))
            factory.CreateLogger("t").LogInformation("checkout started {user.email} {card.number} {http.request.header.authorization} {http.request.header.cookie} {http.response.header.set-cookie} {http.request.header.x-api-key} {keep}",
                "a@b.c", "4242424242424242", "Bearer s3cret", "sid=s3cret", "sid=s3cret", "s3cret", "y");
        Assert.Single(logs.Out);
        AssertRedacted(logs.Out[0].Attrs);
    }

    [Fact]
    public void TailSamplerBuffersUntilLocalRoot()
    {
        var cfg = Config();
        var next = new Collect();
        var ts = new TailSampler(next, () => cfg, false);
        ts.OnEnd(Fake(High, error: true, parent: "local")); // local child, errored
        Assert.Empty(next.Out);
        Assert.Equal(1, ts.Buffered);
        ts.OnEnd(Fake(High)); // root
        Assert.Equal(2, next.Out.Count);
        Assert.All(next.Out, s => Assert.Equal("error", s.GetTagItem("flowhawk.keep_reason")));
        ts.OnEnd(Fake(High, parent: "local")); // late span follows the decision
        Assert.Equal(3, next.Out.Count);
        ts.Shutdown();
    }

    // ---------- route matching ----------

    [Theory]
    [InlineData("POST /checkout", "POST", "/checkout", true)]
    [InlineData("POST /checkout", "post", "/checkout/", true)]
    [InlineData("POST /checkout", "GET", "/checkout", false)]
    [InlineData("GET /products/:id", "GET", "/products/p1", true)]
    [InlineData("GET /products/:id", "GET", "/products/p1/x", false)]
    [InlineData("GET /products/:id", "GET", "/products/", false)]
    [InlineData("/files/*", "PUT", "/files/a/b/c", true)]
    [InlineData("/files/*", "PUT", "/files/", true)]
    [InlineData("GET /a.b", "GET", "/aXb", false)]
    [InlineData("GET /a.b", "GET", "/a.b", true)]
    [InlineData("  get   /x  ", "GET", "/x", true)]
    [InlineData("/x", null, "/x", true)]
    [InlineData("GET /x", null, "/x", false)]
    [InlineData("GET /x", "GET", null, false)]
    [InlineData("GET /x", "GET", "", false)]
    [InlineData("GET /(a)", "GET", "/(a)", true)]
    [InlineData("GET /orders/:id/items", "GET", "/orders/42/items", true)]
    [InlineData("GET /", "GET", "/", true)]
    [InlineData("GET /", "GET", "", false)]
    public void RouteMatchingParity(string route, string? method, string? path, bool expected) =>
        // matches({route}, {service: "web", method, path}) from packages/schema/src/match.ts
        Assert.Equal(expected, Match.Matches(new StepMatch(null, route, null, null), new SpanFacts("web", method, path)));

    [Fact]
    public void MatchStepServiceAndSpanName()
    {
        var m = Config().Map;
        Assert.Null(Match.MatchStep(m, new SpanFacts("web", "POST", "/orders")));
        Assert.Equal(new FlowStep("checkout", "create-order"), Match.MatchStep(m, new SpanFacts("orders", "POST", "/orders")));
        var p = new BusinessMap([new Flow("p", "P", "critical", [new Step("b", "B", [new StepMatch("payments", null, "payout.batch", null)])])]);
        Assert.Equal("b", Match.MatchStep(p, new SpanFacts("payments", SpanName: "payout.batch"))!.Step);
    }

    // ---------- remote config ----------

    [Fact]
    public void ParseRemoteConfigFillsDefaultsAndRejectsInvalid()
    {
        var raw = """
            {"map": MAP, "policies": {"checkout": {"flow": "checkout", "traces": {"sampleRate": 0.5}, "logs": {}}},
             "defaultPolicy": {"flow": "default", "traces": {"sampleRate": 0}, "logs": {"level": "warn"}}}
            """.Replace("MAP", MapJson);
        var c = RemoteConfig.Parse(raw);
        var p = c.Policies["checkout"];
        Assert.Equal(new TracesPolicy(true, 0.5, true, null), p.Traces);
        Assert.Equal(new LogsPolicy(true, "info"), p.Logs);
        Assert.Equal(new MetricsPolicy(true, true), p.Metrics);
        Assert.Empty(p.Attributes.Drop);
        Assert.Empty(p.Attributes.Redact);
        Assert.False(p.Llm.CapturePrompts);
        Assert.Empty(c.Boosts);
        Assert.Equal("standard", c.Metrics.Runtime);
        var flow = """{"id": "checkout", "name": "C", "criticality": "critical", "steps": [{"id": "s", "name": "S", "match": [{"route": "/x"}]}]}""";
        var dp = """, "defaultPolicy": {"flow": "d", "traces": {"sampleRate": 0}, "logs": {}}}""";
        foreach (var bad in new[]
        {
            raw.Replace("\"sampleRate\": 0}", "\"sampleRate\": 2}"),
            "{\"map\": {\"flows\": [" + flow + "," + flow + "]}" + dp,
            """{"map": {"flows": [{"id": "c", "name": "C", "criticality": "critical", "steps": [{"id": "s", "name": "S", "match": [{"service": "web"}]}]}]}""" + dp,
            raw.Replace("\"flow\": \"checkout\"", "\"flow\": \"Bad_Id\""),
            """{"map": {"flows": []}, "defaultPolicy": {"flow": "d", "traces": {"sampleRate": 1}, "logs": {}}, "metrics": {"runtime": "loud"}}""",
            "{not json",
        })
        {
            Assert.Throws<ConfigException>(() => RemoteConfig.Parse(bad));
        }
    }

    // ---------- tagging, propagation, logs, llm ----------

    static readonly ActivitySource App = new("flowhawk-test-app");

    // A second service's activities, for tests with two services in one process.
    static readonly ActivitySource OrdersApp = new("flowhawk-test-orders");

    static (TracerProvider, List<Activity>) Provider(string service = "web", StepInstruments? ins = null, List<Activity>? exported = null, ActivitySource? source = null)
    {
        exported ??= new List<Activity>();
        var tp = OpenTelemetry.Sdk.CreateTracerProviderBuilder()
            .AddSource((source ?? App).Name, FlowhawkSdk.SdkSource)
            .AddProcessor(new FlowTagger(service, () => ins))
            .AddInMemoryExporter(exported)
            .Build()!;
        return (tp, exported);
    }

    static (string?, string?, string?) Flow(Activity a) =>
        (a.GetTagItem("business.flow") as string, a.GetTagItem("business.step") as string, a.GetTagItem("business.entry") as string);

    /// <summary>A server activity whose request tags arrive after it starts, as ASP.NET Core does it.</summary>
    static Activity Server(string methodKey, string method, string pathKey, string path, ActivityContext parent = default, ActivitySource? source = null)
    {
        var a = (source ?? App).StartActivity("POST", ActivityKind.Server, parent)!;
        a.SetTag(methodKey, method);
        a.SetTag(pathKey, path);
        return a;
    }

    [Fact]
    public void SetCustomerAndRecordErrorReachTheRequestSpanFromAChild()
    {
        Apply(Config());
        var (tp, exported) = Provider();
        using (tp)
        {
            // Outside a request there is nothing to name.
            Activity.Current = null;
            Assert.False(FlowhawkSdk.SetCustomer("u1"));
            Assert.False(FlowhawkSdk.RecordError(new InvalidOperationException("x")));
            var root = Server("http.method", "POST", "http.target", "/checkout");
            var child = App.StartActivity("handler")!;
            Assert.False(FlowhawkSdk.SetCustomer("  "));
            Assert.True(FlowhawkSdk.SetCustomer(" 42 "));
            Assert.True(FlowhawkSdk.RecordError(new InvalidOperationException("card declined")));
            Assert.False(FlowhawkSdk.RecordError(null));
            child.Stop();
            root.Stop();
            Activity.Current = null;
            Assert.Equal("42", child.GetTagItem("user.id"));
            Assert.Equal("42", root.GetTagItem("user.id"));
            Assert.Equal("true", root.GetTagItem("business.entry"));
            Assert.Equal(ActivityStatusCode.Error, root.Status);
            Assert.Equal("card declined", root.StatusDescription);
            Assert.Single(root.Events);
            Assert.Empty(child.Events);
        }
    }

    [Fact]
    public void FlowTaggingEntryParentAndBaggage()
    {
        Apply(Config());
        var (tp, exported) = Provider();
        using (tp)
        {
            var root = Server("http.method", "POST", "http.target", "/checkout?x=1");
            var child = App.StartActivity("db", ActivityKind.Client)!;
            var carrier = new Dictionary<string, string>();
            new BusinessBaggagePropagator().Inject(new OpenTelemetry.Context.Propagation.PropagationContext(child.Context, default), carrier, (c, k, v) => c[k] = v);
            Assert.Contains("business.flow=checkout", carrier.GetValueOrDefault("baggage") ?? "");
            child.Stop();
            root.Stop();
            Assert.Matches(@"business\.flow\.start=\d+", carrier["baggage"]);
            Activity.Current = null;
            // Downstream service: a SERVER span inherits checkout via baggage and matches the flow's next step, so it
            // enters create-order and keeps the flow's start time; a gateway that matches the step it inherited stays in it.
            var start = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1500).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var (orders, _) = Provider("orders", null, exported, OrdersApp);
            using (orders)
            {
                var remote = Downstream("/orders", start, OrdersApp);
                var out_ = new Dictionary<string, string>();
                new BusinessBaggagePropagator().Inject(new OpenTelemetry.Context.Propagation.PropagationContext(remote.Context, default), out_, (c, k, v) => c[k] = v);
                Assert.Contains("business.step=create-order", out_["baggage"]);
                Assert.Contains("business.flow.start=" + start, out_["baggage"]);
                remote.Stop();
                Baggage.Current = default;
                Activity.Current = null;
            }
            Downstream("/checkout", start).Stop();
            Baggage.Current = default;
            Activity.Current = null;
        }
        Assert.Equal(("checkout", "place-order", null), Flow(exported[0]));
        Assert.Equal(("checkout", "place-order", "true"), Flow(exported[1]));
        Assert.Equal(("checkout", "create-order", "true"), Flow(exported[2]));
        Assert.Equal(("checkout", "place-order", null), Flow(exported[3]));
    }

    /// <summary>A server activity in a downstream service, with the flow's baggage an upstream service sent (start null leaves it out).</summary>
    static Activity Downstream(string path, string? start, ActivitySource? source = null)
    {
        var remoteParent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: true);
        var bag = new Dictionary<string, string> { ["business.flow"] = "checkout", ["business.step"] = "place-order" };
        if (start is not null) bag["business.flow.start"] = start;
        Baggage.Current = Baggage.Create(bag);
        return Server("http.request.method", "POST", "url.path", path, remoteParent, source);
    }

    [Fact]
    public void HandoffStepRecordsEndToEndTime()
    {
        Apply(Config());
        using var meter = new Meter("flowhawk-test-elapsed");
        var ins = FlowhawkSdk.MakeInstruments(meter);
        var metrics = new List<Metric>();
        using var mp = OpenTelemetry.Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddView("business.flow.elapsed", new ExplicitBucketHistogramConfiguration { Boundaries = FlowhawkSdk.StepBuckets })
            .AddInMemoryExporter(metrics, r => r.TemporalityPreference = MetricReaderTemporalityPreference.Delta)
            .Build()!;
        List<(double Sum, long Count, Dictionary<string, object?> Tags)> Elapsed()
        {
            metrics.Clear();
            mp.ForceFlush();
            var pts = new List<(double, long, Dictionary<string, object?>)>();
            foreach (var m in metrics.Where(m => m.Name == "business.flow.elapsed"))
                foreach (ref readonly var p in m.GetMetricPoints())
                {
                    if (p.GetHistogramCount() == 0) continue;
                    var tags = new Dictionary<string, object?>();
                    foreach (var t in p.Tags) tags[t.Key] = t.Value;
                    pts.Add((p.GetHistogramSum(), p.GetHistogramCount(), tags));
                }
            return pts;
        }
        var (tp, exported) = Provider("orders", ins);
        using (tp)
        {
            // The first step: an entry, but nothing to continue, so no end-to-end time.
            Server("http.method", "POST", "http.target", "/checkout").Stop();
            Activity.Current = null;
            Assert.Empty(Elapsed());
            // The next step in this service, 2 s after the flow started upstream.
            Downstream("/orders", (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 2000).ToString(System.Globalization.CultureInfo.InvariantCulture)).Stop();
            Baggage.Current = default;
            Activity.Current = null;
            var pts = Elapsed();
            Assert.Single(pts);
            Assert.InRange(pts[0].Sum, 2000, 10_000);
            Assert.Equal(new Dictionary<string, object?> { ["business.flow"] = "checkout", ["business.step"] = "create-order", ["status"] = "ok" }, pts[0].Tags);
            // Baggage from an older SDK without a start: the step still moves on, without an end-to-end time.
            Downstream("/orders", null).Stop();
            Baggage.Current = default;
            Activity.Current = null;
            Assert.Empty(Elapsed());
        }
        Assert.Equal(("checkout", "create-order", "true"), Flow(exported[2]));
    }

    // Same cases in every SDK and the collector: a consumer and a root internal span enter steps; a nested internal or a client span doesn't.
    const string JobsMapJson = """
        {"flows": [{"id": "fulfilment", "name": "Fulfilment", "criticality": "important", "steps": [
          {"id": "ship", "name": "Ship", "match": [{"queue": "orders.paid"}]},
          {"id": "export", "name": "Export", "match": [{"spanName": "export-orders"}]}]}]}
        """;

    [Fact]
    public void FlowTaggingConsumersAndRootInternalSpansAreEntries()
    {
        Apply(RemoteConfig.Parse($$$"""{"map": {{{JobsMapJson}}}, "policies": {}, "defaultPolicy": {{{BackgroundPolicy}}}}"""));
        var (tp, exported) = Provider("worker");
        using (tp)
        {
            Activity.Current = null;
            var consumer = App.StartActivity("orders.paid process", ActivityKind.Consumer)!;
            consumer.SetTag("messaging.destination.name", "orders.paid");
            consumer.Stop();
            Activity.Current = null;
            App.StartActivity("export-orders", ActivityKind.Internal)!.Stop();
            Activity.Current = null;
            var main = App.StartActivity("main", ActivityKind.Internal)!;
            App.StartActivity("export-orders", ActivityKind.Internal)!.Stop();
            main.Stop();
            Activity.Current = null;
            App.StartActivity("export-orders", ActivityKind.Client)!.Stop();
            Activity.Current = null;
        }
        var got = exported.Select(a => (a.DisplayName, a.GetTagItem("business.step") as string, a.GetTagItem("business.entry") as string)).ToList();
        Assert.Equal(
            new List<(string, string?, string?)>
            {
                ("orders.paid process", "ship", "true"),
                ("export-orders", "export", "true"),
                ("export-orders", "export", "true"),
                ("main", null, null),
                ("export-orders", null, null),
            },
            got);
    }

    [Fact]
    public void NothingMatchedBeforeConfig()
    {
        var (tp, exported) = Provider();
        using (tp) Server("http.method", "POST", "http.target", "/checkout").Stop();
        Assert.Null(exported[0].GetTagItem("business.flow"));
    }

    sealed class CollectLogs : BaseProcessor<LogRecord>
    {
        public readonly List<(string? Body, Dictionary<string, string?> Attrs)> Out = [];
        public override void OnEnd(LogRecord r) =>
            Out.Add((r.FormattedMessage ?? r.Body, (r.Attributes ?? []).ToDictionary(kv => kv.Key, kv => kv.Value?.ToString())));
    }

    [Fact]
    public void LogPolicyLevelAndRedaction()
    {
        Apply(Config());
        var logs = new CollectLogs();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.AddProcessor(new PolicyLogProcessor(logs));
        }));
        var log = factory.CreateLogger("t");
        var (tp, _) = Provider();
        using (tp)
        {
            var root = Server("http.method", "POST", "http.target", "/checkout");
            log.LogDebug("dropped"); // checkout logs at info
            log.LogInformation("kept {user.email}", "a@b.c");
            root.Stop();
            Activity.Current = null;
            log.LogInformation("unmatched"); // the default policy logs at warn
            log.LogWarning("warned");
        }
        Assert.Equal(["kept a@b.c", "warned"], logs.Out.Select(l => l.Body));
        Assert.Equal("checkout", logs.Out[0].Attrs["business.flow"]);
        Assert.Equal("[redacted]", logs.Out[0].Attrs["user.email"]);
    }

    [Fact]
    public void TraceLlmCaptureOnlyWithPolicy()
    {
        var (tp, exported) = Provider();
        using (tp)
        {
            Apply(Config());
            using (var call = FlowhawkSdk.TraceLlm(new LlmRequest("anthropic", "claude-haiku-5-5") { Input = "hi" }))
                call.Record(new LlmResult { Output = "hello", InputTokens = 3, OutputTokens = 5 });
            Apply(RemoteConfig.Parse("""{"map": {"flows": []}, "defaultPolicy": {"flow": "d", "traces": {"sampleRate": 1}, "logs": {}, "llm": {"capturePrompts": true}}}"""));
            using (var call = FlowhawkSdk.TraceLlm(new LlmRequest("anthropic", "claude-haiku-5-5") { Input = "hi" }))
                call.Record(new LlmResult { Output = "hello", OutputTokens = 5, FinishReason = "end_turn" });
            using (var call = FlowhawkSdk.TraceLlm(new LlmRequest("anthropic", "m")))
                call.Fail(new InvalidOperationException("boom"));
        }
        Dictionary<string, string?> off = Tags(exported[0]), on = Tags(exported[1]), failed = Tags(exported[2]);
        Assert.Equal(ActivityKind.Client, exported[0].Kind);
        Assert.Equal("chat claude-haiku-5-5", exported[0].DisplayName);
        Assert.Equal("5", off["gen_ai.usage.output_tokens"]);
        Assert.False(off.ContainsKey("gen_ai.prompt"));
        Assert.Equal("hi", on["gen_ai.prompt"]);
        Assert.Equal("hello", on["gen_ai.completion"]);
        Assert.Equal("claude-haiku-5-5", on["gen_ai.response.model"]);
        Assert.Equal("InvalidOperationException", failed["error.type"]);
        Assert.Equal(ActivityStatusCode.Error, exported[2].Status);
    }

    [Fact]
    public void EntrySpansRecordDeltaStepHistogram()
    {
        Apply(Config());
        using var meter = new Meter("flowhawk-test-steps");
        var ins = FlowhawkSdk.MakeInstruments(meter);
        var metrics = new List<Metric>();
        using (var mp = OpenTelemetry.Sdk.CreateMeterProviderBuilder()
            .AddMeter(meter.Name)
            .AddView("business.step.duration", new ExplicitBucketHistogramConfiguration { Boundaries = FlowhawkSdk.StepBuckets })
            .AddInMemoryExporter(metrics, r => r.TemporalityPreference = MetricReaderTemporalityPreference.Delta)
            .Build()!)
        {
            var (tp, _) = Provider("web", ins);
            using (tp)
            {
                var s = Server("http.method", "POST", "http.target", "/checkout");
                s.SetStatus(ActivityStatusCode.Error);
                s.Stop();
            }
            mp.ForceFlush();
            var h = metrics.First(m => m.Name == "business.step.duration");
            Assert.Equal("ms", h.Unit);
            Assert.Equal(AggregationTemporality.Delta, h.Temporality);
            MetricPoint pt = default;
            foreach (ref readonly var p in h.GetMetricPoints()) pt = p;
            Assert.Equal(1, pt.GetHistogramCount());
            var bounds = new List<double>();
            foreach (var b in pt.GetHistogramBuckets()) bounds.Add(b.ExplicitBound);
            Assert.Equal(FlowhawkSdk.StepBuckets.Concat([double.PositiveInfinity]), bounds);
            var tags = new Dictionary<string, object?>();
            foreach (var t in pt.Tags) tags[t.Key] = t.Value;
            Assert.Equal(new Dictionary<string, object?> { ["business.flow"] = "checkout", ["business.step"] = "place-order", ["status"] = "error" }, tags);
            Assert.Equal(AggregationTemporality.Delta, metrics.First(m => m.Name == "business.step.requests").Temporality);
        }
    }

    [Fact]
    public void ARequestWhoseCallerDidNotSampleItStillCounts()
    {
        Apply(RemoteConfig.Parse($$$"""{"map": {{{MapJson}}}, "policies": {}, "defaultPolicy": {{{BackgroundPolicy.Replace("\"sampleRate\": 0,", "\"sampleRate\": 1,")}}}}"""));
        using var meter = new Meter("flowhawk-test-unsampled");
        var ins = FlowhawkSdk.MakeInstruments(meter);
        var metrics = new List<Metric>();
        using var mp = OpenTelemetry.Sdk.CreateMeterProviderBuilder().AddMeter(meter.Name)
            .AddInMemoryExporter(metrics, r => r.TemporalityPreference = MetricReaderTemporalityPreference.Delta).Build()!;
        var exported = new List<Activity>();
        using (var tp = OpenTelemetry.Sdk.CreateTracerProviderBuilder()
            .AddSource(App.Name)
            .SetSampler(FlowTagger.Sampler)
            .AddProcessor(new FlowTagger("web", () => ins))
            .AddProcessor(new TailSampler(new SimpleActivityExportProcessor(new OpenTelemetry.Exporter.InMemoryExporter<Activity>(exported))))
            .Build()!)
        {
            var parent = ActivityContext.Parse("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00", null);
            var s = Server("http.method", "POST", "http.target", "/checkout", parent);
            Assert.True(s.Recorded);
            s.Stop();
        }
        mp.ForceFlush();
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", Assert.Single(exported).TraceId.ToHexString());
        long count = 0;
        foreach (ref readonly var p in metrics.First(m => m.Name == "business.step.requests").GetMetricPoints()) count += p.GetSumLong();
        Assert.Equal(1, count);
    }

    [Fact]
    public void FailWhenFailsARunWithoutAnErrorStatus()
    {
        Apply(RemoteConfig.Parse($$$"""{"map": {{{MapJson.Replace("\"match\": [{\"route\": \"POST /checkout\"}]}", "\"match\": [{\"route\": \"POST /checkout\"}], \"failWhen\": [{\"http.response.status_code\": \"4*\"}]}")}}}, "policies": {"checkout": {{{CheckoutPolicy}}}}, "defaultPolicy": {{{BackgroundPolicy}}}}"""));
        Assert.NotNull(State.Config!.Map.Flows[0].Steps[0].FailWhen);
        Assert.Single(State.Config!.Map.Flows[0].Steps[0].FailWhen!);
        using var meter = new Meter("flowhawk-test-failwhen");
        var ins = FlowhawkSdk.MakeInstruments(meter);
        var metrics = new List<Metric>();
        using var mp = OpenTelemetry.Sdk.CreateMeterProviderBuilder().AddMeter(meter.Name)
            .AddInMemoryExporter(metrics, r => r.TemporalityPreference = MetricReaderTemporalityPreference.Delta).Build()!;
        var (tp, exported) = Provider("web", ins);
        using (tp)
        {
            var s = Server("http.method", "POST", "http.target", "/checkout");
            s.SetTag("http.response.status_code", 402);
            s.Stop();
        }
        mp.ForceFlush();
        MetricPoint pt = default;
        foreach (ref readonly var p in metrics.First(m => m.Name == "business.step.requests").GetMetricPoints()) pt = p;
        var tags = new Dictionary<string, object?>();
        foreach (var t in pt.Tags) tags[t.Key] = t.Value;
        Assert.Equal("error", tags["status"]);
        Assert.Equal(ActivityStatusCode.Error, exported.Single().Status);
        Assert.Equal("failed by the step's failWhen rule", exported.Single().StatusDescription);
    }

    /// <summary>A local HTTP server; handle returns the body, or null for a 401.</summary>
    static (HttpListener, string) Serve(Func<HttpListenerRequest, string?> handle, List<string> seen)
    {
        for (var port = 18500; ; port++)
        {
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { l.Start(); }
            catch (HttpListenerException) { continue; }
            _ = Task.Run(async () =>
            {
                while (l.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await l.GetContextAsync(); }
                    catch { return; }
                    using (var r = new StreamReader(ctx.Request.InputStream)) await r.ReadToEndAsync();
                    lock (seen) seen.Add($"{ctx.Request.Url!.AbsolutePath} {ctx.Request.Headers["authorization"]}");
                    var body = handle(ctx.Request);
                    if (body is null) ctx.Response.StatusCode = 401;
                    else
                    {
                        var b = Encoding.UTF8.GetBytes(body);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(b);
                    }
                    ctx.Response.Close();
                }
            });
            return (l, $"http://127.0.0.1:{port}");
        }
    }

    [Fact]
    public async Task ControlClientSendsTheIngestKeyAsBearerToken()
    {
        var seen = new List<string>();
        var cfg = $$"""{"map": {{MapJson}}, "policies": {}, "defaultPolicy": {{BackgroundPolicy}}}""";
        var (srv, url) = Serve(r => r.Headers["authorization"] == "Bearer wrong" ? null
            : $$$"""{"instance_uid": "x", "poll_interval_s": 60, "remote_config": {"config_hash": "abc", "config": {{{cfg}}}}}""", seen);
        using (srv)
        {
            var c = new ControlClient(url, "shop", null, "flowhawk_ingest_abc");
            Assert.Equal(60, await c.PollAsync());
            Assert.Equal("abc", State.Applied!.Hash);
            Assert.Equal("APPLIED", (string?)c.Status!["status"]);
            Assert.Equal(60, await new ControlClient(url, "shop", null, null).PollAsync());
            var e = await Assert.ThrowsAsync<HttpRequestException>(() => new ControlClient(url, "shop", null, "wrong").PollAsync());
            Assert.Contains("ingest key was rejected", e.Message);
        }
        Assert.Equal(["/v1/opamp Bearer flowhawk_ingest_abc", "/v1/opamp ", "/v1/opamp Bearer wrong"], seen);
    }

    [Fact]
    public async Task ControlClientKeepsPreviousConfigOnInvalidOne()
    {
        Apply(Config());
        var (srv, url) = Serve(_ => """{"remote_config": {"config_hash": "bad", "config": {"map": {"flows": []}}}}""", []);
        using (srv)
        {
            var c = new ControlClient(url, "shop", null, null);
            await c.PollAsync();
            Assert.Equal("h", State.Applied!.Hash);
            Assert.Equal("FAILED", (string?)c.Status!["status"]);
        }
    }

    static RemoteConfig MetricsConfig(bool custom)
    {
        var pol = $$$"""{"flow": "checkout", "traces": {"sampleRate": 0.25}, "logs": {}, "metrics": {"enabled": true, "custom": {{{(custom ? "true" : "false")}}}}}""";
        return RemoteConfig.Parse($$$"""
            {"map": {"flows": []}, "policies": {"checkout": {{{pol}}}}, "defaultPolicy": {{{pol.Replace("\"flow\": \"checkout\"", "\"flow\": \"default\"")}}},
             "metrics": {"runtime": "off", "services": {"orders": {"runtime": "full"}}, "keep": {"orders.placed": ["plan"]}, "drop": ["queue.gone"]}}
            """);
    }

    [Fact]
    public void AppMetricsCarryFlowAndKeepOnlyDeclaredLabels()
    {
        var c = MetricsConfig(true);
        var fs = new FlowStep("checkout", "place-order");
        Assert.Equal(
            new Dictionary<string, object?> { ["plan"] = "team", ["business.flow"] = "checkout", ["business.step"] = "place-order" },
            AppMetrics.PointLabels("orders.placed", new Dictionary<string, object?> { ["plan"] = "team", ["user_id"] = "u1" }, fs, c));
        Assert.Equal(new Dictionary<string, object?> { ["queue"] = "emails" }, AppMetrics.PointLabels("queue.depth", new Dictionary<string, object?> { ["queue"] = "emails" }, null, c));
        Assert.Equal(new Dictionary<string, object?> { ["business.flow"] = "payouts" }, AppMetrics.PointLabels("x", new Dictionary<string, object?> { ["business.flow"] = "payouts" }, fs, c));
        Assert.Null(AppMetrics.PointLabels("orders.placed", new Dictionary<string, object?> { ["plan"] = "team" }, fs, MetricsConfig(false)));
        Assert.Null(AppMetrics.PointLabels("queue.gone", null, null, c));
    }

    [Fact]
    public void RuntimeLevelDefaults()
    {
        var c = MetricsConfig(true);
        Assert.Equal("full", c.RuntimeLevel("orders"));
        Assert.Equal("off", c.RuntimeLevel("web"));
    }

    [Fact]
    public void DatabaseSpansGetCodeLocation()
    {
        var (tp, exported) = Provider("svc");
        using (tp)
            App.StartActivity("SELECT", ActivityKind.Client, default(ActivityContext), new ActivityTagsCollection { ["db.system"] = "postgresql" })!.Stop();
        var t = Tags(exported[0]);
        Assert.EndsWith("SdkTests.cs", t["code.file.path"]);
        Assert.Contains("SdkTests.cs:", t["code.stacktrace"]);
        var frames = new List<FlowTagger.CodeFrame> { new("Data/Db.cs", 42), new("Orders/Repo.cs", 12) };
        FlowTagger.SetCodeSkip(["Data/Db.cs"]);
        Assert.Equal(frames[1], FlowTagger.PickFrame(frames));
        FlowTagger.SetCodeSkip(["Data/", "Orders/"]);
        Assert.Equal(frames[0], FlowTagger.PickFrame(frames));
    }

    [Fact]
    public void SqlCommentTags()
    {
        SqlComment.Set(true, "orders");
        var (tp, _) = Provider("orders");
        using (tp)
        {
            Activity At(string traceId)
            {
                var parent = new ActivityContext(ActivityTraceId.CreateFromString(traceId), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, isRemote: true);
                return App.StartActivity("handler", ActivityKind.Internal, parent, new ActivityTagsCollection { ["business.flow"] = "checkout", ["business.step"] = "pay it" })!;
            }
            var high = At(High);
            // No config yet: every trace is kept, so every query carries its traceparent.
            Assert.Equal($"/*flow='checkout',service='orders',step='pay%20it',traceparent='00-{High}-{high.SpanId}-01'*/", SqlComment.Comment(high));
            Apply(Config()); // checkout keeps 25% of traces
            Assert.Equal("/*flow='checkout',service='orders',step='pay%20it'*/", SqlComment.Comment(high));
            var low = At(Low);
            Assert.Contains($"traceparent='00-{Low}-", SqlComment.Comment(low));
            Assert.Equal("SELECT 1 /*flow='checkout',service='orders',step='pay%20it'*/;", SqlComment.Tag("SELECT 1;", high));
            Assert.Equal("SELECT 1 /*flow='x'*/", SqlComment.Tag("SELECT 1 /*flow='x'*/", high));
            Assert.Equal("SELECT 1", SqlComment.Tag("SELECT 1", null)); // outside a flow
            Assert.Equal("a%20b\\'c%C3%A9", SqlComment.Enc("a b'c\u00e9"));
            SqlComment.Set(false, "orders");
            Assert.Equal("SELECT 1", SqlComment.Tag("SELECT 1", high));
            low.Stop();
            high.Stop();
        }
    }

    [Fact]
    public async Task WithStepTagsAnEntryAndRethrows()
    {
        Apply(Config());
        var (tp, exported) = Provider();
        using (tp)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => FlowhawkSdk.WithStep("payouts", "run-batch", async () =>
            {
                await Task.Yield();
                Assert.Equal("run-batch", FlowhawkSdk.CurrentFlow?.Step);
                throw new InvalidOperationException("boom");
            }));
        }
        Assert.Equal(("payouts", "run-batch", "true"), Flow(exported[0]));
        Assert.Equal(ActivityStatusCode.Error, exported[0].Status);
    }

    [Fact]
    public async Task InitExportsWithTheIngestKey()
    {
        var seen = new List<string>();
        var (srv, url) = Serve(_ => """{"poll_interval_s": 60}""", seen);
        using (srv)
        {
            using (var h = FlowhawkSdk.Init(new FlowhawkOptions { Service = "shop", Endpoint = url, ControlUrl = url, ApiKey = "flowhawk_ingest_abc" }))
            {
                using (var s = LlmCall.Source.StartActivity("work"))
                {
                    FlowhawkSdk.Count("orders.placed", 1, new Dictionary<string, object?> { ["plan"] = "team" });
                    h.LoggerFactory.CreateLogger("t").LogWarning("hello");
                }
                await Task.Delay(300); // the first control poll
            }
        }
        foreach (var p in new[] { "/v1/traces", "/v1/metrics", "/v1/logs", "/v1/opamp" })
            lock (seen) Assert.Contains($"{p} Bearer flowhawk_ingest_abc", seen);
    }

    [Theory]
    [InlineData("https://api.flowhawk.dev")]
    [InlineData("http://localhost:4000")]
    [InlineData("http://127.0.0.1:4000")]
    [InlineData("http://[::1]:4000")]
    [InlineData("http://api.localhost")]
    public void IngestKeyMayGoToHttpsOrThisMachine(string url) => Assert.Null(ControlClient.InsecureControlUrl(url, "flowhawk_ingest_abc", false));

    [Theory]
    [InlineData("https://ingest.flowhawk.dev")]
    [InlineData("http://localhost:4318")]
    [InlineData("http://127.0.0.1:4318")]
    [InlineData("http://[::1]:4318")]
    public void TelemetryToHttpsOrThisMachineDoesNotWarn(string url) => Assert.Null(ControlClient.PlainHttpKeyWarning(url, "flowhawk_ingest_abc", false));

    [Fact]
    public void TelemetryOverPlainHttpToAnotherMachineWarns()
    {
        Assert.StartsWith("sending the ingest key to http://otel-collector:4318 over plain http", ControlClient.PlainHttpKeyWarning("http://otel-collector:4318", "flowhawk_ingest_abc", false));
        Assert.Null(ControlClient.PlainHttpKeyWarning("http://otel-collector:4318", "flowhawk_ingest_abc", true));
        Assert.Null(ControlClient.PlainHttpKeyWarning("http://otel-collector:4318", null, false));
    }

    [Fact]
    public void IngestKeyNeverGoesOverPlainHttpToAnotherMachine()
    {
        Assert.Contains("refusing to send the ingest key to http://api.flowhawk.dev", ControlClient.InsecureControlUrl("http://api.flowhawk.dev", "flowhawk_ingest_abc", false));
        Assert.Null(ControlClient.InsecureControlUrl("http://api:4000", "flowhawk_ingest_abc", true));
        Assert.Null(ControlClient.InsecureControlUrl("http://api:4000", null, false));
    }

    [Fact]
    public void MatchVectorsSharedWithEverySdk()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "packages", "schema", "match-vectors.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "packages", "schema", "match-vectors.json")));
        var root = doc.RootElement;
        var map = RemoteConfig.ParseMap(root.GetProperty("map"));
        string? S(System.Text.Json.JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        foreach (var c in root.GetProperty("match").EnumerateArray())
        {
            var f = c.GetProperty("facts");
            var attrs = new Dictionary<string, string>();
            if (f.TryGetProperty("attributes", out var a)) foreach (var p in a.EnumerateObject()) attrs[p.Name] = p.Value.GetString()!;
            var got = Match.MatchStep(map, new SpanFacts(S(f, "service")!, S(f, "method"), S(f, "path"), S(f, "spanName"), S(f, "queue"), attrs), c.GetProperty("inner").GetBoolean());
            var want = c.GetProperty("expect");
            if (want.ValueKind == System.Text.Json.JsonValueKind.Null) Assert.Null(got);
            else Assert.Equal(new FlowStep(S(want, "flow")!, S(want, "step")!), got);
        }
        foreach (var c in root.GetProperty("entry").EnumerateArray())
            Assert.Equal(S(c, "expect"), Match.EntryMatch(S(c, "kind")!, c.GetProperty("hasParent").GetBoolean()));
        foreach (var c in root.GetProperty("glob").EnumerateArray())
            Assert.Equal(c.GetProperty("expect").GetBoolean(), Match.GlobMatch(S(c, "pattern")!, S(c, "value")));
        Assert.NotEmpty(root.GetProperty("handoff").EnumerateArray());
        foreach (var c in root.GetProperty("handoff").EnumerateArray())
        {
            var f = c.GetProperty("facts");
            var inh = c.GetProperty("inherited");
            var got = Match.HandoffStep(map, new FlowStep(S(inh, "flow")!, S(inh, "step")!), S(c, "kind")!,
                new SpanFacts(S(f, "service")!, S(f, "method"), S(f, "path"), S(f, "spanName"), S(f, "queue"), new Dictionary<string, string>()));
            var want = c.GetProperty("expect");
            if (want.ValueKind == System.Text.Json.JsonValueKind.Null) Assert.Null(got);
            else Assert.Equal(new FlowStep(S(want, "flow")!, S(want, "step")!), got);
        }
        foreach (var c in root.GetProperty("flowStart").EnumerateArray())
        {
            var want = c.GetProperty("expect");
            long? expected = want.ValueKind == System.Text.Json.JsonValueKind.Null ? null : want.GetInt64();
            Assert.Equal(expected, Match.ParseFlowStart(S(c, "value"), c.GetProperty("now").GetInt64()));
        }
        foreach (var c in root.GetProperty("failed").EnumerateArray())
        {
            var attrs = new Dictionary<string, string>();
            foreach (var p in c.GetProperty("attributes").EnumerateObject()) attrs[p.Name] = p.Value.GetString()!;
            Assert.Equal(c.GetProperty("expect").GetBoolean(), Match.StepFailed(map, new FlowStep(S(c, "flow")!, S(c, "step")!), attrs, c.GetProperty("error").GetBoolean()));
        }
    }

    [Fact]
    public void SentryTraceContinuesTheTraceAndTraceparentWins()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "packages", "schema", "sentry-trace-vectors.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "packages", "schema", "sentry-trace-vectors.json")));
        var vectors = doc.RootElement.GetProperty("vectors").EnumerateArray().Select(v => (
            Header: v.GetProperty("header").GetString()!,
            TraceId: v.GetProperty("traceId").ValueKind == System.Text.Json.JsonValueKind.Null ? null : v.GetProperty("traceId").GetString(),
            SpanId: v.GetProperty("spanId").ValueKind == System.Text.Json.JsonValueKind.Null ? null : v.GetProperty("spanId").GetString())).ToList();
        foreach (var v in vectors)
        {
            var got = SentryTracePropagator.Parse(v.Header);
            if (v.TraceId is null) Assert.Null(got);
            else Assert.Equal((v.TraceId!, v.SpanId!), got!.Value);
        }
        var p = new OpenTelemetry.Context.Propagation.CompositeTextMapPropagator(
            [new OpenTelemetry.Context.Propagation.TraceContextPropagator(), new SentryTracePropagator(), new BusinessBaggagePropagator()]);
        IEnumerable<string>? Get(Dictionary<string, string> c, string k) => c.TryGetValue(k, out var v) ? [v] : null;
        var ctx = p.Extract(default, new Dictionary<string, string> { ["sentry-trace"] = vectors[1].Header, ["baggage"] = "sentry-trace_id=x" }, Get).ActivityContext;
        Assert.Equal(vectors[1].TraceId, ctx.TraceId.ToHexString());
        Assert.Equal(vectors[1].SpanId, ctx.SpanId.ToHexString());
        Assert.Equal(ActivityTraceFlags.Recorded, ctx.TraceFlags); // the app sent -0: our sampling decides
        Assert.True(ctx.IsRemote);
        var both = p.Extract(default, new Dictionary<string, string>
        {
            ["sentry-trace"] = vectors[0].Header,
            ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        }, Get).ActivityContext;
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", both.TraceId.ToHexString());
        Assert.Equal(default(ActivityTraceId), p.Extract(default, new Dictionary<string, string> { ["sentry-trace"] = "nope" }, Get).ActivityContext.TraceId);
    }

    // Libraries that trace themselves (Npgsql, MySqlConnector, MassTransit, RabbitMQ, the Azure SDK) are exported with
    // no extra setup, and SQL Server, EF Core and gRPC client instrumentation are registered.
    [Fact]
    public void LibraryActivitySourcesAndDatabaseInstrumentationAreOn()
    {
        var exported = new List<Activity>();
        using (var tp = OpenTelemetry.Sdk.CreateTracerProviderBuilder()
                   .AddFlowhawk(new FlowhawkOptions { Service = "orders", Endpoint = "http://127.0.0.1:9" })
                   .AddInMemoryExporter(exported)
                   .Build())
        {
            using var npgsql = new ActivitySource("Npgsql");
            using var rabbit = new ActivitySource("RabbitMQ.Client.Subscriber");
            using var unknown = new ActivitySource("Some.Other.Library");
            using (var a = npgsql.StartActivity("SELECT shop", ActivityKind.Client)) a?.SetTag("db.system.name", "postgresql");
            using (rabbit.StartActivity("orders receive", ActivityKind.Consumer)) { }
            using (unknown.StartActivity("ignored")) { }
        }
        Assert.Contains(exported, a => a.Source.Name == "Npgsql" && a.GetTagItem("code.file.path") is not null);
        Assert.Contains(exported, a => a.Source.Name == "RabbitMQ.Client.Subscriber");
        Assert.DoesNotContain(exported, a => a.Source.Name == "Some.Other.Library");
        Assert.True(AppContext.TryGetSwitch("Azure.Experimental.EnableActivitySource", out var azure) && azure);
    }

    // Redis commands become spans with no setup beyond handing over a connection that isn't in DI. Needs
    // redis-server on the PATH; skipped without it.
    [Fact]
    public void RedisCommandsAreTraced()
    {
        var server = StartRedis();
        if (server is null) return;
        using var _ = server.Value.Process;
        var exported = new List<Activity>();
        using var redis = FlowhawkSdk.TraceRedis(StackExchange.Redis.ConnectionMultiplexer.Connect($"127.0.0.1:{server.Value.Port}"));
        using (var tp = OpenTelemetry.Sdk.CreateTracerProviderBuilder()
                   .AddFlowhawk(new FlowhawkOptions { Service = "orders", Endpoint = "http://127.0.0.1:9" })
                   .AddInMemoryExporter(exported)
                   .Build())
        {
            var db = redis.GetDatabase();
            db.StringSet("cart:7", "3");
            Assert.Equal("3", (string?)db.StringGet("cart:7"));
            Thread.Sleep(200);
            tp.ForceFlush();
        }
        var get = Assert.Single(exported, a => a.DisplayName == "GET");
        Assert.Equal(ActivityKind.Client, get.Kind);
        Assert.Equal("redis", get.GetTagItem("db.system") ?? get.GetTagItem("db.system.name"));
        server.Value.Process.Kill();
    }

    static (System.Diagnostics.Process Process, int Port)? StartRedis()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        try
        {
            var p = System.Diagnostics.Process.Start(new ProcessStartInfo("redis-server", $"--port {port} --save \"\" --appendonly no")
            { RedirectStandardOutput = true, UseShellExecute = false });
            if (p is null) return null;
            for (var i = 0; i < 50; i++)
            {
                try
                {
                    using var c = new System.Net.Sockets.TcpClient("127.0.0.1", port);
                    return (p, port);
                }
                catch (System.Net.Sockets.SocketException)
                {
                    Thread.Sleep(100);
                }
            }
            p.Kill();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // redis-server isn't installed
        }
        return null;
    }

    [Fact]
    public void UnhandledExceptionIsACriticalLogWithItsStackAndMechanism()
    {
        Apply(null);
        var logs = new CollectLogs();
        var flushed = 0;
        using var factory = LoggerFactory.Create(b => b.AddOpenTelemetry(o => o.AddProcessor(new PolicyLogProcessor(logs))));
        using var u = UnhandledExceptions.Install(factory, () => flushed++);
        try { throw new InvalidOperationException("ledger closed"); }
        catch (Exception e) { u.Report(e); }
        Assert.Equal(1, flushed);
        var (body, attrs) = Assert.Single(logs.Out);
        Assert.Equal("Uncaught System.InvalidOperationException: ledger closed", body);
        Assert.Equal("uncaught exception", attrs["error.mechanism"]);
    }
}
