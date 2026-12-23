namespace QueueCache.Operations.ManagedDisks;

/// <summary>The adapter is replaced, and an update or removal continues, only when it is proven to hold no RAM.
/// Either Windows reports it as disabled with no driver attached to it, or it is not started and its driver is not
/// loaded at all: a half-finished first installation (no driver bound), or an adapter that Windows could not start.
/// The driver of a disabled adapter usually is loaded, because QueueCache's service depends on it. In every other
/// state a loaded driver, or an unavailable observation, is never evidence that private RAM is absent.</summary>
public sealed record RamProviderRegistration(string? Service, uint? DevNodeStatus, bool Disconnected,
    bool ModulesObserved, bool ProviderModuleLoaded, uint? Problem = null)
{
    private const uint DriverLoaded = 0x2, Started = 0x8, NeedsRestart = 0x100; // DN_*
    private const uint Disabled = 22; // CM_PROB_DISABLED

    /// <summary>The adapter instance, which owns the RAM, exists only while a driver is attached to the device.</summary>
    public bool DisabledWithoutDriver => DevNodeStatus is { } status && Problem == Disabled &&
        (status & (DriverLoaded | Started | NeedsRestart)) == 0;
    public bool CanReplace => DisabledWithoutDriver || ModulesObserved && !ProviderModuleLoaded &&
        (DevNodeStatus is { } status ? (status & Started) == 0 : Disconnected);
}
