using System.Buffers.Binary;
using QueueCache.Management;
using QueueCache.Operations;

namespace QueueCache.Developer.Verification;

/// <summary>The Windows control a reset phase sends to the owned RAM disk's physical drive.</summary>
public enum RamResetControl { StorageResetBus, BreakReservation }

/// <summary>The provider's counters around one phase: admitted SCSI write bytes and errors (every provider) and admitted
/// SCSI write requests (null when the provider predates statistics).</summary>
public sealed record RamResetCounters(ulong WriteBytes, ulong Errors, ulong? WriteRequests);

/// <summary>One phase on the owned raw RAM disk. <see cref="Writes"/> counts writes that succeeded and read back equal;
/// <see cref="Failure"/> is the first write, read or byte failure of any writer.</summary>
public sealed record RamResetPhase(string Name, RamResetControl? Control, int Writers, long Writes, double Seconds,
    int ResetsIssued, int ResetsAccepted, int[] RefusedErrors, double[] ResetMilliseconds,
    RamResetCounters Before, RamResetCounters After, string? Failure);

/// <summary>R4 (plan 229): a Storport bus reset while the RAM disk provider's workers have large writes queued. Such a
/// write waits in a worker queue after StartIo returned; before plan 229's provider the reset callback did nothing, so a
/// reset left those requests to the workers. Since then the reset completes every write still waiting in a queue with
/// SRB_STATUS_BUS_RESET and the class driver retries it, while writes a worker already copies complete normally.
/// Every completed write is read back; the provider's admitted write bytes then exceed the written bytes by exactly the
/// retried requests, which is the witness that a reset completed queued writes (zero on an older provider).</summary>
public static class RamResetPlan
{
    public const string Suite = "ram-reset", Operation = "ram-reset", CaseId = "ram-reset-v229";
    /// <summary>A raw, unpartitioned private disk: nothing but this scenario writes to it.</summary>
    public const ulong CapacityBytes = 96UL << 20;
    public const uint SectorBytes = 512;
    /// <summary>One SCSI write each: the provider's largest transfer, above its 128 KiB worker minimum.</summary>
    public const int SlotBytes = 1 << 20;
    /// <summary>The provider runs one worker per processor, at most 16; four writers per worker keep its queue occupied.</summary>
    public const int WritersPerWorker = 4, MaxWorkers = 16, MaxResets = 16;
    public const byte ControlTag = 1, AfterTag = 4;
    public static readonly TimeSpan ControlTime = TimeSpan.FromSeconds(3), WarmUpLimit = TimeSpan.FromSeconds(2),
        ResetPhaseLimit = TimeSpan.FromSeconds(15), ResetGap = TimeSpan.FromMilliseconds(25),
        DrainLimit = TimeSpan.FromSeconds(60), SettleTime = TimeSpan.FromMilliseconds(200), GateLimit = TimeSpan.FromSeconds(30);
    /// <summary>IOCTL_STORAGE_RESET_BUS and IOCTL_STORAGE_BREAK_RESERVATION (read access). Storport's documented hierarchical
    /// reset for the latter tries the logical unit, then the target, then the bus; the provider fails both SRB resets, so
    /// the bus reset follows. Which of them reaches HwStorResetBus is what each phase's witness reports.</summary>
    public const uint StorageResetBus = 0x2D5000, StorageBreakReservation = 0x2D5014;
    public static readonly RamResetControl[] Controls = [RamResetControl.StorageResetBus, RamResetControl.BreakReservation];
    public static readonly string[] CheckNames =
        [Suite + "/control", Suite + "/resets-under-load", Suite + "/queued-writes-reset", Suite + "/after-reset", Suite + "/teardown"];

    public static IReadOnlyList<IntegrityCase> Cases() => [new(CaseId, Operation)];

    // Both controls can reset the whole path. Count every provider slot, even unpublished disks.
    public static void RequireEmptyAdapter(IReadOnlyList<RamDiskSnapshot> disks)
    {
        if (disks is not [])
            throw new InvalidDataException("ram-reset requires an empty, dedicated RAM disk adapter before creation.");
    }

    public static void RequireExclusiveDisk(IReadOnlyList<RamDiskSnapshot> disks, RamDiskSnapshot owned,
        int port, ReadOnlySpan<byte> address)
    {
        if (disks is not [var disk] || disk.Flags != RamDiskFlags.Published ||
            disk.FreezeOwner != Guid.Empty || disk.ReservedBytes != owned.ReservedBytes)
            throw new InvalidDataException("Refusing ram-reset: the adapter must contain only the published, writable Standard test disk.");
        // Write generation and traffic counters change throughout the phase.
        disk.RequireSameCreation(owned);
        if (address.Length != 8 || BinaryPrimitives.ReadUInt32LittleEndian(address) != 8 ||
            address[4] != port || address[5] != 0 || address[6] != 0 || address[7] != owned.Slot)
            throw new InvalidDataException("Refusing ram-reset: the SCSI address does not match the test adapter, path, target and slot.");
    }

    public static int Writers(int processors) => WritersPerWorker * Math.Clamp(processors, 1, MaxWorkers);
    /// <summary>Slots start after the first MiB and end before the last, where a partition table would be.</summary>
    public static long SlotOffset(int slot) =>
        slot >= 0 && (ulong)(slot + 3) * SlotBytes <= CapacityBytes ? (long)(slot + 1) * SlotBytes : throw new ArgumentOutOfRangeException(nameof(slot));
    public static byte Tag(RamResetControl control) => (byte)(2 + (int)control);
    public static string Name(RamResetControl control) => control == RamResetControl.StorageResetBus ? "storage-reset-bus" : "break-reservation";
    public static uint Code(RamResetControl control) => control == RamResetControl.StorageResetBus ? StorageResetBus : StorageBreakReservation;

    /// <summary>STORAGE_BUS_RESET_REQUEST (the path ID) or STORAGE_BREAK_RESERVATION_REQUEST (length, then the address).</summary>
    public static byte[] Request(RamResetControl control, byte pathId, byte targetId, byte lun)
    {
        if (control == RamResetControl.StorageResetBus) return [pathId];
        var request = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(request, 8);
        request[5] = pathId; request[6] = targetId; request[7] = lun;
        return request;
    }

    /// <summary>Every 8-byte word of every write is unique: tag, slot, generation and word index.</summary>
    public static ulong Word(byte tag, int slot, uint generation, int index) =>
        (ulong)tag << 56 | (ulong)(byte)slot << 48 | (ulong)(generation & 0xFFFFFF) << 24 | (uint)index;
    public static void Fill(Span<byte> buffer, byte tag, int slot, uint generation)
    {
        if (buffer.Length != SlotBytes || tag == 0 || slot is < 0 or > 255 || generation is 0 or > 0xFFFFFF)
            throw new ArgumentException("Invalid RAM reset pattern.");
        for (var i = 0; i < SlotBytes / 8; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(buffer[(i * 8)..], Word(tag, slot, generation, i));
    }
    /// <summary>Null when equal; otherwise the first differing word and whose write it holds.</summary>
    public static string? Mismatch(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> observed)
    {
        if (expected.Length != observed.Length) return $"read {observed.Length} bytes, expected {expected.Length}";
        var offset = expected.CommonPrefixLength(observed);
        if (offset == expected.Length) return null;
        var word = offset / 8 * 8;
        static string Describe(ulong value) =>
            $"tag {value >> 56}, slot {(value >> 48) & 0xFF}, generation {(value >> 24) & 0xFFFFFF}, word {value & 0xFFFFFF}";
        return $"first difference at byte {offset}: expected {Describe(BinaryPrimitives.ReadUInt64LittleEndian(expected[word..]))}, " +
               $"found {Describe(BinaryPrimitives.ReadUInt64LittleEndian(observed[word..]))}";
    }

    /// <summary>Admitted write bytes beyond the bytes written: requests a reset completed and the class driver sent again.
    /// The provider counts a write when StartIo admits it, so only a non-success completion makes the class driver resend
    /// one (the disk is never frozen or read-only here).</summary>
    public static ulong ResetCompletedBytes(RamResetPhase phase)
    {
        var written = checked((ulong)phase.Writes * SlotBytes);
        if (phase.After.Errors != phase.Before.Errors)
            throw new InvalidDataException($"{phase.Name}: the provider counted {phase.After.Errors - phase.Before.Errors} SCSI errors.");
        if (phase.After.WriteBytes < phase.Before.WriteBytes || phase.After.WriteBytes - phase.Before.WriteBytes < written)
            throw new InvalidDataException($"{phase.Name}: the provider admitted fewer write bytes than were written and read back.");
        return phase.After.WriteBytes - phase.Before.WriteBytes - written;
    }
    /// <summary>Write requests beyond the written ones, using the requests per write the control phase measured; null without
    /// statistics or when the control phase did not show a whole number of requests per write.</summary>
    public static ulong? ResetCompletedRequests(RamResetPhase phase, RamResetPhase control)
    {
        if (phase.Before.WriteRequests is not { } before || phase.After.WriteRequests is not { } after ||
            control.Before.WriteRequests is not { } controlBefore || control.After.WriteRequests is not { } controlAfter ||
            control.Writes <= 0 || after < before || controlAfter < controlBefore)
            return null;
        var perWrite = (controlAfter - controlBefore) / (ulong)control.Writes;
        if (perWrite == 0 || perWrite * (ulong)control.Writes != controlAfter - controlBefore || after - before < perWrite * (ulong)phase.Writes)
            return null;
        return after - before - perWrite * (ulong)phase.Writes;
    }

    /// <summary>No resets: every write read back equal and the admitted bytes match the written bytes exactly, so no other
    /// writer shares the disk and a later surplus can only be resent requests.</summary>
    public static CheckResult ControlCheck(RamResetPhase phase)
    {
        var name = CheckNames[0];
        if (phase.Failure is not null) return new(name, "FAIL", phase.Failure);
        if (phase.Writes == 0) return new(name, "FAIL", "No write completed in the control phase.");
        try
        {
            var surplus = ResetCompletedBytes(phase);
            if (surplus != 0)
                return new(name, "FAIL", $"The provider admitted {surplus} write bytes more than the {phase.Writes} 1 MiB writes without any reset: the witness cannot be attributed.");
        }
        catch (InvalidDataException ex) { return new(name, "FAIL", ex.Message); }
        return new(name, "PASS", $"{phase.Writes} 1 MiB writes from {phase.Writers} writers in {phase.Seconds:F1} s, each read back equal; " +
            $"admitted write bytes equal the written bytes{(phase.After.WriteRequests is { } r && phase.Before.WriteRequests is { } b ? $" ({r - b} requests)" : "")}.");
    }

    /// <summary>Both reset phases: every write succeeded and read back equal, the counters are consistent, and Windows
    /// accepted at least one reset control.</summary>
    public static CheckResult ResetsCheck(IReadOnlyList<RamResetPhase> phases, RamResetPhase control)
    {
        var name = CheckNames[1];
        if (phases.Count != Controls.Length || !phases.Select(p => p.Control).SequenceEqual(Controls.Select(c => (RamResetControl?)c)))
            return new(name, "FAIL", "A reset phase is missing or out of order.");
        if (phases.FirstOrDefault(p => p.Failure is not null) is { } failed) return new(name, "FAIL", $"{failed.Name}: {failed.Failure}");
        var parts = new List<string>();
        foreach (var phase in phases)
        {
            ulong surplus;
            try { surplus = ResetCompletedBytes(phase); }
            catch (InvalidDataException ex) { return new(name, "FAIL", ex.Message); }
            var requests = ResetCompletedRequests(phase, control);
            var refused = phase.RefusedErrors.Length == 0 ? "" :
                $", refused {phase.RefusedErrors.Length} (Win32 {string.Join("/", phase.RefusedErrors.Distinct())})";
            var latency = phase.ResetMilliseconds.Length == 0 ? "" : $", {phase.ResetMilliseconds.Max():F1} ms longest";
            parts.Add($"{phase.Name}: {phase.ResetsAccepted} of {phase.ResetsIssued} resets accepted{refused}{latency}; " +
                $"{phase.Writes} writes from {phase.Writers} writers in {phase.Seconds:F1} s, each read back equal; " +
                $"{surplus} write bytes{(requests is { } n ? $" ({n} requests)" : "")} completed by a reset and sent again");
        }
        if (phases.Sum(p => p.ResetsAccepted) == 0)
            return new(name, "FAIL", "Windows refused every reset control: " + string.Join("; ", parts));
        return new(name, "PASS", string.Join("; ", parts) + ".");
    }

    /// <summary>The R4 witness: at least one reset completed writes that were still queued. An older provider, or a reset
    /// that never reaches HwStorResetBus while writes wait, fails here.</summary>
    public static CheckResult QueuedWritesCheck(IReadOnlyList<RamResetPhase> phases)
    {
        var name = CheckNames[2];
        ulong total = 0; var reached = new List<string>();
        foreach (var phase in phases)
        {
            ulong surplus;
            try { surplus = ResetCompletedBytes(phase); }
            catch (InvalidDataException ex) { return new(name, "FAIL", ex.Message); }
            total += surplus;
            if (surplus > 0) reached.Add(phase.Name);
        }
        return total > 0
            ? new(name, "PASS", $"{total} write bytes were completed by a reset while queued and written again by the class driver ({string.Join(", ", reached)}).")
            : new(name, "FAIL", "No reset completed a queued write: the provider leaves queued writes to its workers (0.4.932.1 and earlier), " +
                "or no accepted reset reached HwStorResetBus while writes waited. The reset path was not exercised.");
    }

    /// <summary>The five checks in order: reset phases PASS; nothing missing, duplicated or failed.</summary>
    public static void ValidateChecks(IReadOnlyList<CheckResult> checks)
    {
        if (!checks.Select(check => check.Name).SequenceEqual(CheckNames) || checks.Any(check => check.Result != "PASS"))
            throw new InvalidDataException($"The {Suite} checks are incomplete, duplicated, out of order or failed.");
    }
}
