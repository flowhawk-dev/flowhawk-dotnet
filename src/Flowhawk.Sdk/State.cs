// The remote config currently applied in this process, swapped atomically by the control client;
// everything else reads it through State.Config.
namespace Flowhawk.Sdk;

internal sealed record Applied(string Hash, RemoteConfig Config);

internal static class State
{
    static volatile Applied? applied;

    /// <summary>Counters reported in the control-plane health message.</summary>
    internal static long Kept;
    internal static long Dropped;

    internal static Applied? Applied
    {
        get => applied;
        set => applied = value;
    }

    /// <summary>The applied config, or null before one arrives (keep everything, tag nothing).</summary>
    internal static RemoteConfig? Config => applied?.Config;

    /// <summary>The flow's policy, or null when no config has arrived.</summary>
    internal static Policy? PolicyFor(string? flow) => applied?.Config.PolicyFor(flow);
}
