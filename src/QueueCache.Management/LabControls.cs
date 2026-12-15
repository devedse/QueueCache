namespace QueueCache.Management;

/// <summary>Stabilization R12: the driver controls only a Lab build has (fault injection, delays, the drain gate,
/// the free-order reset, the TRIM hold, forced-unit-access ordering, synthetic page-file ranges and the RAM disk's
/// allocation-failure simulation). A Distribution build compiles them out and refuses them with ERROR_NOT_SUPPORTED,
/// whatever the value, before changing anything; its volume filter reports itself in
/// <see cref="WriteCacheState.DistributionBuild"/>. Every other control works the same in both builds.</summary>
public static class LabControls
{
    /// <summary>QC_STATE.Flags bit of a Distribution build (native QcStateDistribution).</summary>
    public const uint DistributionFlag = 8192;
    /// <summary>ERROR_NOT_SUPPORTED, from the driver's STATUS_NOT_SUPPORTED.</summary>
    public const int NotSupportedError = 50;

    /// <summary>Whether this control needs a Lab build (the driver's QcLabOnlyControl).</summary>
    public static bool Requires(WriteCacheAction action, ulong value) => action switch
    {
        WriteCacheAction.LabDelay or WriteCacheAction.LabFault or WriteCacheAction.LabGate or WriteCacheAction.LabResetFreeOrder => true,
        WriteCacheAction.LabTrimMode => (value & 4) != 0,
        WriteCacheAction.FlushOrder => value == 2,
        _ => false
    };

    /// <summary>Clearing a delay, fault or gate. Nothing can arm one in a Distribution build, so there it is already
    /// clear: the refusal is the requested state, and cleanup code works on both builds.</summary>
    public static bool Clears(WriteCacheAction action, ulong value) =>
        value == 0 && (action is WriteCacheAction.LabDelay or WriteCacheAction.LabFault or WriteCacheAction.LabGate);

    public enum Outcome { Failed, AlreadyClear, Unavailable }

    /// <summary>What a refused control means. <paramref name="distribution"/> reads the driver's state; it is asked
    /// only when the driver refused a lab control as unsupported, which a Lab driver also does for a reason of its
    /// own (forced-unit-access ordering on a disk without write-through): that stays an ordinary failure.</summary>
    public static Outcome Resolve(WriteCacheAction action, ulong value, int error, Func<bool> distribution)
    {
        if (error != NotSupportedError || !Requires(action, value) || !distribution())
            return Outcome.Failed;
        return Clears(action, value) ? Outcome.AlreadyClear : Outcome.Unavailable;
    }

    /// <summary>Logged by <c>qcache developer verify</c> when the target's driver is a Distribution build.</summary>
    public const string RunnerNotice = "The driver is a Distribution build: its lab controls are compiled out, so a case " +
        "that needs a delay, fault, gate or other lab hook fails with that reason; run verification on a Lab build.";

    public static string Message(string control) =>
        $"Lab controls are not available in this Distribution build of the QueueCache driver: {control} needs a Lab build.";

    /// <summary>The build variant a QueueCache driver records in its version resource (Comments, driver/qcache/qcache.rc):
    /// Lab or Distribution; null for a driver built before R12 (all were Lab) or any other file.</summary>
    public static string? VariantOf(string? comments) => comments switch
    {
        "QueueCache variant Lab" => "Lab",
        "QueueCache variant Distribution" => "Distribution",
        _ => null
    };

    public static string Describe(WriteCacheAction action) => action switch
    {
        WriteCacheAction.LabTrimMode => "the TRIM hold (lab-trim-mode bit 4)",
        WriteCacheAction.FlushOrder => "forced-unit-access write ordering (lab-flush-order 2)",
        _ => action.ToString()
    };
}

/// <summary>A lab control that a Distribution build of the driver refused (stabilization R12). Deliberately not a
/// <see cref="System.ComponentModel.Win32Exception"/>: code that tolerates an older driver's refusal cannot mistake it
/// for one, so a test that needs the control fails with this message instead of passing without it.</summary>
public sealed class LabControlsUnavailableException(string control, Exception? inner = null)
    : NotSupportedException(LabControls.Message(control), inner);
