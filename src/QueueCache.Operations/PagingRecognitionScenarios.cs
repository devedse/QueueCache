using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using QueueCache.Management;

namespace QueueCache.Operations;

/// <summary>Guarded system-volume observations under bounded pressure. The registered page-file
/// ranges are a point-in-time reference for dispatch, independent of write admission.</summary>
[SupportedOSPlatform("windows")]
public static class PagingRecognitionScenarios
{
    private const long MiB = 1 << 20;

    private static ulong Delta(ulong before, ulong after) => after >= before ? after - before :
        throw new InvalidDataException("Paging recognition counter regressed.");

    private static ulong? OptionalDelta(ulong? before, ulong? after) =>
        before.HasValue != after.HasValue ? throw new InvalidDataException("Paging diagnostics changed during sampling.") :
        before is { } start && after is { } end ? Delta(start, end) : null;

    internal static IReadOnlyList<CheckResult> Evaluate(CachePagingAdmission before, CachePagingAdmission after,
        CachePagingIo ioBefore, CachePagingIo ioAfter, string pressure, ulong? bypassBefore = null, ulong? bypassAfter = null)
    {
        if (before.ReferenceRanges == 0 || before.ReferenceRanges != after.ReferenceRanges)
            throw new InvalidDataException("Missing or changed paging reference range count.");
        var misses = Delta(before.ReferenceMisses, after.ReferenceMisses);
        var recognised = Delta(before.PagingFileRequests, after.PagingFileRequests);
        var noFile = Delta(before.NoFileObject, after.NoFileObject);
        var highIrql = Delta(before.HighIrql, after.HighIrql);
        var reads = Delta(ioBefore.ReadRequests, ioAfter.ReadRequests);
        var writes = Delta(ioBefore.WriteRequests, ioAfter.WriteRequests);
        var evidence = $"{pressure} Dispatch paging reads/writes {reads}/{writes}, recognised as paging-file I/O {recognised}, " +
            $"without file object {noFile}, above APC_LEVEL {highIrql}, reference misses {misses}. " +
            "Reference misses cover only valid paging-flagged ranges overlapping registered extents with a file object at or below APC_LEVEL.";
        if (misses != 0)
            throw new IOException("Dispatch classified a reference overlap as non-page-file I/O. " + evidence);
        var checks = new List<CheckResult>
        {
            new("system-paging/reference-misses", recognised > 0 ? "PASS" : "SKIP", evidence),
            new("system-paging/paging-file-requests-recognised", recognised > 0 ? "PASS" : "SKIP",
                recognised > 0 ? $"Dispatch recognised {recognised} requests in the sample." :
                    "No recognition observed. This does not exclude page-file traffic.")
        };
        if (OptionalDelta(bypassBefore, bypassAfter) is { } bypasses)
        {
            if (bypasses != recognised)
                throw new IOException($"Worker bypass count {bypasses} differs from recognition count {recognised}. " + evidence);
            checks.Add(new("system-paging/paging-file-io-bypasses-worker", recognised > 0 ? "PASS" : "SKIP",
                $"Worker bypass and recognition counts both {recognised} in the interval. Requests are not individually matched."));
        }
        return checks;
    }

    internal static string Sources(CachePagingSources sources) => FormattableString.Invariant(
        $"own stack location {sources.OwnStack}, original file object {sources.Original}, split master {sources.MasterOriginal} (original) and {sources.MasterStack} (stack)");

    internal static CheckResult Classification(CachePagingClassification? before, CachePagingClassification? after)
    {
        const string id = "system-paging/classification-sources";
        if ((before is null) != (after is null))
            throw new InvalidDataException("Paging dispatch diagnostics changed during sampling.");
        if (before is null || after is null)
            return new(id, "SKIP", "Dispatch sources unavailable (requires V34).");
        var delta = after.Since(before);
        var evidence = "Dispatch only. Paging reads: " + Sources(delta.Reads) + ". Paging writes: " + Sources(delta.Writes) +
            $". Invalid object type {delta.NotFileObjects}, split paging requests {delta.SplitRequests}, " +
            $"split requests without the paging flag {delta.UnflaggedSplits}, overlapping registered extents {delta.UnflaggedSplitReferenceHits}. " +
            $"Recognised paging-file requests outside the registered extents {delta.PagingFileOutsideReference}. " +
            "The snapshot may be incomplete or stale. Counts cannot establish page-file growth or exclude other splits.";
        if (delta.UnflaggedSplitReferenceHits != 0)
            throw new IOException("Unflagged split overlapped the paging reference. " + evidence);
        return new(id, delta.Reads.Total == 0 && delta.Writes.Total == 0 ? "SKIP" : "PASS", evidence);
    }

    internal static CheckResult AdmissionInterval(CacheDiagnostics before, CacheDiagnostics after)
    {
        const string id = "system-paging/write-admission-sources";
        var writes = OptionalDelta(before.PagingAdmission?.AdmittedWrites, after.PagingAdmission?.AdmittedWrites)
            ?? throw new InvalidDataException("Missing paging admission count.");
        var bytes = OptionalDelta(before.PagingAdmission?.AdmittedBytes, after.PagingAdmission?.AdmittedBytes)
            ?? throw new InvalidDataException("Missing paging admission bytes.");
        var detail = $"Volume interval: {writes} paging writes admitted ({bytes} bytes). ";
        if (before.PagingAdmissionSources is null && after.PagingAdmissionSources is null)
            return new(id, "SKIP", detail + "Admission sources unavailable (requires V35).");
        if (before.PagingAdmissionSources is null || after.PagingAdmissionSources is null)
            throw new InvalidDataException("Paging admission sources changed during sampling.");
        var sources = after.PagingAdmissionSources.Since(before.PagingAdmissionSources);
        // System I/O cannot be quiesced. Separate interlocked reads can straddle admissions at either endpoint.
        return new(id, "PASS", detail + $"Admission source interval total {sources.Total}: {Sources(sources)}. " +
            "Live counters sampled independently. No equality check or attribution to page-file requests.");
    }

    internal static void ValidateChecks(IReadOnlyList<CheckResult> checks)
    {
        if (checks is [{ Name: "system-paging/reference-misses", Result: "SKIP" }]) return;
        var names = checks.Select(check => check.Name).ToHashSet(StringComparer.Ordinal);
        var routing = names.Contains("system-paging/ordered-routing")
            ? "system-paging/ordered-routing" : "system-paging/paging-file-io-bypasses-worker";
        if (checks.Count != names.Count || checks.Any(check => string.IsNullOrWhiteSpace(check.Detail)) ||
            !names.SetEquals(["system-paging/reference-misses", "system-paging/paging-file-requests-recognised",
                "system-paging/classification-sources", "system-paging/write-admission-sources",
                "system-paging/program-files-match-disk", routing]))
            throw new InvalidDataException("Incomplete or duplicate system paging checks.");
    }

    public static IReadOnlyList<CheckResult> Run(DiskTarget target, CacheDevice device)
    {
        target.ValidateCurrent();
        if (device.GetDiagnostics().PagingAdmission is null)
            throw new NotSupportedException("Paging recognition requires Diagnostics V10.");
        var map = SpecialFileMap.PagingFiles(target);
        if (map.Files.Count == 0 || map.Ranges.Count == 0)
            return [new("system-paging/reference-misses", "SKIP", "No paging-file reference ranges found.")];
        device.SetSpecialRanges(map.Ranges, SpecialRangeKind.Reference);
        try
        {
            // Program-file oracle: with clean cached data dropped, unbuffered reads of these unmodified files come
            // from the disk. Clean data is dropped again, so the new processes' page-ins of them miss and are kept
            // (#19). After the pressure, and with Windows' standby memory purged so its own copies are gone, every
            // file must still hash the same through the normal (cached, paging) read path.
            var images = Directory.GetFiles(AppContext.BaseDirectory, "*.dll");
            device.Control(WriteCacheAction.DropClean);
            var reference = images.ToDictionary(path => path, UnbufferedHash);
            device.Control(WriteCacheAction.DropClean);
            var diagnosticsBefore = device.GetDiagnostics();
            var pressure = ApplyBoundedPressure();
            var launches = LaunchSelf(10);
            StandbyMemory.Purge();
            var diagnosticsAfter = device.GetDiagnostics();
            var mismatched = images.Where(path => !BufferedHash(path).AsSpan().SequenceEqual(reference[path]))
                .Select(path => Path.GetFileName(path)).ToArray();
            if (diagnosticsBefore.PagingAdmission is not { } start || diagnosticsAfter.PagingAdmission is not { } end ||
                start.ReferenceRanges != (ulong)map.Ranges.Count || diagnosticsBefore.PagingIo is not { } ioStart ||
                diagnosticsAfter.PagingIo is not { } ioEnd || diagnosticsBefore.FlushOrder?.Mode != diagnosticsAfter.FlushOrder?.Mode)
                throw new InvalidDataException("Missing paging diagnostics, incorrect reference count or changed ordering mode.");
            var checks = Evaluate(start, end, ioStart, ioEnd,
                $"Reference: {map.Ranges.Count} range(s) of {string.Join(", ", map.Files)}. {pressure}",
                diagnosticsBefore.FlushOrder is { Mode: > 0 } ? null : diagnosticsBefore.PagingFileBypasses,
                diagnosticsBefore.FlushOrder is { Mode: > 0 } ? null : diagnosticsAfter.PagingFileBypasses);
            if (diagnosticsBefore.FlushOrder is not { Mode: > 0 } && diagnosticsBefore.PagingFileBypasses is null)
                checks = [.. checks, new CheckResult("system-paging/paging-file-io-bypasses-worker", "SKIP", "Bypass counters unavailable.")];
            checks = [.. checks, Classification(diagnosticsBefore.PagingClassification, diagnosticsAfter.PagingClassification),
                AdmissionInterval(diagnosticsBefore, diagnosticsAfter)];
            if (diagnosticsBefore.FlushOrder is { Mode: > 0 })
            {
                var a = diagnosticsBefore.PagingOrder ?? throw new IOException("Ordered paging requires V28 diagnostics.");
                var b = diagnosticsAfter.PagingOrder ?? throw new IOException("Ordered paging diagnostics disappeared.");
                if (b.OverlapFound != 0)
                    throw new IOException("A safe-range overlap was found.");
                checks = [.. checks, new CheckResult("system-paging/ordered-routing", "PASS",
                    $"Page-file writes classified {Delta(a.PagingFileWrites, b.PagingFileWrites)}; safe bypasses {Delta(a.Bypasses, b.Bypasses)}; " +
                    $"learning barriers {Delta(a.LearnBarriers, b.LearnBarriers)}; unidentified barriers {Delta(a.UnidentifiedDirectBarriers, b.UnidentifiedDirectBarriers)}. ")];
            }
            return [.. checks, VerifyImages(images.Length, images.Sum(path => new FileInfo(path).Length), mismatched, launches,
                OptionalDelta(diagnosticsBefore.PagingReadsRepeatedPages, diagnosticsAfter.PagingReadsRepeatedPages),
                OptionalDelta(diagnosticsBefore.PagingReadFills, diagnosticsAfter.PagingReadFills))];
        }
        finally
        {
            device.SetSpecialRanges([], SpecialRangeKind.Reference);
        }
    }

    /// <summary>0.4.148.1-0.4.162.1 kept paging read misses from the page-in's own buffer, which can repeat
    /// Windows' shared dummy page, so program pages were cached with another block's data and new processes
    /// crashed. Since #19 page-in misses are kept again, from a driver-owned copy of the disk data. Every file
    /// must hash as it did on disk and every started process must exit normally.</summary>
    internal static CheckResult VerifyImages(int files, long bytes, IReadOnlyList<string> mismatched,
        IReadOnlyList<int> exitCodes, ulong? repeatedPageReads, ulong? pagingFills = null)
    {
        const string label = "system-paging/program-files-match-disk";
        var failedLaunches = exitCodes.Count(code => code != 0);
        var evidence = FormattableString.Invariant(
            $"{files} program files ({bytes / MiB} MiB) hashed from disk before the pressure; {exitCodes.Count} processes started afterwards") +
            (repeatedPageReads is { } repeated
                ? FormattableString.Invariant($"; paging reads whose buffer repeated a page: {repeated}") : "") +
            (pagingFills is { } fills ? FormattableString.Invariant($"; page-in blocks kept: {fills}") : "");
        if (mismatched.Count != 0 || failedLaunches != 0)
            throw new IOException(FormattableString.Invariant(
                $"{label}: {mismatched.Count} program files read differently through the cache ({string.Join(", ", mismatched.Take(8))}) and {failedLaunches} processes failed. ") + evidence);
        return new(label, "PASS", evidence + ". Every file matched and every process exited normally.");
    }

    private static byte[] UnbufferedHash(string path)
    {
        using var file = new AlignedFile(path, (int)MiB, create: false, sharedReadOnly: true);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[MiB];
        var length = new FileInfo(path).Length;
        for (long offset = 0; offset < length; offset += MiB)
        {
            var read = file.ReadUpTo(offset, buffer);
            hash.AppendData(buffer, 0, (int)Math.Min(read, length - offset));
        }
        return hash.GetHashAndReset();
    }

    private static byte[] BufferedHash(string path)
    {
        using var stream = File.OpenRead(path);
        return System.Security.Cryptography.SHA256.HashData(stream);
    }

    // Short-lived copies of this program load its runtime and libraries through paging reads.
    private static IReadOnlyList<int> LaunchSelf(int count)
    {
        var codes = new List<int>();
        for (var index = 0; index < count; index++)
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(60_000))
            {
                process.Kill();
                codes.Add(-1);
                continue;
            }
            codes.Add(process.ExitCode);
        }
        return codes;
    }

    // Commit private memory until available physical memory is nearly exhausted (bounded by the commit headroom
    // left for the rest of the system), then touch it all again so trimmed pages are read back from the pagefile.
    private static string ApplyBoundedPressure()
    {
        var status = MemoryStatus();
        var target = (long)status.AvailPhys + 256 * MiB;
        var commitHeadroom = (long)status.AvailPageFile - 1024 * MiB;
        target = Math.Min(target, commitHeadroom);
        if (target < 256 * MiB)
            return "Insufficient commit headroom for bounded pressure; observation only.";
        const long chunk = 64 * MiB;
        var chunks = new List<IntPtr>();
        var timer = Stopwatch.StartNew();
        try
        {
            for (long committed = 0; committed < target && timer.Elapsed < TimeSpan.FromSeconds(60); committed += chunk)
            {
                var memory = VirtualAlloc(IntPtr.Zero, (nuint)chunk, 0x3000 /* MEM_COMMIT | MEM_RESERVE */, 4 /* PAGE_READWRITE */);
                if (memory == IntPtr.Zero)
                    break;
                chunks.Add(memory);
                Touch(memory, chunk, (byte)chunks.Count);
            }
            // Second pass: pages trimmed to the pagefile are read back.
            foreach (var memory in chunks)
                Touch(memory, chunk, 0x5A);
            return FormattableString.Invariant(
                $"Pressure committed {chunks.Count * chunk / MiB} MiB (available was {status.AvailPhys / (ulong)MiB} MiB) in {timer.Elapsed.TotalSeconds:F0} s.");
        }
        finally
        {
            foreach (var memory in chunks)
                VirtualFree(memory, 0, 0x8000 /* MEM_RELEASE */);
        }
    }

    private static void Touch(IntPtr memory, long bytes, byte value)
    {
        for (long offset = 0; offset < bytes; offset += 4096)
            Marshal.WriteByte(memory, (int)offset, value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    private static MemoryStatusEx MemoryStatus()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return status;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(IntPtr address, nuint size, uint type);
}
