using System.Diagnostics;
using System.Runtime.Versioning;
using QueueCache.Management;

namespace QueueCache.Developer.Verification;

/// <summary>Vary placement during preparation only. Every score uses the same file, addresses and queue depth.</summary>
public static class CacheLocality
{
    public const string Suite = "cache-locality";
    public const int BudgetMiB = 512;
    private const int FileMiB = BudgetMiB / 2;
    private const int Block = 4096;
    private const int Sequential = 64, Interleaved = 6;

    public static IReadOnlyList<CacheExerciseCase> Cases(VerificationOptions options)
    {
        var cases = new List<CacheExerciseCase>();
        for (var repeat = 1; repeat <= options.Repeats; repeat++)
        foreach (var workload in new[] { "read", "write" })
        foreach (var run in repeat % 2 == 1 ? new[] { Sequential, Interleaved } : [Interleaved, Sequential])
            cases.Add(new($"locality-v226-r{repeat}-{workload}-run{run}", workload, 1, 8, false, 0,
                options.DurationSeconds, repeat, FillRunBlocks: run));
        return cases;
    }

    // One writer, four 256 KiB lanes per MiB. Taking six blocks per turn
    // (four on the last turn) leaves 52 or 53 of 63 links in order in aligned chunks.
    public static int[] BlockOrder(int run)
    {
        if (run is not (Sequential or Interleaved)) throw new ArgumentOutOfRangeException(nameof(run));
        var order = new List<int>(256);
        for (var first = 0; first < 64; first += run)
        for (var lane = 0; lane < 4; lane++)
        for (var i = first; i < Math.Min(first + run, 64); i++)
            order.Add(lane * 64 + i);
        return order.ToArray();
    }

    public static void ValidateMap(CacheLayoutMap map, ulong generation, int run)
    {
        if (!map.IsComplete || map.Generation != generation || map.Used.Sum(n => (int)n) < FileMiB * 256 ||
            map.InOrder is not double order || !(run switch
            {
                Sequential => order >= 0.97,
                Interleaved => order is >= 0.81 and <= 0.87,
                _ => false
            }))
            throw new InvalidDataException($"Missing or unexpected RAM layout for run {run}: {map.InOrder:P2}.");
    }

    [SupportedOSPlatform("windows")]
    internal static object Fill(CacheDevice device, string path, int run)
    {
        var order = BlockOrder(run);
        const int mib = 1 << 20;
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, (FileOptions)0x20000000);
        if (RandomAccess.GetLength(file) != FileMiB * mib)
            throw new IOException("Unexpected locality file size.");
        using var source = new AlignedMemory(mib);
        using var actual = new AlignedMemory(mib);
        // Verify the same offset-dependent payload under both permutations before DiskSpd.
        CacheLayoutSnapshot Snapshot() => new(device.GetWriteCacheState(), device.GetPerformance(), device.GetDiagnostics());
        var before = Snapshot();
        var elapsed = new Stopwatch();
        var random = new Random(226);
        for (int i = 0; i < FileMiB; i++)
        {
            random.NextBytes(source.GetSpan());
            elapsed.Start();
            foreach (var block in order)
                RandomAccess.Write(file, source.GetSpan().Slice(block * Block, Block), i * mib + block * Block);
            elapsed.Stop();
        }
        var after = Snapshot();
        CacheExerciseEvidence.Validate(before, after, FileMiB * mib, "write", false);
        random = new Random(226);
        for (int i = 0; i < FileMiB; i++)
        {
            random.NextBytes(source.GetSpan());
            if (RandomAccess.Read(file, actual.GetSpan(), i * mib) != mib || !source.GetSpan().SequenceEqual(actual.GetSpan()))
                throw new InvalidDataException($"Locality fill read-back failed at MiB {i}.");
        }
        return new { RunBlocks = run, VerifiedBytes = FileMiB * mib, Writes = FileMiB * order.Length,
            WriteLoopSeconds = elapsed.Elapsed.TotalSeconds, Before = before, After = after };
    }
}
