// App metrics with flow context over System.Diagnostics.Metrics; the .NET twin of metrics.ts in
// @flowhawk/sdk-node. Recorded inside a request, a point gets business.flow and business.step from the
// active span. The catalog's label allowlist (metrics/*.yaml) is applied before recording, so labels nobody
// declared never create series.
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Flowhawk.Sdk;

/// <summary>A labelled value a gauge reports.</summary>
public sealed record GaugePoint(double Value, IReadOnlyDictionary<string, object?>? Labels = null);

internal static class AppMetrics
{
    internal const string MeterName = "flowhawk-app";
    static readonly Meter Meter = new(MeterName);
    static readonly ConcurrentDictionary<(string, string), object> Instruments = new();

    /// <summary>The labels a point is recorded with, or null when the metric is off in the catalog or the flow's policy has custom metrics off.</summary>
    internal static Dictionary<string, object?>? PointLabels(string name, IReadOnlyDictionary<string, object?>? labels, FlowStep? flow, RemoteConfig? c)
    {
        if (c is not null && c.Metrics.Drop.Contains(name)) return null;
        labels ??= new Dictionary<string, object?>();
        var fs = flow;
        if (labels.TryGetValue(FlowTagger.FlowKey, out var f) && f is not null)
        {
            labels.TryGetValue(FlowTagger.StepKey, out var st);
            fs = new FlowStep(f.ToString()!, st?.ToString() ?? "");
        }
        if (fs is not null && c is not null && !c.PolicyFor(fs.Flow).Metrics.Custom) return null;
        IReadOnlyList<string>? keep = null;
        c?.Metrics.Keep.TryGetValue(name, out keep);
        var outLabels = labels
            .Where(kv => kv.Key != FlowTagger.FlowKey && kv.Key != FlowTagger.StepKey && (keep is null || keep.Contains(kv.Key)))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        if (fs is not null)
        {
            outLabels[FlowTagger.FlowKey] = fs.Flow;
            if (fs.Step.Length > 0) outLabels[FlowTagger.StepKey] = fs.Step;
        }
        return outLabels;
    }

    static KeyValuePair<string, object?>[]? Tags(string name, IReadOnlyDictionary<string, object?>? labels) =>
        PointLabels(name, labels, FlowTagger.Current, State.Config)?.ToArray();

    static T Instrument<T>(string kind, string name, Func<T> make) where T : class =>
        (T)Instruments.GetOrAdd((kind, name), _ => make());

    internal static void Count(string name, double value, IReadOnlyDictionary<string, object?>? labels, string? unit, string? description)
    {
        if (Tags(name, labels) is not { } t) return;
        Instrument("counter", name, () => Meter.CreateCounter<double>(name, unit, description)).Add(value, t);
    }

    internal static void Histogram(string name, double value, IReadOnlyDictionary<string, object?>? labels, string? unit, string? description)
    {
        if (Tags(name, labels) is not { } t) return;
        Instrument("histogram", name, () => Meter.CreateHistogram<double>(name, unit, description)).Record(value, t);
    }

    internal static void UpDown(string name, double delta, IReadOnlyDictionary<string, object?>? labels, string? unit, string? description)
    {
        if (Tags(name, labels) is not { } t) return;
        Instrument("updown", name, () => Meter.CreateUpDownCounter<double>(name, unit, description)).Add(delta, t);
    }

    internal static ObservableGauge<double> Gauge(string name, Func<IEnumerable<GaugePoint>> read, IReadOnlyDictionary<string, object?>? labels, string? unit, string? description) =>
        Meter.CreateObservableGauge(name, () =>
        {
            List<GaugePoint> points;
            try
            {
                points = read().ToList();
            }
            catch
            {
                return []; // a failing read reports nothing
            }
            var c = State.Config;
            var outList = new List<Measurement<double>>();
            foreach (var p in points)
            {
                var merged = new Dictionary<string, object?>(labels ?? new Dictionary<string, object?>());
                foreach (var kv in p.Labels ?? new Dictionary<string, object?>()) merged[kv.Key] = kv.Value;
                if (PointLabels(name, merged, null, c) is { } l) outList.Add(new Measurement<double>(p.Value, l.ToArray()));
            }
            return outList;
        }, unit, description);
}
