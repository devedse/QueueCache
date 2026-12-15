using QueueCache.Management;
using QueueCache.Operations;

namespace QueueCache.Developer.Verification;

public enum SharedBlockMode { Fast, Strict, OrderedFast }

/// <summary>AlignedControl: a whole-block large write beside a 512-byte write in the next block (no shared block).
/// TrailingEdge/LeadingEdge: the large write covers its last/first 4 KiB block partly and the 512-byte write takes
/// another sector of that block. PartiallyValid: TrailingEdge after a third sector of the block was written.</summary>
public enum SharedBlockPattern { AlignedControl, TrailingEdge, LeadingEdge, PartiallyValid }

/// <summary>File offsets of one racing pair. The scenario's files are single NTFS extents whose clusters are 4 KiB
/// multiples, so a file offset's 4 KiB alignment is its volume offset's and the cache's blocks are the file's.</summary>
public sealed record SharedBlockLayout(SharedBlockPattern Pattern, long LargeOffset, int LargeLength, long SmallOffset,
    long? SeedOffset)
{
    public long LargeEnd => LargeOffset + LargeLength;
    /// <summary>The only shape whose payload copy the driver hands to an offloaded-request thread since plan 228.</summary>
    public bool WholeBlocks => LargeOffset % SharedBlockWritePlan.Block == 0 && LargeLength % SharedBlockWritePlan.Block == 0;
    public long SmallBlock => SmallOffset / SharedBlockWritePlan.Block * SharedBlockWritePlan.Block;
    /// <summary>The 512-byte write's 4 KiB block is also (partly) covered by the large write.</summary>
    public bool SharesBlock => SmallBlock < LargeEnd && SmallBlock + SharedBlockWritePlan.Block > LargeOffset;
    public string Name => SharedBlockWritePlan.PatternName(Pattern);
}

/// <summary>Counter deltas of one pattern's racing iterations. Null counters were not reported by the driver.</summary>
public sealed record SharedBlockPhase(SharedBlockMode Mode, SharedBlockPattern Pattern, int Iterations, int Overlapped,
    double Seconds, ulong? OffloadedWrites, ulong? CallerPathWrites, ulong? ForwardedWrites, ulong? Seals,
    ulong AcceptedBytes, bool Healthy);

/// <summary>R2 (plan 228): a large unbuffered write whose first or last 4 KiB cache block it covers only partly,
/// racing a 512-byte write to another sector of that block. Before plan 228 such a write of at least 256 KiB could
/// copy its payload on an offloaded-request thread while the neighbour's write published the shared block and a
/// drainer wrote and retired it. Since then only whole-block writes are offloaded: the partial-edge phases must show
/// no offloaded write copy while the aligned control shows some, and every byte must match through the cache, after
/// an explicit cache flush (read from the disk) and after disable. Concurrent submission is probabilistic; the
/// counters, not the timing, prove which copy path ran.</summary>
public static class SharedBlockWritePlan
{
    public const string Suite = "shared-block-writes";
    public const int Block = 4096, Sector = 512, FileBytes = 1 << 20, Base = 64 * 1024, BudgetMiB = 256;
    /// <summary>The driver's QcCopyOffloadMinBytes (writecache.h): smaller writes are never offloaded.</summary>
    public const int CopyOffloadMinBytes = 256 * 1024;
    /// <summary>One sector more than the offload minimum: 65 cache blocks, the last or first only partly covered.</summary>
    public const int LargeBytes = CopyOffloadMinBytes + Sector;
    public const int MaxIterations = 512, MinIterations = 128;
    public static readonly TimeSpan PhaseLimit = TimeSpan.FromSeconds(60), FlushLimit = TimeSpan.FromSeconds(120);
    public static readonly SharedBlockMode[] Modes = [SharedBlockMode.Fast, SharedBlockMode.Strict, SharedBlockMode.OrderedFast];
    /// <summary>The aligned control first: it shows the offload path is live before the partial-edge phases.</summary>
    public static readonly IReadOnlyList<SharedBlockLayout> Layouts =
    [
        new(SharedBlockPattern.AlignedControl, Base, CopyOffloadMinBytes, Base + CopyOffloadMinBytes + Sector, null),
        new(SharedBlockPattern.TrailingEdge, Base, LargeBytes, Base + CopyOffloadMinBytes + Sector, null),
        new(SharedBlockPattern.LeadingEdge, Base + Block - Sector, LargeBytes, Base + Block - 2 * Sector, null),
        new(SharedBlockPattern.PartiallyValid, Base, LargeBytes, Base + CopyOffloadMinBytes + Sector,
            Base + CopyOffloadMinBytes + 3 * Sector)
    ];

    public static string ModeName(SharedBlockMode mode) => mode switch
    {
        SharedBlockMode.Fast => "fast",
        SharedBlockMode.Strict => "strict",
        SharedBlockMode.OrderedFast => "ordered-fast",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
    public static string PatternName(SharedBlockPattern pattern) => pattern switch
    {
        SharedBlockPattern.AlignedControl => "aligned-control",
        SharedBlockPattern.TrailingEdge => "trailing-edge",
        SharedBlockPattern.LeadingEdge => "leading-edge",
        SharedBlockPattern.PartiallyValid => "partially-valid",
        _ => throw new ArgumentOutOfRangeException(nameof(pattern))
    };
    public static string Operation(SharedBlockMode mode) => Suite + "-" + ModeName(mode);
    public static string CheckPrefix(SharedBlockMode mode) => Suite + "/" + ModeName(mode);
    public static SharedBlockMode ModeOf(string operation) =>
        Modes.Single(mode => Operation(mode) == operation);
    public static bool IsOperation(string operation) => Modes.Any(mode => Operation(mode) == operation);
    /// <summary>Plan 228: one immutable case per mode, in this order.</summary>
    public static IReadOnlyList<IntegrityCase> Cases() =>
        [.. Modes.Select(mode => new IntegrityCase($"{Suite}-v228-{ModeName(mode)}", Operation(mode)))];
    public static SharedBlockLayout Layout(SharedBlockPattern pattern) => Layouts.Single(layout => layout.Pattern == pattern);

    /// <summary>Product-default policies (Eager 2048 KiB x 8, retained writes), so drainers pick up the shared block at once.</summary>
    public static CacheConfiguration Configuration(SharedBlockMode mode) =>
        new(BudgetMiB, mode == SharedBlockMode.Strict ? CachePreset.Strict : CachePreset.Fast)
        {
            WriteOrdering = mode == SharedBlockMode.OrderedFast,
            Options = new CacheOptions()
        };
    /// <summary>Ordered Fast issues the large write as write-through, which seals its group at admission: a later
    /// write to its blocks then needs a new version while its copy may still run.</summary>
    public static bool LargeWriteThrough(SharedBlockMode mode) => mode == SharedBlockMode.OrderedFast;

    /// <summary>A 4Kn volume cannot hold two writes in one cache block: not applicable, never a pass. Other unsupported
    /// targets are rejected by <see cref="ConcurrentSectorOracle.ValidateTarget"/>.</summary>
    public static string? NotApplicable(string fileSystem, uint sectorBytes) =>
        fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && sectorBytes != Sector
            ? $"Not applicable: {sectorBytes}-byte logical sectors. A 4 KiB cache block then holds a single sector, so two " +
              "writes cannot share one; run this suite on a volume with 512-byte logical sectors."
            : null;

    /// <summary>Distinct deterministic patterns per mode, pattern and role (0 large, 1 small, 2 seed, 9 initial file).</summary>
    public static int Seed(SharedBlockMode mode, SharedBlockPattern pattern, int role) =>
        228_000 + (int)mode * 100 + (int)pattern * 10 + role;
    /// <summary>Spreads the 512-byte write's submission over the large write's copy window (0..90 us).</summary>
    public static int SmallDelayMicroseconds(int iteration) => iteration % 16 * 6;

    public static void Apply(byte[] expected, SharedBlockLayout layout, byte[] large, byte[] small, byte[]? seed)
    {
        if (expected.Length != FileBytes || large.Length != layout.LargeLength || small.Length != Sector ||
            (seed is null) != (layout.SeedOffset is null) || seed is { Length: not Sector })
            throw new ArgumentException("Pattern sizes do not match the layout.");
        large.CopyTo(expected, checked((int)layout.LargeOffset));
        small.CopyTo(expected, checked((int)layout.SmallOffset));
        if (seed is not null)
            seed.CopyTo(expected, checked((int)layout.SeedOffset!.Value));
    }

    public static string Region(SharedBlockLayout layout, long offset) =>
        offset >= layout.LargeOffset && offset < layout.LargeEnd ? "large write" :
        offset >= layout.SmallOffset && offset < layout.SmallOffset + Sector ? "512-byte write" :
        layout.SeedOffset is { } seed && offset >= seed && offset < seed + Sector ? "earlier sector of the shared block" :
        layout.SharesBlock && offset / Block * Block == layout.SmallBlock ? "untouched sector of the shared block" : "untouched guard";

    /// <summary>Null when equal; otherwise the first differing offset and what it belongs to.</summary>
    public static string? Mismatch(SharedBlockLayout layout, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> observed)
    {
        if (expected.Length != observed.Length)
            return $"read {observed.Length} bytes, expected {expected.Length}";
        var offset = expected.CommonPrefixLength(observed);
        if (offset == expected.Length)
            return null;
        var differing = 0;
        for (var i = offset; i < expected.Length; i++)
            differing += expected[i] != observed[i] ? 1 : 0;
        return $"first difference at file offset {offset} ({Region(layout, offset)}, cache block {offset / Block * Block}), " +
               $"{differing} differing bytes";
    }

    public static void Validate(SharedBlockPhase phase)
    {
        var layout = Layout(phase.Pattern);
        var name = $"{CheckPrefix(phase.Mode)}/{layout.Name}";
        if (phase.Iterations < MinIterations)
            throw new InvalidDataException($"{name}: only {phase.Iterations} racing pairs completed (at least {MinIterations} within {PhaseLimit.TotalSeconds:F0} s).");
        if (!phase.Healthy)
            throw new InvalidDataException($"{name}: the cache faulted, changed instance or generation, or stopped being operational.");
        var written = (ulong)phase.Iterations * (ulong)(layout.LargeLength + Sector + (layout.SeedOffset is null ? 0 : Sector));
        if (phase.AcceptedBytes < written)
            throw new InvalidDataException($"{name}: the cache accepted {phase.AcceptedBytes} bytes, fewer than the {written} written.");
        if (phase.OffloadedWrites is not { } offloaded)
            throw new InvalidDataException($"{name}: the driver does not report offloaded write copies (diagnostics V16); the copy path is unknown.");
        if (layout.WholeBlocks && offloaded == 0)
            throw new InvalidDataException($"{name}: no whole-block write copy was offloaded, so the run cannot show that the offload path is live.");
        if (!layout.WholeBlocks && offloaded != 0)
            throw new InvalidDataException($"{name}: {offloaded} write copies were offloaded while every large write covered an edge block " +
                "only partly; the shared block was exposed to a byte-disjoint neighbour mid-copy.");
        if (phase.Mode != SharedBlockMode.Strict && phase.ForwardedWrites is not 0)
            throw new InvalidDataException($"{name}: Fast admission forwarded {phase.ForwardedWrites?.ToString() ?? "an unknown number of"} original writes to the disk.");
        if (phase.Mode == SharedBlockMode.OrderedFast && (phase.Seals is not { } seals || seals < (ulong)phase.Iterations))
            throw new InvalidDataException($"{name}: {phase.Seals?.ToString() ?? "unknown"} groups sealed for {phase.Iterations} write-through large writes.");
    }

    public static string Describe(SharedBlockPhase phase)
    {
        var layout = Layout(phase.Pattern);
        return $"{phase.Iterations} racing pairs in {phase.Seconds:F1} s (large write {layout.LargeLength} bytes at {layout.LargeOffset}, " +
            $"512 bytes at {layout.SmallOffset}{(layout.SeedOffset is { } seed ? $" after 512 bytes at {seed}" : "")}" +
            $"{(layout.SharesBlock ? $", shared block {layout.SmallBlock}" : ", no shared block")}); both outstanding together " +
            $"in {phase.Overlapped}; offloaded write copies {phase.OffloadedWrites}, caller-thread writes {phase.CallerPathWrites?.ToString() ?? "n/a"}, " +
            $"forwarded original writes {phase.ForwardedWrites?.ToString() ?? "n/a"}" +
            (phase.Mode == SharedBlockMode.OrderedFast ? $", sealed groups {phase.Seals}" : "") +
            "; every byte of the file matched through the cache after each pair.";
    }

    /// <summary>Exactly one SKIP (not applicable), or every pattern, the flush and the disable check in order, all PASS.</summary>
    public static void ValidateChecks(SharedBlockMode mode, IReadOnlyList<CheckResult> checks)
    {
        var prefix = CheckPrefix(mode);
        if (checks is [{ Result: "SKIP" } skipped] && skipped.Name == prefix + "/not-applicable")
            return;
        var expected = Layouts.Select(layout => $"{prefix}/{layout.Name}").Append(prefix + "/after-flush").Append(prefix + "/after-disable");
        if (!checks.Select(check => check.Name).SequenceEqual(expected) || checks.Any(check => check.Result != "PASS"))
            throw new InvalidDataException($"The {prefix} checks are incomplete, duplicated, out of order or failed.");
    }
}
