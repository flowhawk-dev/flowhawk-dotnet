// Remote-control client: polls the control plane's OpAMP endpoint (JSON over HTTP) and applies the returned
// config. Never throws into the host app; until a config arrives the SDK keeps everything and tags nothing.
// Same protocol as the Node, Python, Go and Java SDKs.
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTelemetry;

namespace Flowhawk.Sdk;

internal sealed class ControlClient : IDisposable
{
    internal const string SdkId = "flowhawk-dotnet/0.1.0";

    readonly string url;
    readonly string service;
    readonly string? version;
    readonly string? apiKey;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
    readonly string uid = Guid.NewGuid().ToString();
    readonly CancellationTokenSource stop = new();
    long seq;
    int failures;
    DateTime lastWarn;

    internal JsonObject? Status { get; private set; }

    internal ControlClient(string url, string service, string? version, string? apiKey)
    {
        this.url = url.TrimEnd('/');
        this.service = service;
        this.version = version;
        this.apiKey = string.IsNullOrEmpty(apiKey) ? null : apiKey;
    }

    /// <summary>
    /// Why the ingest key must not go to this control URL, or null when it may: plain http sends it in the
    /// clear, so it is allowed only to this machine (localhost, 127.x, ::1) or with
    /// FLOWHAWK_ALLOW_INSECURE_CONTROL_URL=true (a private network). Without a key nothing secret is sent.
    /// </summary>
    internal static string? InsecureControlUrl(string url, string? apiKey, bool allow)
    {
        if (string.IsNullOrEmpty(apiKey) || allow) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return $"control URL {url} is not a URL";
        if (u.Scheme == "https") return null;
        var host = u.Host.Trim('[', ']');
        var loopback = host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
        if (u.Scheme == "http" && loopback) return null;
        return $"refusing to send the ingest key to {u.Scheme}://{u.Authority} over plain http: use https, or set FLOWHAWK_ALLOW_INSECURE_CONTROL_URL=true on a private network";
    }

    /// <summary>
    /// A warning when telemetry carries the ingest key over plain http to another machine, or null. Unlike the control
    /// URL this is not refused: a collector on the team's own network often listens on plain http. The same check as
    /// InsecureControlUrl, and FLOWHAWK_ALLOW_INSECURE_CONTROL_URL=true silences it.
    /// </summary>
    internal static string? PlainHttpKeyWarning(string endpoint, string? apiKey, bool allow)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var u) || u.Scheme != "http" || InsecureControlUrl(endpoint, apiKey, allow) == null) return null;
        return $"sending the ingest key to http://{u.Authority} over plain http, where anyone on the network can read it: use https, or set FLOWHAWK_ALLOW_INSECURE_CONTROL_URL=true if this is a collector on your private network";
    }

    internal void Start()
    {
        var insecure = InsecureControlUrl(url, apiKey, Environment.GetEnvironmentVariable("FLOWHAWK_ALLOW_INSECURE_CONTROL_URL") == "true");
        if (insecure != null)
        {
            Warn(insecure + "; remote config is off");
            return;
        }
        _ = Task.Run(RunAsync);
    }

    async Task RunAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            double next = 5;
            try
            {
                next = await PollAsync(stop.Token).ConfigureAwait(false) ?? next;
                failures = 0;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) // nothing may escape into the host app
            {
                // Server gone: the last config stays applied (its redaction with it) until it returns. Dropping it would
                // export what the workspace's own redact and drop rules remove; only the defaults apply without a config.
                failures++;
                Warn($"control plane unreachable at {url}: {e.Message}");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, next)), stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Sends one OpAMP message and applies a new config; returns the server's poll interval in seconds, or null.</summary>
    internal async Task<double?> PollAsync(CancellationToken ct = default)
    {
        seq++;
        var description = new JsonObject { ["service"] = service, ["sdk"] = SdkId };
        if (version is not null) description["version"] = version;
        var body = new JsonObject
        {
            ["instance_uid"] = uid,
            ["sequence_num"] = seq,
            ["agent_description"] = description,
            ["health"] = new JsonObject
            {
                ["healthy"] = true,
                ["spans_exported"] = Interlocked.Read(ref State.Kept),
                ["spans_dropped"] = Interlocked.Read(ref State.Dropped),
            },
        };
        if (Status is not null) body["remote_config_status"] = Status.DeepClone();
        using var req = new HttpRequestMessage(HttpMethod.Post, url + "/v1/opamp")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (apiKey is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        HttpResponseMessage res;
        // The SDK's own traffic must not be traced.
        using (SuppressInstrumentationScope.Begin()) res = await http.SendAsync(req, ct).ConfigureAwait(false);
        using (res)
        {
            if (res.StatusCode == HttpStatusCode.Unauthorized)
                throw new HttpRequestException("HTTP 401: " + (apiKey is not null ? "the ingest key was rejected" : "set FLOWHAWK_API_KEY to a workspace ingest key"));
            res.EnsureSuccessStatusCode();
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            using var doc = JsonDocument.Parse(text);
            var msg = doc.RootElement;
            if (msg.ValueKind != JsonValueKind.Object) throw new HttpRequestException("unexpected response");
            if (msg.TryGetProperty("remote_config", out var rc) && rc.ValueKind == JsonValueKind.Object
                && rc.TryGetProperty("config_hash", out var h) && h.ValueKind == JsonValueKind.String)
            {
                var hash = h.GetString()!;
                if (State.Applied?.Hash != hash)
                {
                    try
                    {
                        var cfg = rc.TryGetProperty("config", out var c) ? RemoteConfig.Parse(c) : throw new ConfigException("config: expected object");
                        State.Applied = new Applied(hash, cfg);
                        Status = new JsonObject { ["last_remote_config_hash"] = hash, ["status"] = "APPLIED" };
                    }
                    catch (Exception e) when (e is ConfigException or InvalidOperationException)
                    {
                        // Keep the previous config; report the failure on the next poll.
                        var m = e.Message.Length > 500 ? e.Message[..500] : e.Message;
                        Status = new JsonObject { ["last_remote_config_hash"] = hash, ["status"] = "FAILED", ["error_message"] = m };
                        Warn($"rejected remote config {hash}: {e.Message}");
                    }
                }
            }
            return msg.TryGetProperty("poll_interval_s", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
        }
    }

    /// <summary>At most one warning per minute.</summary>
    void Warn(string text)
    {
        if (lastWarn != default && DateTime.UtcNow - lastWarn < TimeSpan.FromMinutes(1)) return;
        lastWarn = DateTime.UtcNow;
        try { Console.Error.WriteLine("[flowhawk-sdk] " + text); } catch { /* never throw */ }
    }

    public void Dispose()
    {
        stop.Cancel();
        http.Dispose();
    }
}
