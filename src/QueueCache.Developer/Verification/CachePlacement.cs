using System.Diagnostics;
using System.Runtime.Versioning;
using QueueCache.Management;

namespace QueueCache.Developer.Verification;

public static class CachePlacement
{
    public const string Suite = "cache-placement";
    public const string CheckSuite = "cache-placement-check";
    public const ulong ProductFlags = CacheReadBookkeeping.ProductFlags, CandidateFlags = ProductFlags | 16;
    public const int Repeats = 3, Seconds = 5, BudgetMiB = CacheLocality.BudgetMiB;
    private const int MiB = 1 << 20;
    internal const int FileBytes = BudgetMiB / 2 * MiB, BlockBytes = 4096;
    internal const int Sequential = 64, Interleaved = 6, Shuffled = 0;
    public const int Seed = 227;

    internal static IReadOnlyList<CacheExerciseCase> Cases()
    {
        var shapes = new[] { ("read", Interleaved), ("write", Interleaved), ("read", Sequential), ("random-read", Shuffled) };
        var cases = new List<CacheExerciseCase>();
        for (var repeat = 1; repeat <= Repeats; repeat++)
        foreach (var (work, run) in repeat % 2 == 1 ? shapes : shapes.Reverse())
        foreach (var flags in repeat % 2 == 1 ? new[] { ProductFlags, CandidateFlags } : [CandidateFlags, ProductFlags])
            cases.Add(new($"placement-v227-r{repeat}-{work}-{(run == Shuffled ? "shuffled" : $"run{run}")}-flags{flags}",
                work, 1, 8, false, 0, Seconds, repeat, FillRunBlocks: run, CopyFlags: flags));
        return cases;
    }

    public static int[] FillOffsets(int run)
    {
        if (run != Shuffled)
        {
            var withinMiB = CacheLocality.BlockOrder(run);
            return Enumerable.Range(0, FileBytes / MiB)
                .SelectMany(mib => withinMiB.Select(block => mib * MiB + block * BlockBytes)).ToArray();
        }
        var offsets = Enumerable.Range(0, FileBytes / BlockBytes).Select(block => block * BlockBytes).ToArray();
        new Random(Seed).Shuffle(offsets.AsSpan());
        return offsets;
    }

    public static void ValidateRecovery(RecoverySnapshot original)
    {
        if (original.CopyFlags != ProductFlags || original.State.Instance == 0 || original.FlushOrderMode != 0)
            throw new InvalidDataException($"Cache placement requires copy flags {ProductFlags}, a known instance and write ordering off.");
    }

    public static void ValidateOriginal(RecoverySnapshot original, CacheLayoutSnapshot observed)
    {
        ValidateRecovery(original);
        ValidateBoundary(original.State, observed.State, observed.Diagnostics.CopyFlags, ProductFlags);
    }

    // The byte checks deliberately disable and resize the cache. Generation
    // changes are expected between checks, while the instance and mode must stay.
    public static void ValidateCheck(RecoverySnapshot original, CacheLayoutSnapshot observed)
    {
        ValidateRecovery(original);
        if (observed.State.Instance != original.State.Instance || observed.Diagnostics.CopyFlags != CandidateFlags ||
            observed.State.Errors != original.State.Errors || observed.State.LastError != 0)
            throw new InvalidDataException("Placement check changed cache identity, mode or error state.");
    }

    public static void ValidateBoundary(WriteCacheState expected, WriteCacheState observed, ulong? flags, ulong plannedFlags)
    {
        if (plannedFlags is not (ProductFlags or CandidateFlags) || flags != plannedFlags ||
            expected.Instance == 0 || observed.Instance != expected.Instance || observed.Generation != expected.Generation)
            throw new InvalidDataException($"Cache placement boundary changed instance, generation or copy flags (expected flags {plannedFlags}, observed {flags?.ToString() ?? "unavailable"}).");
    }

    public static void ValidateMap(CacheLayoutMap map, ulong instance, WriteCacheState expected, int run, ulong flags)
    {
        if (flags is not (ProductFlags or CandidateFlags) || instance == 0 || instance != expected.Instance || map.Generation != expected.Generation ||
            !map.IsComplete || map.ChunkBytes != 256 * 1024 || (ulong)map.TotalChunks * map.ChunkBytes != expected.PayloadCapacity ||
            map.Used.Sum(n => (int)n) < FileBytes / BlockBytes || map.InOrder is not (>= 0 and <= 1))
            throw new InvalidDataException("Cache placement map is incomplete or disagrees with the scored allocation.");
        // The experiment must also record a candidate that fails to improve placement.
        if (run == Interleaved && flags == CandidateFlags) return;
        if (run == Shuffled && map.InOrder <= 0.05) return;
        CacheLocality.ValidateMap(map, expected.Generation, run);
    }

    internal sealed record MapEvidence(CacheLayoutMap Map, ulong Instance);
    internal sealed record FillEvidence(int RunBlocks, int VerifiedBytes, int Writes, double WriteLoopSeconds,
        CacheLayoutSnapshot Before, CacheLayoutSnapshot After, CacheLayoutSnapshot AfterReadback);

    // Keep these calls together in one traced worker. A volume metadata write
    // between separate workers can refill the deferred cache before the reset.
    // The driver still checks emptiness under its lock. Never retry a refusal.
    public static void Reset(Action<WriteCacheAction> control)
    {
        control(WriteCacheAction.Flush);
        control(WriteCacheAction.DropClean);
        control(WriteCacheAction.LabResetFreeOrder);
    }

    public static void ValidateStart(CacheLayoutSnapshot before)
    {
        // File-open metadata may occupy a few slots after DropClean. Limit it to
        // one chunk and require a full file's worth of new slots after the fill.
        var s = before.State;
        if (!s.Operational || !s.UnsafeDefer || s.BudgetBytes != (ulong)BudgetMiB * MiB ||
            s.Options?.Drain != DrainAlgorithm.Deferred || before.Diagnostics.FlushOrder?.Mode != 0 ||
            s.Generation == 0 || s.OccupiedSlots > CacheLayoutMap.SlotsPerChunk || before.Performance.TimingEnabled != 0)
            throw new InvalidDataException("Cache placement requires a fresh Fast allocation with timing off.");
    }

    [SupportedOSPlatform("windows")]
    internal static FillEvidence Fill(CacheDevice device, string path, int run, ulong flags)
    {
        var offsets = FillOffsets(run);
        using var source = new AlignedMemory(FileBytes);
        using var actual = new AlignedMemory(MiB);
        var payload = source.GetSpan();
        new Random(Seed).NextBytes(payload);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, (FileOptions)0x20000000);
        if (RandomAccess.GetLength(file) != FileBytes)
            throw new IOException("Unexpected cache placement file size.");

        CacheLayoutSnapshot Snapshot() => new(device.GetWriteCacheState(), device.GetPerformance(), device.GetDiagnostics());
        var before = Snapshot();
        ValidateBoundary(before.State, before.State, before.Diagnostics.CopyFlags, flags);
        ValidateStart(before);
        var timer = Stopwatch.StartNew();
        foreach (var offset in offsets)
            RandomAccess.Write(file, payload.Slice(offset, BlockBytes), offset);
        timer.Stop();
        var after = Snapshot();
        ValidateBoundary(before.State, after.State, after.Diagnostics.CopyFlags, flags);
        CacheExerciseEvidence.Validate(before, after, FileBytes, "write", false);
        if (after.State.OccupiedSlots < before.State.OccupiedSlots + FileBytes / BlockBytes)
            throw new InvalidDataException("Placement fill did not allocate the complete file.");

        for (var offset = 0; offset < FileBytes; offset += MiB)
            if (RandomAccess.Read(file, actual.GetSpan(), offset) != MiB || !payload.Slice(offset, MiB).SequenceEqual(actual.GetSpan()))
                throw new InvalidDataException($"Cache placement fill readback failed at offset {offset}.");
        var readback = Snapshot();
        ValidateBoundary(before.State, readback.State, readback.Diagnostics.CopyFlags, flags);
        CacheExerciseEvidence.Validate(after, readback, FileBytes, "read", false);
        return new(run, FileBytes, offsets.Length, timer.Elapsed.TotalSeconds, before, after, readback);
    }
}
