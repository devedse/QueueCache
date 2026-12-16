using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using QueueCache.Developer.FileTests;
using QueueCache.Management;
using QueueCache.Operations;

namespace QueueCache.Developer.Verification;

/// <summary>Two neighboring sectors share one 4K cache block; their untouched bytes are guards.
/// Concurrent submission is exercised, not a forced kernel ordering or lower-I/O proof.</summary>
[SupportedOSPlatform("windows")]
public static class ConcurrentSectorOracle
{
    public static void ValidateTarget(string fileSystem, uint sector, uint sectorsPerCluster)
    {
        if (!fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || sector != 512 ||
            sectorsPerCluster == 0 || (ulong)sector * sectorsPerCluster % 4096 != 0)
            throw new NotSupportedException("Concurrent shared-block sector oracle requires NTFS, 512-byte logical sectors and clusters aligned to 4K.");
    }

    public static void ValidateDisabled(WriteCacheState active, WriteCacheState drained)
    {
        // Disable drains, clears clean slots and advances Generation once. It retains
        // the instance and allocation; an unchanged generation is not a successful disable.
        if (drained.Enabled || drained.Faulted || drained.Suspended || drained.Removed || drained.Draining ||
            drained.Instance != active.Instance || drained.Generation != unchecked(active.Generation + 1) ||
            drained.PayloadCapacity != active.PayloadCapacity || drained.ReservedBytes != active.ReservedBytes ||
            drained.DirtyBytes != 0 || drained.InFlightBytes != 0 || drained.OccupiedSlots != 0 ||
            drained.Errors != active.Errors || drained.LastError != 0)
            throw new InvalidDataException("Concurrent sector oracle disable did not drain and clear the same allocation with one generation advance.");
    }

    public static async Task<CheckResult[]> Run(DiskTarget target, CacheDevice device, string directory, string evidence)
    {
        directory = Path.GetFullPath(directory + "-sector-oracle");
        if (!directory.StartsWith(target.Root, StringComparison.OrdinalIgnoreCase) || Directory.Exists(directory))
            throw new IOException("Sector oracle requires a new owned directory on the selected volume.");
        if (!GetDiskFreeSpaceW(target.Root, out var sectorsPerCluster, out var sector, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        ValidateTarget(new DriveInfo(target.Root).DriveFormat, sector, sectorsPerCluster);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "neighbors.dat");
        var expected = ConcurrentCacheOracle.Pattern(198, 0, 4096);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            file.Write(expected);
            file.Flush(true);
        }
        ConfigurationManager.Apply(target, new CacheConfiguration(64, CachePreset.Fast)
        {
            Options = new CacheOptions(Drain: DrainAlgorithm.Deferred, HighPercent: 100, MaxDirtyAgeMs: 3600000)
        }, true);
        device.Control(WriteCacheAction.PerformanceTiming, value: 0);
        var before = device.GetWriteCacheState();
        RunStorage.AtomicJson(evidence + ".before.json", before);
        for (var epoch = 1; epoch <= 128; epoch++)
        {
            var first = ConcurrentCacheOracle.Pattern(199, epoch, 512);
            var second = ConcurrentCacheOracle.Pattern(200, epoch, 512);
            using var gate = new Barrier(2);
            void Write(long offset, byte[] bytes)
            {
                if (!gate.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Concurrent sector writers did not become ready together.");
                UnbufferedFileWrite.WriteRange(path, offset, bytes);
            }
            var a = Task.Run(() => Write(0, first));
            var b = Task.Run(() => Write(512, second));
            await Task.WhenAll(a, b);
            first.CopyTo(expected, 0);
            second.CopyTo(expected, 512);
            if (!UnbufferedFileWrite.ReadPrefix(path, expected.Length).AsSpan().SequenceEqual(expected))
                throw new InvalidDataException($"Concurrent neighboring-sector oracle mismatch at epoch {epoch}.");
        }
        var active = device.GetWriteCacheState();
        RunStorage.AtomicJson(evidence + ".active.json", active);
        if (!before.Operational || !active.Operational || before.Instance != active.Instance || before.Generation != active.Generation ||
            before.Errors != active.Errors || active.LastError != 0 || active.AcceptedBytes < before.AcceptedBytes ||
            active.AcceptedBytes - before.AcceptedBytes < 128UL * 1024)
            throw new IOException("Concurrent sector oracle lacks stable, error-free cache admission.");
        device.Control(WriteCacheAction.Disable);
        var drained = device.GetWriteCacheState();
        RunStorage.AtomicJson(evidence + ".disabled.json", drained);
        ValidateDisabled(active, drained);
        var diskBytes = UnbufferedFileWrite.ReadPrefix(path, expected.Length);
        File.WriteAllBytes(evidence + ".expected.bin", expected);
        File.WriteAllBytes(evidence + ".disk.bin", diskBytes);
        if (!diskBytes.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Concurrent neighboring-sector oracle differs after cache drain.");
        return [new("concurrent-neighbor-sectors", "PASS",
            $"128 concurrent pairs of 512-byte writes to one 4K block matched active and drained bytes, including 3072 untouched guard bytes. " +
            $"SHA256={Convert.ToHexString(SHA256.HashData(expected))}. Owned file: {path}. " +
            $"NTFS, logical sector {sector} bytes, cluster {(ulong)sector * sectorsPerCluster} bytes. " +
            "Concurrent submission does not force an in-flight ordering or prove zero lower I/O.")];
    }

    private sealed record SharedBlockFile(SharedBlockLayout Layout, string Path, long VolumeOffset, byte[] Expected);

    /// <summary>R2 (plans 228 and 235), one cache mode: <see cref="SharedBlockWritePlan"/>. Owns new files in the run's work
    /// directory; the runner restores the original cache afterwards.</summary>
    public static async Task<CheckResult[]> RunSharedBlock(DiskTarget target, CacheDevice device, string work, string evidence,
        SharedBlockMode mode)
    {
        var prefix = SharedBlockWritePlan.CheckPrefix(mode);
        if (target.IsBoot || target.IsSystem || target.IsPaging)
            throw new IOException("The shared-block oracle requires a non-OS volume without a paging file.");
        if (!GetDiskFreeSpaceW(target.Root, out var sectorsPerCluster, out var sector, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var fileSystem = new DriveInfo(target.Root).DriveFormat;
        if (SharedBlockWritePlan.NotApplicable(fileSystem, sector) is { } reason)
            return [new(prefix + "/not-applicable", "SKIP", reason)];
        ValidateTarget(fileSystem, sector, sectorsPerCluster);
        var directory = Path.Combine(Path.GetFullPath(work), SharedBlockWritePlan.Suite + "-" + SharedBlockWritePlan.ModeName(mode));
        if (!directory.StartsWith(target.Root, StringComparison.OrdinalIgnoreCase) || Directory.Exists(directory))
            throw new IOException("The shared-block oracle requires a new owned directory on the selected volume.");
        Directory.CreateDirectory(directory);
        var files = SharedBlockWritePlan.LayoutsFor(mode).Select(layout => CreateSharedBlockFile(directory, target.Root, layout, mode)).ToArray();
        ConfigurationManager.Apply(target, SharedBlockWritePlan.Configuration(mode), true);
        var checks = new List<CheckResult>();
        foreach (var file in files)
            checks.Add(mode == SharedBlockMode.FastAdmission
                ? await MeasureAdmission(target, device, file, evidence)
                : await RaceSharedBlock(device, file, mode, evidence));

        // An explicit cache flush, then drop-clean: the reads below come from the disk. A dirty count that no
        // block holds any more (the pre-plan-228 failure) keeps the flush waiting, so it is bounded here and the
        // flush runs on its own handle, leaving this one free for evidence.
        await FlushSharedBlockCache(target, device, evidence, SharedBlockWritePlan.ModeName(mode));
        var flushed = device.GetWriteCacheState();
        device.Control(WriteCacheAction.DropClean);
        RunStorage.AtomicJson(evidence + $".{SharedBlockWritePlan.ModeName(mode)}.flushed.json",
            new { Flushed = flushed, Dropped = device.GetWriteCacheState(), Diagnostics = device.GetDiagnostics() });
        foreach (var file in files)
            CompareSharedBlockFile(file, mode, evidence, "after-flush", keep: false);
        checks.Add(new(prefix + "/after-flush", "PASS",
            "After an explicit cache flush and drop-clean, all file bytes read back from the disk as last written: " +
            string.Join(", ", files.Select(file => $"{file.Layout.Name} SHA256={Convert.ToHexString(SHA256.HashData(file.Expected))}")) + "."));

        var active = device.GetWriteCacheState();
        device.Control(WriteCacheAction.Disable);
        var drained = device.GetWriteCacheState();
        RunStorage.AtomicJson(evidence + $".{SharedBlockWritePlan.ModeName(mode)}.disabled.json", new { Active = active, Disabled = drained });
        ValidateDisabled(active, drained);
        foreach (var file in files)
            CompareSharedBlockFile(file, mode, evidence, "after-disable", keep: true);
        checks.Add(new(prefix + "/after-disable", "PASS",
            $"Disable drained and cleared the same allocation with one generation advance; all file bytes read back from " +
            $"the disk. NTFS, logical sector {sector} bytes, cluster {(ulong)sector * sectorsPerCluster} bytes; files " +
            string.Join(", ", files.Select(file => $"{file.Path} at volume offset {file.VolumeOffset}")) + "."));
        return [.. checks];
    }

    private static SharedBlockFile CreateSharedBlockFile(string directory, string root, SharedBlockLayout layout, SharedBlockMode mode)
    {
        var initial = ConcurrentCacheOracle.Pattern(SharedBlockWritePlan.Seed(mode, layout.Pattern, 9), 0, SharedBlockWritePlan.FileBytes);
        for (var attempt = 1; ; attempt++)
        {
            // A refused attempt stays allocated, so the next one cannot reuse its gap.
            var path = Path.Combine(directory, $"{layout.Name}-{attempt}.dat");
            using (var file = new AlignedFile(path, SharedBlockWritePlan.FileBytes, create: true))
            {
                file.Reserve(SharedBlockWritePlan.FileBytes);
                file.Write(0, initial);
                file.Flush();
            }
            // One extent: no large write splits at an extent boundary, and the file's 4 KiB blocks are the cache's.
            if (SpecialFileMap.ExtentStarts(path, root).Count == 0)
            {
                var volumeOffset = PagingCoherenceScenarios.DiskOffsetOf(path, 0, root);
                if (volumeOffset % SharedBlockWritePlan.Block != 0)
                    throw new IOException($"{path} starts at volume offset {volumeOffset}, not on a 4 KiB cache block.");
                return new(layout, path, volumeOffset, initial);
            }
            if (attempt == 3)
                throw new IOException($"The volume is too fragmented: {layout.Name} had more than one extent in 3 attempts. Free space on it first.");
        }
    }

    private static async Task FlushSharedBlockCache(DiskTarget target, CacheDevice device, string evidence, string stage)
    {
        var flush = Task.Run(() =>
        {
            using var controller = new CacheDevice(target.Device, writable: true);
            controller.Control(WriteCacheAction.Flush);
        });
        try { await flush.WaitAsync(SharedBlockWritePlan.FlushLimit); }
        catch (TimeoutException)
        {
            RunStorage.AtomicJson(evidence + $".{stage}.flush-blocked.json",
                new { State = device.GetWriteCacheState(), Diagnostics = device.GetDiagnostics() });
            throw new IOException($"{SharedBlockWritePlan.Suite}/{stage}: the explicit cache flush did not finish within {SharedBlockWritePlan.FlushLimit.TotalSeconds:F0} s.");
        }
    }

    private static async Task<CheckResult> MeasureAdmission(DiskTarget target, CacheDevice device, SharedBlockFile file, string evidence)
    {
        const SharedBlockMode mode = SharedBlockMode.FastAdmission;
        var layout = file.Layout;
        var bytes = ConcurrentCacheOracle.Pattern(SharedBlockWritePlan.Seed(mode, layout.Pattern, 0), 1, layout.LargeLength);
        bytes.CopyTo(file.Expected, checked((int)layout.LargeOffset));
        using var writer = new AlignedFile(file.Path, SharedBlockWritePlan.FileBytes, create: false,
            alignment: SharedBlockWritePlan.Sector, shareRead: true);

        // Absorb first-write NTFS traffic on this handle before measuring the overwrite.
        var warmup = SharedBlockWritePlan.AdmissionWarmup(bytes);
        var initial = device.GetWriteCacheState();
        var initialDiagnostics = device.GetDiagnostics();
        writer.Write(layout.LargeOffset, warmup);
        var warmed = device.GetWriteCacheState();
        var warmedDiagnostics = device.GetDiagnostics();
        writer.Flush();
        ComparisonScenarios.FlushVolume(target.Letter);
        await FlushSharedBlockCache(target, device, evidence, "fast-admission.setup");
        var flushed = device.GetWriteCacheState();
        device.Control(WriteCacheAction.DropClean);
        writer.Prepare(bytes);

        // Keep file opens, evidence I/O, guard reads and explicit durability outside this window.
        var start = device.GetWriteCacheState();
        var before = device.GetDiagnostics();
        CacheDiagnostics after;
        WriteCacheState end;
        try
        {
            SharedBlockWritePlan.ValidateAdmissionStart(start);
            writer.WritePrepared(layout.LargeOffset, layout.LargeLength);
            after = device.GetDiagnostics();
            end = device.GetWriteCacheState();
        }
        finally
        {
            RunStorage.AtomicJson(evidence + ".fast-admission.setup.json", new
            {
                Layout = layout, file.Path, file.VolumeOffset, WarmupSha256 = Convert.ToHexString(SHA256.HashData(warmup)),
                StateBefore = initial, DiagnosticsBefore = initialDiagnostics, Warmed = warmed,
                DiagnosticsWarmed = warmedDiagnostics, Flushed = flushed, Dropped = start, DiagnosticsDropped = before
            });
        }
        RunStorage.AtomicJson(evidence + ".fast-admission.before-readback.json", new
        {
            Layout = layout, file.Path, file.VolumeOffset, StateBefore = start, StateAfter = end,
            DiagnosticsBefore = before, DiagnosticsAfter = after
        });
        SharedBlockWritePlan.ValidateAdmission(start, before, end, after);
        CompareSharedBlockFile(file, mode, evidence, "cached", keep: false);
        return new($"{SharedBlockWritePlan.CheckPrefix(mode)}/{layout.Name}", "PASS",
            $"Deferred Fast accepted and held {end.DirtyBytes} bytes in RAM with zero lower read, original or generated write, " +
            "flush or TRIM attempts before readback. Every byte matched through the cache.");
    }

    private static async Task<CheckResult> RaceSharedBlock(CacheDevice device, SharedBlockFile file, SharedBlockMode mode, string evidence)
    {
        var layout = file.Layout;
        var name = $"{SharedBlockWritePlan.CheckPrefix(mode)}/{layout.Name}";
        var capacity = (layout.LargeLength + SharedBlockWritePlan.Block - 1) / SharedBlockWritePlan.Block * SharedBlockWritePlan.Block;
        using var large = new AlignedFile(file.Path, capacity, create: false, alignment: SharedBlockWritePlan.Sector, shareAll: true,
            writeThrough: SharedBlockWritePlan.LargeWriteThrough(mode));
        using var small = new AlignedFile(file.Path, SharedBlockWritePlan.Block, create: false, alignment: SharedBlockWritePlan.Sector, shareAll: true);
        using var reader = new AlignedFile(file.Path, SharedBlockWritePlan.FileBytes, create: false, sharedReadOnly: true);
        using var gate = new Barrier(2);
        var observed = new byte[SharedBlockWritePlan.FileBytes];
        var stateBefore = device.GetWriteCacheState();
        var before = device.GetDiagnostics();
        var clock = Stopwatch.StartNew();
        int iterations = 0, overlapped = 0;
        while (iterations < SharedBlockWritePlan.MaxIterations && clock.Elapsed < SharedBlockWritePlan.PhaseLimit)
        {
            var iteration = ++iterations;
            var largeBytes = ConcurrentCacheOracle.Pattern(SharedBlockWritePlan.Seed(mode, layout.Pattern, 0), iteration, layout.LargeLength);
            var smallBytes = ConcurrentCacheOracle.Pattern(SharedBlockWritePlan.Seed(mode, layout.Pattern, 1), iteration, SharedBlockWritePlan.Sector);
            var seedBytes = layout.SeedOffset is null ? null :
                ConcurrentCacheOracle.Pattern(SharedBlockWritePlan.Seed(mode, layout.Pattern, 2), iteration, SharedBlockWritePlan.Sector);
            if (seedBytes is not null)
                small.Write(layout.SeedOffset!.Value, seedBytes); // Completes first: the shared block is already partly valid.
            large.Prepare(largeBytes);
            small.Prepare(smallBytes);
            var delay = SharedBlockWritePlan.SmallDelayMicroseconds(iteration);
            var spans = await SharedBlockWriters.RunAsync(gate,
                () => large.WritePrepared(layout.LargeOffset, layout.LargeLength),
                () => small.WritePrepared(layout.SmallOffset, SharedBlockWritePlan.Sector), delay);
            if (Math.Max(spans[0].Start, spans[1].Start) < Math.Min(spans[0].End, spans[1].End))
                overlapped++;
            // A driver that still offloads a partial-edge copy (before plan 228) stops at its first pair, so a
            // negative-control run exposes the shared block once rather than hundreds of times.
            if (!layout.WholeBlocks && before.CopyOffloadWrites is { } first &&
                device.GetDiagnostics().CopyOffloadWrites is { } current && current != first)
            {
                RunStorage.AtomicJson(evidence + $".{SharedBlockWritePlan.ModeName(mode)}.{layout.Name}.offloaded.json",
                    new { Pair = iteration, State = device.GetWriteCacheState(), DiagnosticsBefore = before, Diagnostics = device.GetDiagnostics() });
                throw new InvalidDataException($"{name}: offloaded write copies went from {first} to {current} by racing pair {iteration} " +
                    "although every large write covers an edge block only partly; the shared block was exposed to its neighbour mid-copy.");
            }
            SharedBlockWritePlan.Apply(file.Expected, layout, largeBytes, smallBytes, seedBytes);
            reader.Read(0, observed);
            if (SharedBlockWritePlan.Mismatch(layout, file.Expected, observed) is { } mismatch)
            {
                var raw = evidence + $".{SharedBlockWritePlan.ModeName(mode)}.{layout.Name}.pair{iteration}";
                File.WriteAllBytes(raw + ".expected.bin", file.Expected);
                File.WriteAllBytes(raw + ".observed.bin", observed);
                RunStorage.AtomicJson(raw + ".json", new { State = device.GetWriteCacheState(), Diagnostics = device.GetDiagnostics(), Layout = layout, file.Path });
                throw new InvalidDataException($"{name}: after racing pair {iteration}, {mismatch}. Raw bytes: {raw}.*.bin");
            }
        }
        var after = device.GetDiagnostics();
        var stateAfter = device.GetWriteCacheState();
        static ulong? Delta(ulong? first, ulong? last) => first is { } a && last is { } b && b >= a ? b - a : null;
        static bool Usable(WriteCacheState state) =>
            state.Enabled && !state.Faulted && !state.Suspended && !state.Removed && state.LastError == 0;
        var phase = new SharedBlockPhase(mode, layout.Pattern, iterations, overlapped, clock.Elapsed.TotalSeconds,
            Delta(before.CopyOffloadWrites, after.CopyOffloadWrites), Delta(before.CallerPath?.Writes, after.CallerPath?.Writes),
            Delta(before.LowerSources?.ForwardedWrites, after.LowerSources?.ForwardedWrites), Delta(before.FlushOrder?.Seals, after.FlushOrder?.Seals),
            stateAfter.AcceptedBytes >= stateBefore.AcceptedBytes ? stateAfter.AcceptedBytes - stateBefore.AcceptedBytes : 0,
            Usable(stateBefore) && Usable(stateAfter) && stateBefore.Instance == stateAfter.Instance &&
            stateBefore.Generation == stateAfter.Generation && stateBefore.Errors == stateAfter.Errors);
        RunStorage.AtomicJson(evidence + $".{SharedBlockWritePlan.ModeName(mode)}.{layout.Name}.json", new
        {
            Phase = phase, Layout = layout, file.Path, file.VolumeOffset, StateBefore = stateBefore, StateAfter = stateAfter,
            DiagnosticsBefore = before, DiagnosticsAfter = after
        });
        SharedBlockWritePlan.Validate(phase);
        return new(name, "PASS", SharedBlockWritePlan.Describe(phase));
    }

    private static void CompareSharedBlockFile(SharedBlockFile file, SharedBlockMode mode, string evidence, string stage, bool keep)
    {
        var observed = new byte[SharedBlockWritePlan.FileBytes];
        using (var reader = new AlignedFile(file.Path, SharedBlockWritePlan.FileBytes, create: false, sharedReadOnly: true))
            reader.Read(0, observed);
        var mismatch = SharedBlockWritePlan.Mismatch(file.Layout, file.Expected, observed);
        var raw = evidence + $".{SharedBlockWritePlan.ModeName(mode)}.{file.Layout.Name}.{stage}";
        if (keep || mismatch is not null)
        {
            File.WriteAllBytes(raw + ".expected.bin", file.Expected);
            File.WriteAllBytes(raw + ".disk.bin", observed);
        }
        if (mismatch is not null)
            throw new InvalidDataException($"{SharedBlockWritePlan.CheckPrefix(mode)}/{file.Layout.Name} {stage}: {mismatch}. Raw bytes: {raw}.*.bin");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint freeClusters, out uint clusters);
}

public static class SharedBlockWriters
{
    public static Task<(long Start, long End)[]> RunAsync(Barrier gate, Action large, Action small, int delayMicroseconds)
    {
        // Only the worker process timeout can bound a stuck synchronous WriteFile. The caller
        // owns the barrier and native buffers until both tasks finish, even if one faults.
        return Task.WhenAll(Start(large, 0), Start(small, delayMicroseconds));

        // Capture even a synchronous scheduling failure as a task so WhenAll still joins its peer.
        async Task<(long Start, long End)> Start(Action write, int delay) =>
            await Task.Run(() => SubmitTogether(gate, write, delay));
    }

    /// <summary>Both writers leave the barrier together; the 512-byte writer then waits its spread before submitting.</summary>
    private static (long Start, long End) SubmitTogether(Barrier gate, Action write, int delayMicroseconds)
    {
        if (!gate.SignalAndWait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("The racing writers did not become ready together.");
        var until = Stopwatch.GetTimestamp() + delayMicroseconds * Stopwatch.Frequency / 1_000_000;
        while (Stopwatch.GetTimestamp() < until)
            Thread.SpinWait(16);
        var start = Stopwatch.GetTimestamp();
        write();
        return (start, Stopwatch.GetTimestamp());
    }
}
