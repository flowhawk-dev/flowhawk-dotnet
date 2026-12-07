// Process metrics, the .NET twin of runtime.ts in @flowhawk/sdk-node: the "standard" set is CPU and
// memory; "full" adds garbage collections, thread pool threads and heap. The level comes from workspace.yaml
// (metrics.runtime, with per-service overrides) through the remote config and is read on every export.
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Flowhawk.Sdk;

internal static class RuntimeMetrics
{
    internal const string MeterName = "flowhawk-runtime";

    static bool On(string service, string name, bool fullOnly)
    {
        var c = State.Config;
        if (c is not null && c.Metrics.Drop.Contains(name)) return false;
        var level = c?.RuntimeLevel(service) ?? "standard";
        return fullOnly ? level == "full" : level is "standard" or "full";
    }

    internal static Meter Start(string service)
    {
        var meter = new Meter(MeterName);
        var proc = Process.GetCurrentProcess();
        var gate = new object();
        var lastCpu = proc.TotalProcessorTime;
        var lastAt = Stopwatch.GetTimestamp();
        meter.CreateObservableGauge<double>("process.cpu.utilization", () =>
        {
            if (!On(service, "process.cpu.utilization", false)) return Array.Empty<Measurement<double>>();
            lock (gate)
            {
                proc.Refresh();
                var cpu = proc.TotalProcessorTime;
                var wall = Stopwatch.GetElapsedTime(lastAt).TotalSeconds;
                var used = (cpu - lastCpu).TotalSeconds;
                lastCpu = cpu;
                lastAt = Stopwatch.GetTimestamp();
                return wall > 0 ? [new Measurement<double>(used / wall / Environment.ProcessorCount)] : Array.Empty<Measurement<double>>();
            }
        }, "1", "CPU time used by the process per second of wall time, divided by the available cores");
        meter.CreateObservableGauge<long>("process.memory.usage", () =>
        {
            if (!On(service, "process.memory.usage", false)) return Array.Empty<Measurement<long>>();
            lock (gate)
            {
                proc.Refresh();
                return new[] { new Measurement<long>(proc.WorkingSet64) };
            }
        }, "By", "Resident set size");
        meter.CreateObservableCounter("dotnet.gc.collections", () =>
            On(service, "dotnet.gc.collections", true)
                ? Enumerable.Range(0, GC.MaxGeneration + 1).Select(g => new Measurement<long>(GC.CollectionCount(g), new KeyValuePair<string, object?>("generation", g.ToString())))
                : [], null, "Garbage collections per generation");
        meter.CreateObservableGauge("dotnet.threads", () =>
            On(service, "dotnet.threads", true) ? [new Measurement<long>(ThreadPool.ThreadCount)] : (IEnumerable<Measurement<long>>)[], null, "Thread pool threads");
        meter.CreateObservableGauge("dotnet.memory.heap", () =>
            On(service, "dotnet.memory.heap", true) ? [new Measurement<long>(GC.GetTotalMemory(false))] : (IEnumerable<Measurement<long>>)[], "By", "Heap in use");
        return meter;
    }
}
