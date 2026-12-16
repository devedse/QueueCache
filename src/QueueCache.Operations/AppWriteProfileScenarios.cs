using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using QueueCache.Management;

namespace QueueCache.Operations;

/// <summary>Volume-wide write intervals on a disposable non-OS volume. Only readback after release
/// verifies the individual files. The settlement target and the RAM threshold are independent.</summary>
[SupportedOSPlatform("windows")]
public static class AppWriteProfileScenarios
{
    private const int MiB = 1 << 20;
    private const int FileBytes = 256 * MiB;
    private const ulong RequiredBytes = (FileBytes * 9UL + 9) / 10;
    private const int DeadlineMs = 60_000;
    private static readonly string[] Modes = ["buffered-close", "buffered-flush", "mapped-flush"];

    internal sealed record Counters(ulong Accepted, ulong PagingWriteBytes, ulong PagingForwardedWrites,
        ulong ForwardedWrites, ulong GeneratedWrites, ulong PagingAdmittedBytes, ulong PagingAdmittedWrites,
        ulong PagingWriteRequests, CachePagingClassification? Classification, ulong? NoFileObjectWrites,
        CachePagingSources? AdmissionSources)
    {
        internal Counters Since(Counters before)
        {
            if (Accepted < before.Accepted || PagingWriteBytes < before.PagingWriteBytes ||
                PagingForwardedWrites < before.PagingForwardedWrites || ForwardedWrites < before.ForwardedWrites ||
                GeneratedWrites < before.GeneratedWrites || PagingAdmittedBytes < before.PagingAdmittedBytes ||
                PagingAdmittedWrites < before.PagingAdmittedWrites || PagingWriteRequests < before.PagingWriteRequests ||
                NoFileObjectWrites < before.NoFileObjectWrites)
                throw new InvalidDataException("Application profile counters decreased.");
            if ((Classification is null) != (before.Classification is null) ||
                NoFileObjectWrites.HasValue != before.NoFileObjectWrites.HasValue ||
                (AdmissionSources is null) != (before.AdmissionSources is null))
                throw new InvalidDataException("Application profile diagnostics changed during sampling.");
            return new(Accepted - before.Accepted, PagingWriteBytes - before.PagingWriteBytes,
                PagingForwardedWrites - before.PagingForwardedWrites, ForwardedWrites - before.ForwardedWrites,
                GeneratedWrites - before.GeneratedWrites, PagingAdmittedBytes - before.PagingAdmittedBytes,
                PagingAdmittedWrites - before.PagingAdmittedWrites, PagingWriteRequests - before.PagingWriteRequests,
                Classification?.Since(before.Classification!), NoFileObjectWrites - before.NoFileObjectWrites,
                AdmissionSources?.Since(before.AdmissionSources!));
        }

        // Admitted paging bytes appear in both totals. Never wrap a skewed or regressing sample.
        internal ulong Arrived => checked((ulong)((UInt128)Accepted + PagingWriteBytes - PagingAdmittedBytes));
    }

    internal static Counters Sample(ulong accepted, CacheDiagnostics diagnostics)
    {
        var io = diagnostics.PagingIo ?? throw new InvalidDataException("Missing paging I/O counters.");
        var sources = diagnostics.LowerSources ?? throw new InvalidDataException("Missing lower write counters.");
        var admission = diagnostics.PagingAdmission ?? throw new InvalidDataException("Missing V10 paging admission counters.");
        return new(accepted, io.WriteBytes, sources.PagingForwardedWrites, sources.ForwardedWrites,
            sources.GeneratedWrites, admission.AdmittedBytes, admission.AdmittedWrites, io.WriteRequests,
            diagnostics.PagingClassification, diagnostics.PagingOrder?.NoFileObjectWrites, diagnostics.PagingAdmissionSources);
    }

    internal static Counters Read(Func<CacheDiagnostics> diagnostics, Func<ulong> acceptedBytes, Stopwatch? settlement = null)
    {
        // State and diagnostics are separate IOCTLs. Bracket state with unchanged paging byte and admission
        // samples before comparing sources. Never wait indefinitely for a quiet disk.
        var timer = settlement ?? Stopwatch.StartNew();
        var limit = settlement == null ? 5_000 : DeadlineMs;
        Counters? previous = null;
        while (true)
        {
            var initial = diagnostics();
            var accepted = acceptedBytes();
            var first = Sample(accepted, initial);
            if (previous != null)
                _ = first.Since(previous);
            var sample = Sample(accepted, diagnostics());
            var change = sample.Since(first);
            if (change.PagingWriteBytes == 0 && change.PagingAdmittedBytes == 0 &&
                change.PagingAdmittedWrites == 0 && change.AdmissionSources is null or { Total: 0 })
                return sample;
            if (timer.ElapsedMilliseconds >= limit)
                throw new IOException($"No stable paging counters within {limit} ms. Settlement and admission are unverified.");
            previous = sample;
            Thread.Sleep(10);
        }
    }

    internal sealed record Observation(string Mode, double AppMs, double SettleMs, Counters Delta)
    {
        internal string Describe()
        {
            var appMbps = FileBytes / (double)MiB / Math.Max(AppMs / 1000.0, 0.001);
            var arrived = Delta.Arrived;
            var timeout = arrived < FileBytes || SettleMs > DeadlineMs;
            return FormattableString.Invariant($"{Mode}: application saw {appMbps:F0} MiB/s ({AppMs:F0} ms). ") +
                FormattableString.Invariant($"Volume-wide arrival estimate {arrived} bytes ({arrived / (double)MiB:F1} MiB), target {FileBytes / MiB} MiB. ") +
                FormattableString.Invariant($"Settlement poll at {SettleMs:F0} ms (limit {DeadlineMs} ms), timed out: {(timeout ? "yes" : "no")}. ") +
                FormattableString.Invariant($"RAM-admitted {Delta.Accepted} bytes ({Delta.Accepted / (double)MiB:F1} MiB), required >= {RequiredBytes} bytes (90%). ") +
                FormattableString.Invariant($"Paging-marked writes {Delta.PagingWriteBytes / (double)MiB:F1} MiB, forwarded {Delta.PagingForwardedWrites}. ") +
                "Totals can include delayed or unrelated traffic.";
        }
    }

    private static void RequireModes(IReadOnlyList<Observation> observations)
    {
        if (!observations.Select(o => o.Mode).SequenceEqual(Modes))
            throw new InvalidDataException("Missing, duplicate or out-of-order application write mode.");
    }

    internal static CheckResult VerifyAdmission(IReadOnlyList<Observation> observations)
    {
        const string id = "app-write-profile/application-writes-admitted";
        RequireModes(observations);
        foreach (var observation in observations)
            if (observation.Delta.Accepted < RequiredBytes)
                throw new IOException($"{id}: RAM threshold missed. {observation.Describe()}");
        return new(id, "PASS", $"Volume-wide RAM admissions met the 90% threshold in all {Modes.Length} intervals. " +
            "This check does not require full settlement.");
    }

    internal static CheckResult VerifyClassification(IReadOnlyList<Observation> observations)
    {
        const string id = "app-write-profile/paging-writes-classified";
        RequireModes(observations);
        var details = new List<string>();
        var complete = true;
        foreach (var observation in observations)
        {
            var d = observation.Delta;
            var dispatch = d.Classification is { } c
                ? $"{d.PagingWriteRequests} paging writes, {PagingRecognitionScenarios.Sources(c.Writes)}, " +
                  $"without file object {d.NoFileObjectWrites?.ToString() ?? "unavailable"}, split requests {c.SplitRequests}, unflagged splits {c.UnflaggedSplits}"
                : "sources unavailable (requires V34)";
            var admission = d.AdmissionSources is { } sources
                ? PagingRecognitionScenarios.Sources(sources) : "sources unavailable (requires V35)";
            var detail = $"{observation.Mode}: dispatch {dispatch}. Admission {d.PagingAdmittedWrites} paging writes " +
                $"({d.PagingAdmittedBytes} bytes), {admission}. Lower writes: paging forwarded {d.PagingForwardedWrites}, " +
                $"other forwarded {d.ForwardedWrites}, drain {d.GeneratedWrites}.";
            if ((d.AdmissionSources is { } counted && counted.Total != d.PagingAdmittedWrites) ||
                (d.PagingAdmittedWrites == 0) != (d.PagingAdmittedBytes == 0))
                throw new IOException($"{id}: inconsistent paging admission counts. {detail}");
            details.Add(detail);
            complete &= d.Classification != null && d.NoFileObjectWrites.HasValue && d.AdmissionSources != null &&
                d.PagingWriteRequests != 0 && d.PagingAdmittedWrites != 0;
        }
        return new(id, complete ? "PASS" : "SKIP", string.Join(" ", details));
    }

    internal static void ValidateChecks(IReadOnlyList<CheckResult> checks)
    {
        var expected = Modes.Select(mode => $"app-write-profile/{mode}").Concat(
            ["app-write-profile/application-writes-admitted", "app-write-profile/paging-writes-classified",
             "app-write-profile/cache-memory-outside-nonpaged-pool"]);
        if (!checks.Select(check => check.Name).SequenceEqual(expected) || checks.Any(check => string.IsNullOrWhiteSpace(check.Detail)))
            throw new InvalidDataException("Incomplete or duplicate application profile checks.");
    }

    /// <summary>Cache payload must not come from the kernel nonpaged pool: a 1 GiB Configure may add only
    /// descriptors, index and staging (well under 10% of the budget).</summary>
    internal static CheckResult VerifyPoolIndependent(bool pageBacked, ulong poolBefore, ulong poolAfter, ulong budget)
    {
        const string id = "app-write-profile/cache-memory-outside-nonpaged-pool";
        var delta = poolAfter > poolBefore ? poolAfter - poolBefore : 0;
        var detail = FormattableString.Invariant(
            $"Kernel nonpaged pool changed by {delta / (double)MiB:F1} MiB while configuring a {budget / MiB} MiB cache.");
        if (!pageBacked)
            return new(id, "SKIP", detail + " The loaded driver predates page-backed cache memory.");
        if (delta > budget / 10)
            throw new IOException($"{id}: {detail} Cache payload appears to use nonpaged pool.");
        return new(id, "PASS", detail);
    }

    private static ulong KernelNonpagedBytes()
    {
        var info = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        if (!GetPerformanceInfo(ref info, info.Size))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return (ulong)info.KernelNonpaged * (ulong)info.PageSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache,
            KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(ref PerformanceInformation information, uint size);

    public static IReadOnlyList<CheckResult> Run(DiskTarget target, CacheDevice device, string workDirectory)
    {
        target.ValidateCurrent();
        if (target.IsBoot || target.IsSystem || target.IsPaging ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(workDirectory)), target.Root,
                StringComparison.OrdinalIgnoreCase) || Directory.Exists(workDirectory))
            throw new IOException("Application write profile requires a fresh owned directory on a non-OS disk.");
        Directory.CreateDirectory(workDirectory);
        // Release the existing cache first so the kernel nonpaged-pool delta of a fresh 1 GiB Configure is measured.
        device.Control(WriteCacheAction.Flush);
        device.Control(WriteCacheAction.Disable);
        device.Control(WriteCacheAction.Release);
        var poolBefore = KernelNonpagedBytes();
        // A cache large enough to hold every mode's bytes, with a policy that does not drain during measurement.
        ConfigurationManager.Apply(target, new CacheConfiguration(1024, CachePreset.Fast)
        {
            Options = new CacheOptions(Drain: DrainAlgorithm.Idle, IdleMs: 60000, MaxDirtyAgeMs: 3600000)
        }, true);
        var poolAfter = KernelNonpagedBytes();
        ulong AcceptedBytes() => device.GetWriteCacheState().AcceptedBytes;
        var observations = new List<Observation>();
        var block = new byte[4 * MiB];
        new Random(105019).NextBytes(block);
        var results = new List<CheckResult>();
        foreach (var mode in Modes)
        {
            var path = Path.Combine(workDirectory, mode + ".bin");
            var before = Read(device.GetDiagnostics, AcceptedBytes);
            var timer = Stopwatch.StartNew();
            if (mode == "mapped-flush")
            {
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    file.SetLength(FileBytes);
                using var map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite);
                using var view = map.CreateViewAccessor(0, FileBytes, MemoryMappedFileAccess.ReadWrite);
                for (var offset = 0; offset < FileBytes; offset += block.Length)
                {
                    block[0] = (byte)(offset / block.Length);
                    view.WriteArray(offset, block, 0, block.Length);
                }
                view.Flush();
            }
            else
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, MiB,
                    FileOptions.None);
                for (var offset = 0; offset < FileBytes; offset += block.Length)
                {
                    block[0] = (byte)(offset / block.Length);
                    file.Write(block);
                }
                if (mode == "buffered-flush")
                    file.Flush(flushToDisk: true);
            }
            var appMs = timer.Elapsed.TotalMilliseconds;
            var settle = Stopwatch.StartNew();
            var previous = before;
            while (true)
            {
                var after = Read(device.GetDiagnostics, AcceptedBytes, settle);
                var elapsed = settle.Elapsed.TotalMilliseconds;
                _ = after.Since(previous); // Reject regression even between intermediate polls.
                var delta = after.Since(before);
                if (delta.Arrived >= FileBytes || elapsed >= DeadlineMs)
                {
                    observations.Add(new(mode, appMs, elapsed, delta));
                    break;
                }
                previous = after;
                Thread.Sleep(Math.Min(100, (int)Math.Ceiling(DeadlineMs - elapsed)));
            }
        }
        var admission = VerifyAdmission(observations);
        foreach (var observation in observations)
            results.Add(new($"app-write-profile/{observation.Mode}", "PASS", observation.Describe()));
        results.Add(admission);
        results.Add(VerifyClassification(observations));
        // Every successful Sample required V10 admission diagnostics (page-backed cache).
        results.Add(VerifyPoolIndependent(pageBacked: true, poolBefore, poolAfter, 1024UL << 20));
        // Integrity: every mode's bytes must be on media after the cache is released.
        device.Control(WriteCacheAction.Flush);
        device.Control(WriteCacheAction.Disable);
        device.Control(WriteCacheAction.Release);
        var actual = new byte[4 * MiB];
        foreach (var mode in Modes)
        {
            using var file = new AlignedFile(Path.Combine(workDirectory, mode + ".bin"), 4 * MiB, create: false);
            for (var offset = 0; offset < FileBytes; offset += block.Length)
            {
                file.Read(offset, actual);
                block[0] = (byte)(offset / block.Length);
                if (!actual.AsSpan().SequenceEqual(block))
                    throw new IOException($"app-write-profile/{mode}: bytes at {offset} differed after release.");
            }
        }
        return results;
    }
}
