using System.Buffers.Binary;
using QueueCache.Operations;

namespace QueueCache.Developer.Verification;

/// <summary>One reply of the Lab power device (driver/powerlab/powerlab.h, QC_POWER_LAB_STATUS). Sequence fields are
/// values of one per-device counter, 0 until the event happened.</summary>
public sealed record DevicePowerSample(
    ulong Instance, ulong Capacity, ulong SectorBytes,
    ulong Sequence, ulong LastWrite, ulong LastFlush, ulong D3Arrival, ulong D0Arrival,
    ulong WriteAttempts, ulong FlushAttempts, ulong WritesWhileD3, ulong FlushesWhileD3, ulong OutstandingAtD3,
    ulong RequestedState, ulong CompletedState, ulong CompletionStatus, ulong PowerState, ulong Pending, ulong CompletionSequence,
    ulong HoldOffset, ulong FailOffset, ulong HoldArrival, ulong HoldActive, ulong HoldCompleted, ulong FailArrival, ulong FailCompleted,
    ulong HoldTimeouts, ulong FailWaitTimeouts, ulong LastWriteOffset, ulong LastWriteLength)
{
    public bool Disarmed => HoldOffset == ulong.MaxValue && FailOffset == ulong.MaxValue;
}

/// <summary>Stabilization R3/R3a on a real device stack: the Lab power device below the QueueCache filter receives
/// D3 and D0 that Windows' power manager sends on request, while Windows stays awake. Host-safe; the Windows side is
/// <see cref="DevicePowerScenario"/>.</summary>
public static class DevicePowerPlan
{
    public const string Suite = "device-power";
    public const string CaseId = "device-power-v237";
    public const string Restore = "device-power-restore";
    /// <summary>Written before the run installs the device; restoration then requires it to be gone.</summary>
    public const string Journal = "device-power-journal.json";
    public const string Healthy = "device-power/healthy";
    public const string HeldFailure = "device-power/failed-drain-outstanding-write";
    public const ulong D0 = 1, D3 = 4;
    public const int Fields = 32;
    public const int ReplyBytes = Fields * sizeof(ulong);
    public const ulong Capacity = 1UL << 20, Sector = 512, Block = 4096;
    public const int IoDeviceError = unchecked((int)0xC0000185);
    /// <summary>The healthy cycle writes one full block here.</summary>
    public const long HealthyBlock = 0;
    /// <summary>The failure cycle: a sparse block (sectors 0 and 2, so two lower runs) whose first run the device holds,
    /// and a full block on another drainer whose lower write fails while that run is held.</summary>
    public const long SparseBlock = 0x4000, SparseSecondRun = SparseBlock + 2 * (long)Sector, FailedBlock = 0x8000;
    public const int DrainParallelism = 2;
    /// <summary>How long a held write stays held after the failure, so a power-down that does not wait for it
    /// reaches the device first. The device's own limit is 10 s.</summary>
    public static readonly TimeSpan HoldWindow = TimeSpan.FromSeconds(5);

    public static DevicePowerSample Decode(ReadOnlySpan<byte> reply)
    {
        if (reply.Length != ReplyBytes)
            throw new InvalidDataException($"The Lab power device answered {reply.Length} bytes, not {ReplyBytes}.");
        var at = new ulong[Fields];
        for (var i = 0; i < Fields; ++i)
            at[i] = BinaryPrimitives.ReadUInt64LittleEndian(reply[(i * sizeof(ulong))..]);
        if (at[0] != 1 || at[1] != ReplyBytes)
            throw new InvalidDataException($"Unsupported Lab power device ABI {at[0]} ({at[1]} bytes).");
        var sample = new DevicePowerSample(at[2], at[3], at[4], at[5], at[6], at[7], at[8], at[9], at[10], at[11], at[12],
            at[13], at[14], at[15], at[16], at[17], at[18], at[19], at[20], at[21], at[22], at[23], at[24], at[25], at[26],
            at[27], at[28], at[29], at[30], at[31]);
        if (sample.Instance == 0 || sample.Capacity != Capacity || sample.SectorBytes != Sector || sample.Pending > 1 ||
            sample.HoldActive > 1 || sample.CompletionStatus > uint.MaxValue)
            throw new InvalidDataException("The Lab power device reply is not a valid status.");
        return sample;
    }

    /// <summary>A completed request to <paramref name="requested"/>: it arrived at the device after <paramref name="before"/>,
    /// the power manager reported the device's success, and nothing reached the device below D0.</summary>
    public static void ValidateTransition(DevicePowerSample before, DevicePowerSample after, ulong requested)
    {
        var arrival = requested == D3 ? after.D3Arrival : after.D0Arrival;
        var other = requested == D3 ? (before.D0Arrival, after.D0Arrival) : (before.D3Arrival, after.D3Arrival);
        if (requested is not (D0 or D3) || after.Instance != before.Instance)
            throw new InvalidDataException("Unexpected power state or a different Lab power device.");
        if (after.Pending != 0 || after.RequestedState != requested || after.CompletedState != requested ||
            after.CompletionStatus != 0 || after.PowerState != requested)
            throw new InvalidDataException($"The request for D{(requested == D3 ? 3 : 0)} did not complete successfully " +
                $"(completed state {after.CompletedState}, status 0x{after.CompletionStatus:X8}, device state {after.PowerState}).");
        if (arrival <= before.Sequence || after.CompletionSequence <= arrival || other.Item1 != other.Item2)
            throw new InvalidDataException("The device did not receive exactly this power request before its completion.");
        if (after.WritesWhileD3 != before.WritesWhileD3 || after.FlushesWhileD3 != before.FlushesWhileD3)
            throw new InvalidDataException($"{after.WritesWhileD3 - before.WritesWhileD3} writes and " +
                $"{after.FlushesWhileD3 - before.FlushesWhileD3} flushes reached the device below D0.");
    }

    /// <summary>Healthy power-down: the drain's write and the disk flush reached the device, in that order, before D3.</summary>
    public static void ValidateHealthyPowerDown(DevicePowerSample before, DevicePowerSample down)
    {
        ValidateTransition(before, down, D3);
        if (down.WriteAttempts != before.WriteAttempts + 1 || down.FlushAttempts != before.FlushAttempts + 1 ||
            down.LastWrite <= before.Sequence || down.LastFlush <= down.LastWrite || down.D3Arrival <= down.LastFlush ||
            down.OutstandingAtD3 != 0 || down.LastWriteOffset != HealthyBlock || down.LastWriteLength != Block)
            throw new InvalidDataException($"Expected one drain write of the block, then one flush, then D3 (writes +{down.WriteAttempts - before.WriteAttempts}, " +
                $"flushes +{down.FlushAttempts - before.FlushAttempts}; order write {down.LastWrite}, flush {down.LastFlush}, D3 {down.D3Arrival}).");
    }

    /// <summary>R3a: the failure happened while the first sparse run was held. D3 then reached the device only after the
    /// held run completed and the second run arrived, with no write outstanding, and no flush (the drain had failed).
    /// <paramref name="held"/> is the sample taken at the end of <see cref="HoldWindow"/>, before release.</summary>
    public static void ValidateHeldPowerDown(DevicePowerSample before, DevicePowerSample held, DevicePowerSample down)
    {
        if (held.HoldArrival <= before.Sequence || held.HoldActive != 1 || held.FailArrival <= before.Sequence ||
            held.FailCompleted <= held.HoldArrival || held.HoldTimeouts != before.HoldTimeouts ||
            held.FailWaitTimeouts != before.FailWaitTimeouts || !held.Disarmed)
            throw new InvalidDataException($"The failure did not happen while the first sparse run was held (hold {held.HoldArrival}, " +
                $"active {held.HoldActive}, failure {held.FailArrival}/{held.FailCompleted}, timeouts {held.HoldTimeouts}/{held.FailWaitTimeouts}).");
        if (held.D3Arrival != before.D3Arrival)
            throw new InvalidDataException($"D3 reached the device {held.D3Arrival} while the first sparse run was still held " +
                $"(held at {held.HoldArrival}): the power-down did not wait for an outstanding drain write.");
        ValidateTransition(before, down, D3);
        if (down.HoldTimeouts != before.HoldTimeouts || down.HoldCompleted <= held.Sequence)
            throw new InvalidDataException("The held run was not completed by its release.");
        if (down.OutstandingAtD3 != 0 || down.D3Arrival <= down.HoldCompleted || down.D3Arrival <= down.LastWrite)
            throw new InvalidDataException($"D3 arrived with {down.OutstandingAtD3} writes outstanding (held run completed {down.HoldCompleted}, " +
                $"last write {down.LastWrite}, D3 {down.D3Arrival}).");
        if (down.WriteAttempts != before.WriteAttempts + 3 || down.LastWrite <= down.HoldCompleted ||
            down.LastWriteOffset != SparseSecondRun || down.LastWriteLength != Sector)
            throw new InvalidDataException($"Expected the held run, the failed block and then the second sparse run " +
                $"(writes +{down.WriteAttempts - before.WriteAttempts}, last write {down.LastWrite} at {down.LastWriteOffset} for {down.LastWriteLength} bytes, " +
                $"held run completed {down.HoldCompleted}).");
        if (down.FlushAttempts != before.FlushAttempts)
            throw new InvalidDataException("A failed drain must not flush the disk before D3.");
    }

    /// <summary>Expected bytes of the block at <paramref name="block"/> after the two cycles. Each pattern byte names
    /// its block, so a misplaced write is visible.</summary>
    public static byte[] Expected(long block)
    {
        var bytes = new byte[Block];
        switch (block)
        {
            case HealthyBlock:
                Array.Fill(bytes, Pattern(block));
                break;
            case SparseBlock:
                bytes.AsSpan(0, (int)Sector).Fill(Pattern(block));
                bytes.AsSpan(2 * (int)Sector, (int)Sector).Fill(Pattern(block));
                break;
            case FailedBlock:
                Array.Fill(bytes, Pattern(block));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(block));
        }
        return bytes;
    }

    public static byte Pattern(long block) => (byte)(0x51 + (block >> 14));

    public static void ValidateChecks(IReadOnlyList<CheckResult>? checks)
    {
        if (checks is not [{ Name: Healthy, Result: "PASS" }, { Name: HeldFailure, Result: "PASS" }])
            throw new InvalidDataException("Both the healthy and the failed-drain device power checks must pass.");
    }
}
