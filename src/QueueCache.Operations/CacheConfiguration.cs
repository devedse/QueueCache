using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using QueueCache.Management;

namespace QueueCache.Operations;

public enum CachePreset
{
    Fast, Strict
}
public sealed class CacheDrainingException() : IOException("Cache is busy draining; wait for draining to finish before changing settings.");
public sealed record CacheConfiguration(int BudgetMiB = 4096, CachePreset Preset = CachePreset.Fast, bool Enabled = true)
{
    public CacheOptions Options { get; init; } = new();
    /// <summary>Fast write ordering (#13, advanced, off by default): later writes stay in
    /// RAM until everything before an application flush is on the disk, to keep NTFS undamaged after a crash.
    /// Null keeps the driver's current mode, which <see cref="WriteCacheState"/> does not report.</summary>
    public bool? WriteOrdering { get; init; }

    /// <summary>Null means "not named here". A disk image's cache starts on a new device each time, so its stored
    /// settings must keep the earlier choice instead of losing it. Strict has no write ordering.</summary>
    public CacheConfiguration KeepingWriteOrdering(CacheConfiguration? stored) =>
        WriteOrdering is null && Preset == CachePreset.Fast && stored?.WriteOrdering is { } kept ? this with { WriteOrdering = kept } : this;
    public static CacheConfiguration FromState(WriteCacheState state, CacheDiagnostics? diagnostics = null) =>
        new((int)(state.BudgetBytes >> 20), state.UnsafeDefer ? CachePreset.Fast : CachePreset.Strict, state.Enabled)
        {
            Options = state.Options ?? new(),
            WriteOrdering = diagnostics?.FlushOrder is { } order ? order.Mode != 0 : null
        };

    /// <summary>
    /// Validates a requested configuration before any driver state changes. RAM
    /// availability and target identity require live system state and are checked by
    /// <see cref="ConfigurationManager.Apply"/> after this local validation succeeds.
    /// </summary>
    public void Validate(bool acceptVolatileFlush)
    {
        if (BudgetMiB is < 1 or > MemoryBudget.MaximumMiB)
            throw new ArgumentException("Budget must be 1..131072 MiB; actual availability is checked at apply time.");
        if (Options is null)
            throw new ArgumentException("Cache policies are required.");
        Options.Validate();
        if (!Enum.IsDefined(Preset))
            throw new ArgumentException("Unknown cache preset.");
        if (Preset == CachePreset.Fast && !acceptVolatileFlush)
            throw new ArgumentException("Fast mode acknowledges writes/flushes in volatile RAM. Explicitly accept volatile flushes first.");
        if (WriteOrdering == true && Preset != CachePreset.Fast)
            throw new ArgumentException("Write ordering applies to Fast mode only; Strict already waits for the disk.");
    }
}

internal static class ActivationSafety
{
    internal static void ValidateTarget(int usagePathCount)
    {
        if (usagePathCount < 0)
            throw new InvalidDataException("Driver reported an invalid paging/hibernation/dump path count.");
    }
}

/// <summary>The driver operations Apply needs; a seam so failure and rollback can be tested without a driver.</summary>
internal interface ICacheControl
{
    WriteCacheState GetWriteCacheState();
    void Control(WriteCacheAction action, ulong budgetBytes = 0, ulong value = 0);
    void SetOptions(CacheOptions options);
    /// <summary>The driver's write ordering, or null when it does not report it (before Diagnostics V26).</summary>
    ulong? ReadWriteOrderingMode();
}

[SupportedOSPlatform("windows")]
internal sealed class CacheDeviceControl(CacheDevice device) : ICacheControl
{
    public WriteCacheState GetWriteCacheState() => device.GetWriteCacheState();
    public void Control(WriteCacheAction action, ulong budgetBytes = 0, ulong value = 0) =>
        device.Control(action, budgetBytes, value);
    public void SetOptions(CacheOptions options) => device.SetOptions(options);
    public ulong? ReadWriteOrderingMode() => device.GetDiagnostics().FlushOrder?.Mode;
}

/// <summary>What the driver reports after a settings change failed. Only a readback of the same cache instance
/// can confirm the previous settings; a failed readback or another instance never does.</summary>
public enum ConfigurationOutcome
{
    /// <summary>The change failed before the driver changed anything: the same cache reports its previous
    /// settings, health, error count and configuration generation.</summary>
    Unchanged,
    /// <summary>The change failed after the driver changed state; the previous settings were applied again and
    /// the same cache reports them, healthy, with its previous error count.</summary>
    Restored,
    /// <summary>The same cache reports other settings or health than before, for example disabled, faulted, or
    /// disabled while writes not yet on disk stay in RAM.</summary>
    Changed,
    /// <summary>The state could not be read back, another cache instance or disk size answered, or the readback
    /// cannot be attributed to this change. Nothing is claimed.</summary>
    Unknown
}

/// <summary>A settings change failed. The driver decides what is live: <see cref="Outcome"/> and
/// <see cref="Observed"/> come from reading the same device back after the failure, inside the same
/// configuration transaction. The original failure is <see cref="Exception.InnerException"/>; a failed
/// restore and a failed readback are kept separately.</summary>
public sealed class ConfigurationNotAppliedException(string message, Exception failure, ConfigurationOutcome outcome,
    WriteCacheState? observed = null, bool? observedWriteOrdering = null, Exception? rollbackFailure = null,
    Exception? readbackFailure = null, IReadOnlyList<string>? findings = null)
    : IOException(message, failure)
{
    public ConfigurationOutcome Outcome { get; } = outcome;
    /// <summary>The driver's state read after the failure; null when it could not be read.</summary>
    public WriteCacheState? Observed { get; } = observed;
    /// <summary>The driver's write ordering read after the failure; null when unreported or unreadable.</summary>
    public bool? ObservedWriteOrdering { get; } = observedWriteOrdering;
    /// <summary>Exact driver mode, including Lab write-through ordering (2), when available.</summary>
    public ulong? ObservedWriteOrderingMode { get; internal init; }
    /// <summary>Why restoring the previous settings failed; null when none was attempted or it completed.</summary>
    public Exception? RollbackFailure { get; } = rollbackFailure;
    /// <summary>Why reading the state back failed (<see cref="Observed"/> may then be partial or null).</summary>
    public Exception? ReadbackFailure { get; } = readbackFailure;
    /// <summary>What differs from the state before the change, or why the state is unknown.</summary>
    public IReadOnlyList<string> Findings { get; } = findings ?? [];
}

/// <summary>Both frontends use this orchestrator. A change applies completely or the previous settings are
/// restored. Every failure is read back from the driver, and the error states what it reports.</summary>
[SupportedOSPlatform("windows")]
public static class ConfigurationManager
{
    public static WriteCacheState Apply(DiskTarget target, CacheConfiguration configuration,
        bool acceptVolatileFlush, IProgress<string>? progress = null, Guid? managedOwner = null)
        => ApplyCore(target, configuration, acceptVolatileFlush, progress, managedOwner);

    private static WriteCacheState ApplyCore(DiskTarget target, CacheConfiguration configuration,
        bool acceptVolatileFlush, IProgress<string>? progress, Guid? managedOwner)
    {
        using var gate = ConfigurationGate.Enter(target.Instance);
        using var hostProtectionGate = ManagedDisks.ManagedDiskHostProtection.EnterPolicyGate();
        configuration.Validate(acceptVolatileFlush);
        // An inspected volume can be remapped between inventory and Apply (including
        // saved-profile startup). Recheck its physical extent and PnP identity at
        // the last boundary before opening the disk for any state change.
        target.ValidateCurrent();
        ManagedDisks.ManagedDiskConfiguration.RequireCacheOwner(ManagedDisks.ManagedDiskHostProtection.OwnerOfVolume(target.VolumeId), managedOwner);
        ManagedDisks.ManagedDiskHostProtection.ValidateCacheChange(target.VolumeId, configuration);
        using var device = new CacheDevice(target.Device, writable: true);
        var initial = device.GetWriteCacheState();
        var state = WaitForHealthyState(device.GetWriteCacheState, initial, progress);
        if (!state.SupportsReadWrite)
            throw new NotSupportedException("Install the matching read/write-cache driver and restart Windows before applying settings.");
        var usagePaths = device.GetStatistics().PagingPathCount;
        ActivationSafety.ValidateTarget(usagePaths);
        var control = new CacheDeviceControl(device);
        var diagnostics = device.GetDiagnostics();
        var ordering = diagnostics.FlushOrder?.Mode;
        var systemOrdering = usagePaths > 0 || target.IsBoot || target.IsSystem || target.IsPaging;
        RequireOrderingSupport(configuration.WriteOrdering == true, systemOrdering, diagnostics);
        // Reject an unsupported new policy before disabling/draining the existing cache.
        if ((configuration.Options.Drain == DrainAlgorithm.Deferred || configuration.Options.MaxDirtyAgeMs > 300000) && !state.SupportsDeferredDrain)
            throw new NotSupportedException("The loaded driver does not support Deferred draining/one-hour ages. Install the newer driver and restart Windows first.");
        if (state.DeviceBytes != (ulong)target.Bytes)
            throw new IOException("Disk size changed.");
        var budget = (ulong)configuration.BudgetMiB << 20;
        if (state.Enabled == configuration.Enabled && state.BudgetBytes == budget &&
            state.UnsafeDefer == (configuration.Preset == CachePreset.Fast) && state.Options == configuration.Options &&
            (configuration.WriteOrdering is not { } wanted || wanted == (ordering is > 0)) &&
            (!configuration.Enabled || state.Operational))
            return state;
        MemoryBudget.ValidateIncrease(state.BudgetBytes, budget);
        var applied = ApplySteps(control, state, configuration, ordering, progress, null);
        if (configuration.Enabled && (configuration.WriteOrdering ?? (ordering is > 0)) && systemOrdering && diagnostics.PagingOrder is not null)
        {
            try
            {
                SeedSafePaging(() => device.GetDiagnostics().PagingOrder!.SeedSequence,
                    () => SpecialFileMap.PagingFiles(target).Ranges,
                    (ranges, sequence) => device.SetSpecialRanges(ranges, SpecialRangeKind.SafePaging, sequence));
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                // Layout discovery/staleness is optional; real driver faults are
                // not hidden. Cold paging ranges retain their ordered slow path.
                applied = WaitForHealthyState(device.GetWriteCacheState, applied, progress);
                progress?.Report("Paging locations will be checked as they are used: " + ex.Message);
            }
        }
        return applied;
    }

    internal const int SafePagingSeedAttempts = 5;
    private const int ErrorRetry = 1237;

    /// <summary>Reads the token before the layout: a write or lifecycle change during discovery makes the driver
    /// reject the stale seed (ERROR_RETRY). Windows writes to C: often enough that one attempt can lose that race
    /// and leave every paging range on the ordered slow path, so a stale seed is retried with a fresh token and
    /// layout a few times; any other error is not retried.</summary>
    internal static void SeedSafePaging(Func<ulong> token, Func<IReadOnlyList<DiskRange>> layout,
        Action<IReadOnlyList<DiskRange>, ulong> seed)
    {
        for (var attempt = 1; ; ++attempt)
        {
            var sequence = token();
            var ranges = layout();
            if (ranges.Count == 0) return;
            try
            {
                seed(ranges, sequence);
                return;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorRetry && attempt < SafePagingSeedAttempts) { }
        }
    }

    internal static void RequireOrderingSupport(bool requested, bool systemVolume, CacheDiagnostics diagnostics)
    {
        if (!requested) return;
        if (diagnostics.FlushOrder is null)
            throw new NotSupportedException("The loaded driver does not support write ordering. Install the newer driver and restart Windows first.");
        if (systemVolume && diagnostics.PagingOrder is null)
            throw new NotSupportedException("Update QueueCache to use write ordering on this drive.");
    }

    /// <summary>Runs under the caller's configuration transaction (<see cref="ConfigurationGate"/>). Any failure
    /// is followed by a readback of the same device, compared with <paramref name="state"/>, the snapshot taken
    /// before any change; see <see cref="ConfigurationOutcome"/>. The restore never retries disk writes, discards
    /// writes or forces a faulted cache back on: a fault and retained writes stay as the driver reports them.</summary>
    internal static WriteCacheState ApplySteps(ICacheControl device, WriteCacheState state,
        CacheConfiguration configuration, IProgress<string>? progress = null, TimeSpan? settleTimeout = null)
        => ApplySteps(device, state, configuration, device.ReadWriteOrderingMode(), progress, settleTimeout);

    private static WriteCacheState ApplySteps(ICacheControl device, WriteCacheState state,
        CacheConfiguration configuration, ulong? previousMode, IProgress<string>? progress, TimeSpan? settleTimeout)
    {
        // An enabled preference preserves an existing Lab mode. Older drivers report no mode and need no off command.
        ulong? requestedMode = configuration.WriteOrdering switch
        {
            true => previousMode is > 0 ? previousMode : 1UL,
            false when previousMode.HasValue => 0UL,
            _ => previousMode
        };
        progress?.Report("Draining and disabling before applying configuration. This may take time.");
        try
        {
            device.Control(WriteCacheAction.Disable);
        }
        catch (Exception exception)
        {
            // The driver clears Enabled before it drains (QcCacheBarrier), so a failed drain write or lower flush
            // returns with the cache already disabled, faulted, and possibly still holding writes. Ask it.
            throw NotApplied(device, state, previousMode, exception, null, beforeChange: true);
        }
        try
        {
            progress?.Report("Applying preset and RAM budget.");
            return SetAndVerify(device, state, configuration, requestedMode, progress, settleTimeout);
        }
        catch (Exception failure)
        {
            progress?.Report("The new settings failed; restoring the previous settings.");
            Exception? rollbackFailure = null;
            try
            {
                device.Control(WriteCacheAction.Disable);
                SetAndVerify(device, state, CacheConfiguration.FromState(state), previousMode, progress, settleTimeout);
            }
            catch (Exception rollback)
            {
                rollbackFailure = rollback;
            }
            throw NotApplied(device, state, previousMode, failure, rollbackFailure, beforeChange: false);
        }
    }

    private static ConfigurationNotAppliedException NotApplied(ICacheControl device, WriteCacheState initial,
        ulong? previousMode, Exception failure, Exception? rollbackFailure, bool beforeChange)
    {
        WriteCacheState? observed = null;
        ulong? ordering = null;
        Exception? readbackFailure = null;
        try
        {
            observed = device.GetWriteCacheState();
            ordering = device.ReadWriteOrderingMode();
        }
        catch (Exception exception)
        {
            readbackFailure = exception;
        }
        var (outcome, findings) = ClassifyFailure(initial, previousMode, observed, ordering, readbackFailure, beforeChange, rollbackFailure is not null);
        return new(FailureMessage(failure, rollbackFailure, beforeChange, outcome, observed, ordering, findings),
            failure, outcome, observed, ordering.HasValue ? ordering != 0 : null, rollbackFailure, readbackFailure, findings)
        {
            ObservedWriteOrderingMode = ordering
        };
    }

    /// <summary>Compares a readback after a failed change with the snapshot from before it. Identity
    /// (instance, disk size) must match before any setting is compared; a readback that failed, even in part,
    /// is never classified as unchanged or restored.</summary>
    internal static (ConfigurationOutcome Outcome, IReadOnlyList<string> Findings) ClassifyFailure(WriteCacheState initial,
        ulong? previousMode, WriteCacheState? observed, ulong? ordering, Exception? readbackFailure,
        bool beforeChange, bool rollbackFailed)
    {
        if (observed is null)
            return (ConfigurationOutcome.Unknown, [$"its state could not be read back ({readbackFailure?.Message ?? "no answer"})"]);
        if (observed.Instance != initial.Instance)
            return (ConfigurationOutcome.Unknown, [FormattableString.Invariant(
                $"another cache instance answered ({observed.Instance}, before the change {initial.Instance})")]);
        if (observed.DeviceBytes != initial.DeviceBytes)
            return (ConfigurationOutcome.Unknown, [FormattableString.Invariant(
                $"the volume's size changed ({observed.DeviceBytes} bytes, before the change {initial.DeviceBytes})")]);
        var differences = Differences(initial, previousMode, observed, ordering);
        if (differences.Count > 0)
            return (ConfigurationOutcome.Changed, differences);
        if (readbackFailure is not null)
            return (ConfigurationOutcome.Unknown, [$"write ordering could not be read back ({readbackFailure.Message})"]);
        if (previousMode.HasValue && !ordering.HasValue)
            return (ConfigurationOutcome.Unknown, ["the driver no longer reports the write ordering mode"]);
        if (initial.Options is not null && observed.Options is null)
            return (ConfigurationOutcome.Unknown, ["the driver no longer reports the cache options"]);
        if (beforeChange)
            return observed.Generation == initial.Generation ? (ConfigurationOutcome.Unchanged, []) :
                (ConfigurationOutcome.Unknown, [FormattableString.Invariant(
                    $"its configuration generation changed from {initial.Generation} to {observed.Generation}, so another change happened meanwhile")]);
        return rollbackFailed
            ? (ConfigurationOutcome.Unknown, ["restoring the previous settings reported an error, although the driver now reports them"])
            : (ConfigurationOutcome.Restored, []);
    }

    private static List<string> Differences(WriteCacheState initial, ulong? previousMode, WriteCacheState observed, ulong? ordering)
    {
        var found = new List<string>();
        if (observed.Enabled != initial.Enabled)
            found.Add(observed.Enabled ? "enabled (was disabled)" : "disabled (was enabled)");
        if (observed.BudgetBytes != initial.BudgetBytes)
            found.Add(FormattableString.Invariant($"RAM budget {observed.BudgetBytes >> 20} MiB (was {initial.BudgetBytes >> 20} MiB)"));
        if (observed.UnsafeDefer != initial.UnsafeDefer)
            found.Add(observed.UnsafeDefer ? "Fast (was Strict)" : "Strict (was Fast)");
        if (observed.Options is not null && observed.Options != (initial.Options ?? new()))
            found.Add("allocation or drain options differ");
        if (previousMode is { } wanted && ordering is { } actual && actual != wanted)
            found.Add($"write ordering mode {actual} (was {wanted})");
        if (observed.Faulted != initial.Faulted || observed.LastError != initial.LastError)
            found.Add(FormattableString.Invariant($"error 0x{observed.LastError:X8} (was 0x{initial.LastError:X8})"));
        if (observed.Errors != initial.Errors)
            found.Add(FormattableString.Invariant($"lifetime error count {observed.Errors} (was {initial.Errors})"));
        if (observed.Removed != initial.Removed)
            found.Add(observed.Removed ? "removed" : "no longer removed");
        if (observed.Suspended != initial.Suspended)
            found.Add(observed.Suspended ? "suspended" : "no longer suspended");
        // A barrier that starts on its own (an application flush) is activity, not configuration.
        static bool Serving(WriteCacheState s) => (s with { Flags = s.Flags & ~8u }).Operational;
        if (found.Count == 0 && Serving(observed) != Serving(initial))
            found.Add(Serving(observed) ? "now serving requests" : "enabled but not serving requests");
        return found;
    }

    private static string FailureMessage(Exception failure, Exception? rollbackFailure, bool beforeChange,
        ConfigurationOutcome outcome, WriteCacheState? observed, ulong? ordering, IReadOnlyList<string> findings)
    {
        var text = new System.Text.StringBuilder("The new settings were not applied");
        text.Append(beforeChange ? $": the cache could not be emptied first ({failure.Message})" : $" ({failure.Message})");
        if (rollbackFailure is not null)
            text.Append($" and the previous settings could not be restored ({rollbackFailure.Message})");
        text.Append(". ");
        var now = observed is null ? null : DescribeState(observed, ordering);
        text.Append(outcome switch
        {
            ConfigurationOutcome.Unchanged => $"The driver confirms that its settings are unchanged: {now}.",
            ConfigurationOutcome.Restored => $"The previous settings were restored, and the driver confirms them: {now}.",
            ConfigurationOutcome.Changed => $"The driver reports a different state than before ({string.Join("; ", findings)}). The cache is now: {now}.",
            _ => $"QueueCache cannot confirm the cache's state: {string.Join("; ", findings)}." +
                (now is null ? "" : $" Last reading: {now}.") + " Refresh its status before changing it again."
        });
        if (outcome is ConfigurationOutcome.Changed or ConfigurationOutcome.Unknown)
            text.Append(' ').Append(Recovery(outcome == ConfigurationOutcome.Unknown ? null : observed));
        return text.ToString();
    }

    /// <param name="state">The confirmed state of the same cache; null when it is unknown.</param>
    private static string Recovery(WriteCacheState? state)
    {
        const string untouched = "Nothing was retried, no writes were discarded, and saved settings were not changed.";
        if (state is null)
            return untouched;
        if (state.Faulted || state.LastError != 0)
            return untouched + (state.DirtyBytes != 0
                ? " The writes not yet on disk stay in RAM. Fix the disk, then use Retry (qcache policy retry) to write and flush them."
                : " Earlier writes may not be stored safely. Fix the disk, then use Retry (qcache policy retry) to flush again. No dirty writes remain to replay.") +
                " Once Retry succeeds, apply the settings again.";
        if (state.DirtyBytes != 0)
            return untouched + " The writes not yet on disk stay in RAM: flush the cache, then apply the settings again.";
        return untouched + " Apply the settings again or keep the cache as it is.";
    }

    /// <summary>One line of what the driver reports: enabled, budget, preset, status with the fault code, bytes
    /// not yet on disk (and in flight), and the cache instance and generation the reading belongs to.</summary>
    internal static string DescribeState(WriteCacheState state, ulong? ordering) => FormattableString.Invariant(
        $"{(state.Enabled ? "enabled" : "disabled")} {state.BudgetBytes >> 20} MiB {(state.UnsafeDefer ? "Fast" : "Strict")} cache") +
        (ordering is > 0 ? $" with write ordering mode {ordering}" : "") + " (" + state.RuntimeStatus +
        (state.Faulted || state.LastError != 0 ? FormattableString.Invariant($", error 0x{state.LastError:X8}") : "") + "); " +
        (state.DirtyBytes == 0 ? "no writes waiting in RAM" : FormattableString.Invariant(
            $"{state.DirtyBytes:N0} bytes not yet on disk kept in RAM ({state.InFlightBytes:N0} being written)")) +
        FormattableString.Invariant($"; cache instance {state.Instance}, generation {state.Generation}");

    // Driver order: preset and options only while disabled; Configure frees the old memory before
    // allocating the new size, so it is the step most likely to fail and runs last before Enable.
    private static WriteCacheState SetAndVerify(ICacheControl device, WriteCacheState baseline,
        CacheConfiguration target, ulong? targetMode, IProgress<string>? progress, TimeSpan? settleTimeout)
    {
        var budget = (ulong)target.BudgetMiB << 20;
        device.Control(WriteCacheAction.FlushPolicy, value: target.Preset == CachePreset.Fast ? 1UL : 0UL);
        // Like the preset, ordering changes only on a disabled, empty cache; unchanged, it is left alone.
        if (targetMode is { } mode && device.ReadWriteOrderingMode() != mode)
            SelectWriteOrdering(device, mode);
        device.SetOptions(target.Options);
        var current = device.GetWriteCacheState().BudgetBytes;
        if (current != budget)
            device.Control(budget == 0 ? WriteCacheAction.Release : WriteCacheAction.Configure, budget);
        if (target.Enabled)
            device.Control(WriteCacheAction.Enable);
        // A background barrier can start immediately after Enable completes.
        // Wait on snapshots, not by replaying Disable/Configure/Enable.
        var result = WaitForHealthyState(device.GetWriteCacheState, baseline, progress, settleTimeout);
        if (result.Enabled != target.Enabled || result.BudgetBytes != budget ||
            result.UnsafeDefer != (target.Preset == CachePreset.Fast) || result.Options != target.Options ||
            result.Instance != baseline.Instance || (target.Enabled && !result.Operational) ||
            (targetMode is { } requested && device.ReadWriteOrderingMode() != requested))
            throw new IOException("Driver state does not match the requested configuration.");
        progress?.Report("Configuration applied and verified.");
        return result;
    }

    // The driver refuses briefly (ERROR_BUSY) while a lower TRIM or group flush it already sent finishes.
    internal static void SelectWriteOrdering(ICacheControl device, bool ordering)
        => SelectWriteOrdering(device, ordering ? 1UL : 0UL);

    internal static void SelectWriteOrdering(ICacheControl device, ulong mode, TimeSpan? timeout = null)
    {
        if (mode > 2) throw new ArgumentOutOfRangeException(nameof(mode));
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        if (limit < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        var baseline = device.GetWriteCacheState();
        void Validate()
        {
            var current = device.GetWriteCacheState();
            EnsureHealthy(current);
            if (current.Instance != baseline.Instance || current.DeviceBytes != baseline.DeviceBytes ||
                current.Errors != baseline.Errors || current.Enabled || current.DirtyBytes != 0 || current.InFlightBytes != 0)
                throw new IOException("Ordering selection requires the same healthy, disabled, empty cache with unchanged errors.");
        }
        EnsureHealthy(baseline);
        var timer = Stopwatch.StartNew();
        for (;;)
        {
            Validate();
            try
            {
                device.Control(WriteCacheAction.FlushOrder, value: mode);
                return;
            }
            catch (Win32Exception exception) when (exception.NativeErrorCode == 170)
            {
                Validate(); // A driver fault also returns BUSY; never retry that as a transient flush.
                if (timer.Elapsed >= limit) throw;
                Thread.Sleep(TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(100, (limit - timer.Elapsed).TotalMilliseconds))));
            }
        }
    }

    internal static WriteCacheState WaitForHealthyState(Func<WriteCacheState> read,
        WriteCacheState baseline, IProgress<string>? progress = null, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        if (limit < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        // Reject faults already present in the initial snapshot, even if later cleared.
        try
        {
            EnsureHealthy(baseline);
        }
        catch (CacheDrainingException) { /* Only this transient condition may settle. */ }
        var timer = Stopwatch.StartNew();
        var reported = false;
        while (true)
        {
            var state = read();
            if (state.Instance != baseline.Instance || state.DeviceBytes != baseline.DeviceBytes || state.Errors != baseline.Errors)
                throw new IOException("Driver identity, disk size or error count changed while waiting for configuration state.");
            try
            {
                EnsureHealthy(state);
                return state;
            }
            catch (CacheDrainingException)
            {
                if (timer.Elapsed >= limit)
                    throw new TimeoutException($"Cache remained busy draining for {limit.TotalSeconds:F0} seconds while verifying configuration.");
                if (!reported)
                {
                    progress?.Report($"Waiting for transient draining before verifying configuration (up to {limit.TotalSeconds:F0} seconds).");
                    reported = true;
                }
                Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(200, Math.Max(1, (limit - timer.Elapsed).TotalMilliseconds))));
            }
        }
    }

    public static void EnsureHealthy(WriteCacheState state)
    {
        if (state.Faulted || state.LastError != 0 || state.Removed || state.Suspended)
            throw new IOException("Cache faulted, removed or suspended. Inspect status; no automatic recovery performed.");
        if (state.Draining)
            throw new CacheDrainingException();
    }
}
