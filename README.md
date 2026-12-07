# Flowhawk SDK for .NET

The OpenTelemetry .NET SDK plus business-flow tagging, policy-driven tail sampling, redaction, LLM spans and remote control. It behaves like the Node, Python, Go and Java SDKs; see [docs/spec/technical/sdks.md](../../docs/spec/technical/sdks.md).

Targets .NET 8 and later. Not on NuGet yet: reference `src/Flowhawk.Sdk/Flowhawk.Sdk.csproj`.

## Where it sends

On the hosted service, set these where the service runs. The key is a **Services** key from Settings > API keys.

```
FLOWHAWK_API_KEY=<ingest key>
FLOWHAWK_CONTROL_URL=https://api.flowhawk.dev
OTEL_EXPORTER_OTLP_ENDPOINT=https://ingest.flowhawk.dev
FLOWHAWK_ENVIRONMENT=production
```

Without the two addresses the SDK sends to a Flowhawk on this machine (`http://localhost:4000` and `http://localhost:4318`). Set `FLOWHAWK_ENVIRONMENT` (or `ASPNETCORE_ENVIRONMENT`) where the service runs in production: flow health, flow alerts and the watcher count `production` and `prod` only, and an SDK with no environment reports `development`.

## ASP.NET Core and other hosted apps

```csharp
builder.Services.AddFlowhawk(o => o.Service = "orders"); // ApiKey defaults to FLOWHAWK_API_KEY
```

This sets up traces, metrics, `ILogger` export and remote control, which starts and stops with the host. Incoming requests are matched to business steps, and outgoing `HttpClient` calls carry the flow to the next service in baggage.

What is traced with no code change: ASP.NET Core (spans named by route, `GET /orders/{id}`, with the exception of a failed request), `HttpClient`, SQL Server through `Microsoft.Data.SqlClient` or `System.Data.SqlClient`, Entity Framework Core, gRPC clients, and the libraries that trace themselves once listened to: Npgsql (PostgreSQL), MySqlConnector, MassTransit, RabbitMQ.Client 7, NServiceBus, the Elasticsearch client, Hangfire and the Azure SDK (Service Bus, Event Hubs, Storage, Cosmos DB). Database spans carry the line that sent the query. Redis through StackExchange.Redis is traced too: a connection registered in DI (`services.AddSingleton<IConnectionMultiplexer>(...)`) with no code, any other with `FlowhawkSdk.TraceRedis(ConnectionMultiplexer.Connect(...))`. `ILogger` records that carry an exception keep its type, message and stack, so they show in Issues, and an unhandled exception is sent as a Critical log before the process ends.

## Anything else

```csharp
using var flowhawk = FlowhawkSdk.Init(new FlowhawkOptions { Service = "orders" }); // first thing in Main
var log = flowhawk.LoggerFactory.CreateLogger("orders");
```

Disposing the handle flushes and stops everything. To add Flowhawk to OpenTelemetry builders you already have, use `AddFlowhawk(options)` on the `TracerProviderBuilder`, `MeterProviderBuilder` and `OpenTelemetryLoggerOptions`.

## Helpers

```csharp
FlowhawkSdk.Count("orders.placed", 1, new Dictionary<string, object?> { ["plan"] = "team" }); // carries the request's flow and step
FlowhawkSdk.Histogram("basket.size", items);
FlowhawkSdk.Gauge("queue.depth", () => queue.Count, new Dictionary<string, object?> { ["queue"] = "emails" });

await FlowhawkSdk.WithStep("payouts", "run-batch", () => RunBatchAsync()); // jobs no route matches

FlowhawkSdk.SetCustomer(account.Id);   // who the request is for (an id, not an email): their page lists it
FlowhawkSdk.RecordError(e);            // an exception you caught: an issue, and the request counts as failed

using (var call = FlowhawkSdk.TraceLlm(new LlmRequest("anthropic", "claude-haiku-5-5") { Input = prompt }))
{
    var reply = await client.Messages.CreateAsync(request);
    call.Record(new LlmResult { Output = text, InputTokens = inTokens, OutputTokens = outTokens });
}
```

SQL comment tags (`/*flow='checkout',service='orders',step='pay'*/`, plus the traceparent on sampled traces) let database load split by flow; ADO.NET has no hook that may change the SQL, so tag a query yourself: `cmd.CommandText = FlowhawkSdk.TagSql("SELECT ...")`.

`FlowhawkSdk.CurrentFlow` is the request's flow and step; `FlowhawkSdk.CurrentConfig` is the applied remote config.

## Options

`FlowhawkOptions` properties, each with an environment default: `Service` (`OTEL_SERVICE_NAME`), `Version` (`FLOWHAWK_SERVICE_VERSION`), `Environment` (`FLOWHAWK_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`), `Endpoint` (`OTEL_EXPORTER_OTLP_ENDPOINT`, default `http://localhost:4318`), `ControlUrl` (`FLOWHAWK_CONTROL_URL`, default `http://localhost:4000`), `ApiKey` (`FLOWHAWK_API_KEY`), `CodeSkip` (`FLOWHAWK_CODE_SKIP`, comma separated) and `SqlComments` (`FLOWHAWK_SQL_COMMENTS=off` turns them off).

Tests: `dotnet test` (the tests run on .NET 10).
