using Microsoft.Extensions.Logging;

namespace Flowhawk.Sdk;

/// <summary>An exception nothing caught (AppDomain.UnhandledException) is sent as a Critical log (FATAL) with
/// exception.type, exception.message, exception.stacktrace and error.mechanism "uncaught exception", and flushed before the
/// process ends as it would have. Same as the other SDKs.</summary>
internal sealed class UnhandledExceptions : IDisposable
{
    readonly ILogger logger;
    readonly Action? flush;

    UnhandledExceptions(ILogger logger, Action? flush)
    {
        this.logger = logger;
        this.flush = flush;
    }

    internal static UnhandledExceptions Install(ILoggerFactory logs, Action? flush)
    {
        var u = new UnhandledExceptions(logs.CreateLogger("flowhawk-sdk"), flush);
        AppDomain.CurrentDomain.UnhandledException += u.OnUnhandled;
        return u;
    }

    void OnUnhandled(object? sender, UnhandledExceptionEventArgs e) => Report(e.ExceptionObject as Exception);

    internal void Report(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            // The OpenTelemetry exporter turns the exception into exception.type, exception.message and
            // exception.stacktrace; the state adds the mechanism.
            logger.Log(LogLevel.Critical, default, new[] { new KeyValuePair<string, object?>("error.mechanism", "uncaught exception") }, ex,
                (_, x) => $"Uncaught {x?.GetType().FullName}: {x?.Message}");
            flush?.Invoke();
        }
        catch
        {
            // never throw from the handler
        }
    }

    public void Dispose() => AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
}
