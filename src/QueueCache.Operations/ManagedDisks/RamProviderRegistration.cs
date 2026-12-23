namespace QueueCache.Operations.ManagedDisks;

/// <summary>The adapter is replaced, and an update or removal continues, only when it is proven to hold no RAM: it is
/// not started and its driver is not loaded. That is a half-finished first installation (no driver bound), but also
/// an adapter somebody disabled or that Windows could not start. A driver that is loaded, or an unavailable
/// observation, is never evidence that private RAM is absent.</summary>
public sealed record RamProviderRegistration(string? Service, uint? DevNodeStatus, bool Disconnected,
    bool ModulesObserved, bool ProviderModuleLoaded)
{
    public bool CanReplace => ModulesObserved && !ProviderModuleLoaded &&
        (DevNodeStatus is { } status ? (status & 8) == 0 : Disconnected); // DN_STARTED
}
