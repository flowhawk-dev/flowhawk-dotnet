// Flowhawk for .NET: the OpenTelemetry .NET SDK plus business-flow tagging and remote-controlled
// collection; the .NET twin of @flowhawk/sdk-node and flowhawk-sdk (Python).
//
// ASP.NET Core and other hosted apps:
//   builder.Services.AddFlowhawk(o => o.Service = "orders");
// Anything else, first thing in Main:
//   using var flowhawk = FlowhawkSdk.Init(new FlowhawkOptions { Service = "orders" });
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Flowhawk.Sdk;

/// <summary>Options for Flowhawk; every one has an environment default.</summary>
public sealed class FlowhawkOptions
{
    /// <summary>Default OTEL_SERVICE_NAME.</summary>
    public string? Service { get; set; }
    /// <summary>Default FLOWHAWK_SERVICE_VERSION or 0.0.0.</summary>
    public string? Version { get; set; }
    /// <summary>Default FLOWHAWK_ENVIRONMENT, then ASPNETCORE_ENVIRONMENT/DOTNET_ENVIRONMENT, or development.</summary>
    public string? Environment { get; set; }
    /// <summary>OTLP HTTP base URL; default OTEL_EXPORTER_OTLP_ENDPOINT or http://localhost:4318.</summary>
    public string? Endpoint { get; set; }
    /// <summary>Control plane base URL; default FLOWHAWK_CONTROL_URL or http://localhost:4000.</summary>
    public string? ControlUrl { get; set; }
    /// <summary>Workspace ingest key, sent as the bearer token on OTLP exports and /v1/opamp; default FLOWHAWK_API_KEY.</summary>
    public string? ApiKey { get; set; }
    /// <summary>Path fragments of your own query helpers, skipped when recording where a query is called; default FLOWHAWK_CODE_SKIP.</summary>
    public IList<string>? CodeSkip { get; set; }
    /// <summary>SQL comment tags from FlowhawkSdk.TagSql (flow, step, service, and traceparent on sampled traces); default on, FLOWHAWK_SQL_COMMENTS=off turns them off.</summary>
    public bool? SqlComments { get; set; }

    static string? Env(string k) => System.Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : null;

    private static int plainHttpWarned;

    internal FlowhawkOptions Resolved()
    {
        var o = ResolvedValues();
        var plain = ControlClient.PlainHttpKeyWarning(o.Endpoint!, o.ApiKey, Env("FLOWHAWK_ALLOW_INSECURE_CONTROL_URL") == "true");
        if (plain != null && Interlocked.Exchange(ref plainHttpWarned, 1) == 0) Console.Error.WriteLine($"[flowhawk-sdk] {plain}");
        return o;
    }

    private FlowhawkOptions ResolvedValues() => new()
    {
        Service = Service ?? Env("OTEL_SERVICE_NAME") ?? "unknown_service:dotnet",
        Version = Version ?? Env("FLOWHAWK_SERVICE_VERSION") ?? "0.0.0",
        Environment = Environment ?? Env("FLOWHAWK_ENVIRONMENT") ?? Env("ASPNETCORE_ENVIRONMENT") ?? Env("DOTNET_ENVIRONMENT") ?? "development",
        Endpoint = (Endpoint ?? Env("OTEL_EXPORTER_OTLP_ENDPOINT") ?? "http://localhost:4318").TrimEnd('/'),
        ControlUrl = ControlUrl ?? Env("FLOWHAWK_CONTROL_URL") ?? "http://localhost:4000",
        ApiKey = ApiKey ?? Env("FLOWHAWK_API_KEY"),
        CodeSkip = CodeSkip ?? (Env("FLOWHAWK_CODE_SKIP") ?? "").Split(','),
        SqlComments = SqlComments ?? Env("FLOWHAWK_SQL_COMMENTS") != "off",
    };

    internal OtlpExporterOptions Otlp(string signal) => new()
    {
        Endpoint = new Uri($"{Endpoint}/v1/{signal}"),
        Protocol = OtlpExportProtocol.HttpProtobuf,
        Headers = string.IsNullOrEmpty(ApiKey) ? null : $"Authorization=Bearer {ApiKey}",
    };
}

/// <summary>What Init started; dispose it to flush and stop telemetry.</summary>
public sealed class FlowhawkHandle : IDisposable
{
    internal TracerProvider? Tracer;
    internal MeterProvider? Meters;
    internal ILoggerFactory? Logs;
    internal FlowhawkRuntime? Runtime;

    /// <summary>Creates ILoggers whose records go to Flowhawk.</summary>
    public ILoggerFactory LoggerFactory => Logs!;

    public void Dispose()
    {
        Runtime?.Dispose();
        Tracer?.Dispose();
        Meters?.Dispose();
        Logs?.Dispose();
    }
}

/// <summary>The control client and runtime metrics, started with the app and stopped with it.</summary>
internal sealed class FlowhawkRuntime(FlowhawkOptions o, ILoggerFactory? logs, Action? flushLogs) : IHostedService, IDisposable
{
    ControlClient? control;
    Meter? runtime;
    UnhandledExceptions? unhandled;

    internal void Start()
    {
        if (control is not null) return;
        if (logs is not null) unhandled = UnhandledExceptions.Install(logs, flushLogs);
        FlowTagger.SetCodeSkip(o.CodeSkip ?? []);
        SqlComment.Set(o.SqlComments ?? true, o.Service!);
        runtime = RuntimeMetrics.Start(o.Service!);
        control = new ControlClient(o.ControlUrl!, o.Service!, o.Version, o.ApiKey);
        control.Start();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        control?.Dispose();
        control = null;
        unhandled?.Dispose();
        unhandled = null;
        runtime?.Dispose();
        runtime = null;
    }
}

public static class FlowhawkSdk
{
    internal const string SdkSource = "flowhawk-sdk";

    /// <summary>Fine buckets so the platform's p95 from business.step.duration is close to the true one (same as the other SDKs).</summary>
    internal static readonly double[] StepBuckets = [2, 5, 10, 15, 25, 40, 60, 80, 100, 150, 200, 300, 400, 500, 750, 1000, 1500, 2000, 3000, 4000, 5000, 7500, 10000, 20000, 30000, 60000, 120000, 300000, 600000, 1800000, 3600000, 7200000, 14400000, 43200000, 86400000];

    static readonly Meter StepMeter = new(SdkSource);
    static readonly StepInstruments Steps = MakeInstruments(StepMeter);

    internal static StepInstruments MakeInstruments(Meter m) => new(
        m.CreateHistogram<double>("business.step.duration", "ms", "Duration of business step entries"),
        m.CreateCounter<long>("business.step.requests", null, "Business step entries"),
        // A step entry that continued a flow from another service or a queue: the time since the flow's first step started.
        m.CreateHistogram<double>("business.flow.elapsed", "ms", "Time from a flow's start to the end of a later step"));

    internal static ResourceBuilder Resource(this ResourceBuilder b, FlowhawkOptions o) =>
        b.AddService(o.Service!, serviceVersion: o.Version)
            .AddAttributes([new("deployment.environment", o.Environment!), new("host.name", System.Environment.MachineName)])
            .AddEnvironmentVariableDetector(); // OTEL_RESOURCE_ATTRIBUTES still wins

    static void Propagation() =>
        // Sentry after traceparent: .NET propagators keep a context already extracted, so a traceparent sent too wins.
        OpenTelemetry.Sdk.SetDefaultTextMapPropagator(new CompositeTextMapPropagator([new TraceContextPropagator(), new SentryTracePropagator(), new BusinessBaggagePropagator()]));

    /// <summary>Libraries that trace themselves through an ActivitySource, picked up when the app uses them: Npgsql
    /// (PostgreSQL), MySqlConnector, MassTransit, RabbitMQ.Client 7, NServiceBus, the Elasticsearch client, Hangfire and
    /// the Azure SDK (Service Bus, Event Hubs, Storage, Cosmos DB).</summary>
    internal static readonly string[] LibrarySources =
    [
        "Npgsql", "MySqlConnector", "MassTransit", "RabbitMQ.Client.*", "NServiceBus.Core", "Elastic.Transport",
        "Elastic.Clients.Elasticsearch.*", "Hangfire", "Azure.*",
    ];

    /// <summary>Tagging, tail sampling and export for traces, plus instrumentation of ASP.NET Core (spans named by route,
    /// exceptions recorded), HttpClient, SQL Server (SqlClient), Entity Framework Core, gRPC clients, Redis
    /// (StackExchange.Redis) and the libraries in LibrarySources.</summary>
    public static TracerProviderBuilder AddFlowhawk(this TracerProviderBuilder b, FlowhawkOptions options)
    {
        var o = options.Resolved();
        // The Azure SDK only creates activities with this switch on.
        AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);
        return b.AddSource(SdkSource)
            .AddSource(LibrarySources)
            .AddAspNetCoreInstrumentation(a => a.RecordException = true)
            .AddHttpClientInstrumentation(h => h.RecordException = true)
            .AddSqlClientInstrumentation(q => q.RecordException = true)
            .AddEntityFrameworkCoreInstrumentation()
            .AddGrpcClientInstrumentation()
            // Redis: the connection in DI, and any added with TraceRedis.
            .AddRedisInstrumentation(r => r.SetVerboseDatabaseStatements = false)
            .ConfigureRedisInstrumentation(RedisTracing.Attach)
            // Record every request, even when the caller didn't sample it; the tail sampler decides what is kept.
            .SetSampler(FlowTagger.Sampler)
            // Tagging runs first so the tail decision sees business.flow.
            .AddProcessor(new FlowTagger(o.Service!, () => Steps))
            .AddProcessor(new TailSampler(new BatchActivityExportProcessor(new OtlpTraceExporter(o.Otlp("traces")))));
    }

    /// <summary>Step, app and runtime metrics with delta temporality.</summary>
    public static MeterProviderBuilder AddFlowhawk(this MeterProviderBuilder b, FlowhawkOptions options)
    {
        var o = options.Resolved();
        // Delta temporality: each export carries only its interval, so the platform's rollups can sum rows.
        var reader = new PeriodicExportingMetricReader(new OtlpMetricExporter(o.Otlp("metrics")), 15_000) { TemporalityPreference = MetricReaderTemporalityPreference.Delta };
        return b.AddMeter(SdkSource, AppMetrics.MeterName, RuntimeMetrics.MeterName, "Npgsql", "MySqlConnector")
            .AddView("business.step.duration", new ExplicitBucketHistogramConfiguration { Boundaries = StepBuckets })
            .AddView("business.flow.elapsed", new ExplicitBucketHistogramConfiguration { Boundaries = StepBuckets })
            .AddReader(reader);
    }

    /// <summary>ILogger records, filtered and tagged by the flow's policy.</summary>
    public static OpenTelemetryLoggerOptions AddFlowhawk(this OpenTelemetryLoggerOptions l, FlowhawkOptions options)
    {
        var o = options.Resolved();
        l.IncludeFormattedMessage = true;
        l.AddProcessor(new PolicyLogProcessor(new BatchLogRecordExportProcessor(new OtlpLogExporter(o.Otlp("logs")))));
        return l;
    }

    /// <summary>Adds Flowhawk to a hosted app (ASP.NET Core, worker): traces, metrics, logs and remote control.</summary>
    public static IServiceCollection AddFlowhawk(this IServiceCollection services, Action<FlowhawkOptions>? configure = null)
    {
        var options = new FlowhawkOptions();
        configure?.Invoke(options);
        var o = options.Resolved();
        Propagation();
        services.AddOpenTelemetry()
            .ConfigureResource(r => r.Resource(o))
            .WithTracing(t => t.AddFlowhawk(o))
            .WithMetrics(m => m.AddFlowhawk(o))
            .WithLogging(_ => { }, l => l.AddFlowhawk(o));
        services.AddSingleton(sp => new FlowhawkRuntime(o, sp.GetService<ILoggerFactory>(), () => sp.GetService<LoggerProvider>()?.ForceFlush(3000)));
        services.AddHostedService(sp => sp.GetRequiredService<FlowhawkRuntime>());
        return services;
    }

    /// <summary>Starts traces, metrics, logs and remote control outside a host. Dispose the handle to flush and stop.</summary>
    public static FlowhawkHandle Init(FlowhawkOptions options)
    {
        var o = options.Resolved();
        Propagation();
        var resource = ResourceBuilder.CreateDefault().Resource(o);
        var h = new FlowhawkHandle
        {
            Tracer = OpenTelemetry.Sdk.CreateTracerProviderBuilder().SetResourceBuilder(resource).AddFlowhawk(o).Build(),
            Meters = OpenTelemetry.Sdk.CreateMeterProviderBuilder().SetResourceBuilder(resource).AddFlowhawk(o).Build(),
            Logs = LoggerFactory.Create(b => b.AddOpenTelemetry(l =>
            {
                l.SetResourceBuilder(resource);
                l.AddFlowhawk(o);
            })),
        };
        // The process ends after an unhandled exception: disposing the factory sends what it holds.
        h.Runtime = new FlowhawkRuntime(o, h.Logs, () => h.Logs.Dispose());
        h.Runtime.Start();
        return h;
    }

    /// <summary>Appends SQL comment tags (flow, step, service, and traceparent on sampled traces) to a query, for the
    /// collector's database load by flow: <c>cmd.CommandText = FlowhawkSdk.TagSql("SELECT ...")</c>. Leaves a query
    /// that already has tags alone.</summary>
    public static string TagSql(string sql) => SqlComment.Tag(sql, Activity.Current);

    /// <summary>The SQL comment for the current request, or "" outside a flow and trace.</summary>
    public static string SqlCommentText => SqlComment.Comment(Activity.Current);

    /// <summary>Traces a Redis connection that isn't registered in DI (one registered there is traced already), for
    /// example with <see cref="Init"/>: <c>FlowhawkSdk.TraceRedis(ConnectionMultiplexer.Connect("localhost"))</c>.
    /// Returns the connection.</summary>
    public static T TraceRedis<T>(T connection) where T : StackExchange.Redis.IConnectionMultiplexer
    {
        RedisTracing.Add(connection);
        return connection;
    }

    /// <summary>The remote config currently applied, or null before the first one arrives.</summary>
    public static RemoteConfig? CurrentConfig => State.Config;

    /// <summary>The business flow and step of the current request, or null.</summary>
    public static FlowStep? CurrentFlow => FlowTagger.Current;

    /// <summary>
    /// Runs a background job (queue consumer, scheduled task) as a business step entry: a new root span with
    /// business.* set. An exception marks the span as an error and is rethrown.
    /// </summary>
    public static async Task<T> WithStep<T>(string flow, string step, Func<Task<T>> fn)
    {
        var previous = Activity.Current;
        Activity.Current = null;
        using var span = LlmCall.Source.StartActivity(step, ActivityKind.Internal, default(ActivityContext),
            new ActivityTagsCollection { [FlowTagger.FlowKey] = flow, [FlowTagger.StepKey] = step, [FlowTagger.EntryKey] = "true" });
        try
        {
            return await fn().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            span?.AddException(e);
            span?.SetStatus(ActivityStatusCode.Error, e.Message);
            throw;
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    /// <summary>The attribute SetCustomer writes.</summary>
    public const string CustomerKey = "user.id";

    /// <summary>
    /// Names the customer the running request is for (a user, an account, a tenant: whatever your app calls one), as
    /// user.id on the request's span. Their page then lists this request, and an issue counts them among the people
    /// it hit. Send an id, not an email address or a name. False when no request is running or the id is empty.
    /// </summary>
    public static bool SetCustomer(string? id)
    {
        var cid = id?.Trim() ?? "";
        var active = Activity.Current;
        var span = FlowTagger.RequestActivity(active);
        if (span is null || cid.Length == 0) return false;
        span.SetTag(CustomerKey, cid);
        if (active is not null && !ReferenceEquals(active, span) && active.IsAllDataRequested) active.SetTag(CustomerKey, cid);
        return true;
    }

    /// <summary>
    /// Records an exception your code caught and handled (so nothing rethrew it) on the running request: it becomes
    /// an issue with its stack trace, and the request counts as failed. False when no request is running.
    /// </summary>
    public static bool RecordError(Exception? error)
    {
        var span = FlowTagger.RequestActivity(Activity.Current);
        if (span is null || error is null) return false;
        span.AddException(error);
        span.SetStatus(ActivityStatusCode.Error, error.Message);
        return true;
    }

    public static Task WithStep(string flow, string step, Func<Task> fn) =>
        WithStep(flow, step, async () =>
        {
            await fn().ConfigureAwait(false);
            return true;
        });

    public static void WithStep(string flow, string step, Action fn) =>
        WithStep(flow, step, () =>
        {
            fn();
            return Task.FromResult(true);
        }).GetAwaiter().GetResult();

    /// <summary>Adds to a counter (orders placed, emails sent). Inside a request it carries the request's flow and step.</summary>
    public static void Count(string name, double value = 1, IReadOnlyDictionary<string, object?>? labels = null, string? unit = null, string? description = null) =>
        AppMetrics.Count(name, value, labels, unit, description);

    /// <summary>Records a distribution (render time, basket size).</summary>
    public static void Histogram(string name, double value, IReadOnlyDictionary<string, object?>? labels = null, string? unit = null, string? description = null) =>
        AppMetrics.Histogram(name, value, labels, unit, description);

    /// <summary>Moves a value up or down (items in a queue, open connections).</summary>
    public static void UpDown(string name, double delta, IReadOnlyDictionary<string, object?>? labels = null, string? unit = null, string? description = null) =>
        AppMetrics.UpDown(name, delta, labels, unit, description);

    /// <summary>
    /// Reports a value read on each export (queue depth, pool usage). Read outside any request, so it reaches
    /// flows through the service unless the labels name a flow.
    /// </summary>
    public static ObservableGauge<double> Gauge(string name, Func<double> read, IReadOnlyDictionary<string, object?>? labels = null, string? unit = null, string? description = null) =>
        AppMetrics.Gauge(name, () => [new GaugePoint(read())], labels, unit, description);

    /// <summary>Gauge for several labelled values at once (depth per queue).</summary>
    public static ObservableGauge<double> GaugePoints(string name, Func<IEnumerable<GaugePoint>> read, IReadOnlyDictionary<string, object?>? labels = null, string? unit = null, string? description = null) =>
        AppMetrics.Gauge(name, read, labels, unit, description);

    /// <summary>Starts a gen_ai span for a model call; dispose it when the call returns.</summary>
    public static LlmCall TraceLlm(LlmRequest request) => new(request, LlmCall.Source);
}
