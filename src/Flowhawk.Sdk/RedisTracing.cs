using OpenTelemetry.Instrumentation.StackExchangeRedis;
using StackExchange.Redis;

namespace Flowhawk.Sdk;

/// <summary>
/// Redis (StackExchange.Redis) commands as spans. In a hosted app the connection registered in DI
/// (<c>services.AddSingleton&lt;IConnectionMultiplexer&gt;(...)</c>) is traced without anything else; any other
/// connection is added with <see cref="FlowhawkSdk.TraceRedis"/>, before or after the SDK starts.
/// </summary>
static class RedisTracing
{
    static readonly object Lock = new();
    static StackExchangeRedisInstrumentation? instrumentation;
    static readonly List<IConnectionMultiplexer> Pending = [];

    internal static void Attach(StackExchangeRedisInstrumentation i)
    {
        lock (Lock)
        {
            instrumentation = i;
            foreach (var c in Pending)
            {
                i.AddConnection(c);
            }
            Pending.Clear();
        }
    }

    internal static void Add(IConnectionMultiplexer connection)
    {
        lock (Lock)
        {
            if (instrumentation is null)
            {
                Pending.Add(connection);
            }
            else
            {
                instrumentation.AddConnection(connection);
            }
        }
    }
}
