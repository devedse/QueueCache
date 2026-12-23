using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Runtime.Versioning;
using QueueCache.Management;

namespace QueueCache.Operations;

/// <summary>
/// T083 failure/cancellation orders on a validated disposable non-OS volume: a failed old drain while a
/// newer paging write waits, a short last sparse segment, and cancellation of a capacity-blocked write.
/// T053 lower-IRP allocation failure: a transient failure retries without faulting; exhaustion faults
/// with the dirty version retained. T083 failed direct paging write: the error reaches the application,
/// the cache stays healthy and a later save succeeds. T053 release race: the cache is repeatedly applied,
/// flushed, disabled and released under concurrent unbuffered writes and reads. T053 map failure: an
/// application paging write whose buffer cannot be mapped falls back to the ordered direct path.
/// Each stage restores a healthy cache (Retry) itself; faults are driver lab hooks, never raw disk writes.
/// </summary>
[SupportedOSPlatform("windows")]
public static class OrderingFaultScenarios
{
    private const int MiB = 1 << 20;
    private const int FileBytes = 8 * MiB;
    private const int Offset = 4 * MiB;
    private const int BlockBytes = 4096;
    private const ulong GateFail = 1, GateShort = 2;
    // Driver lab faults and limits (writecache.h): 8 fails three IRP builds on one drain batch,
    // 9 fails every build until cleared; a drain faults after 250 consecutive failed builds.
    private const ulong FaultTransientAllocation = 8, FaultExhaustedAllocation = 9, FaultDirectWrite = 10,
        FaultPagingMap = 11;
    private const ulong SimulatedAllocationFailures = 3, AllocationAttempts = 250;
    private const uint InsufficientResources = 0xC000009A;
    private const int ReleaseCyclesRequired = 10, ReleaseFileBytes = 32 * MiB, ReleaseBlockBytes = 64 * 1024,
        ReleaseMaxPasses = 40;

    /// <summary>A transient lower-IRP allocation failure must be retried: the flush succeeds, the cache stays healthy.</summary>
    internal static string VerifyAllocationRetry(ulong? before, ulong? after, bool flushSucceeded, int lastError)
    {
        if (before is null || after is null)
            throw new NotSupportedException("Allocation retry evidence requires Diagnostics V11.");
        var retries = after.Value - before.Value;
        if (retries < SimulatedAllocationFailures)
            throw new IOException($"Only {retries} lower IRP build retries were recorded; the simulated failure was not exercised.");
        if (!flushSucceeded || lastError != 0)
            throw new IOException($"A transient allocation failure failed the flush or faulted the cache (0x{lastError:X8}).");
        return $"{retries} failed lower IRP build(s) were retried before submission; the flush barrier " +
            "succeeded and the cache stayed healthy.";
    }

    /// <summary>A failed direct paging write must reach the application without faulting the cache.</summary>
    internal static string VerifyDirectWriteFailure(bool flushFailed, int lastError, ulong? directBefore,
        ulong? directAfter)
    {
        if (directBefore is null || directAfter is null)
            throw new NotSupportedException("Direct paging write evidence requires Diagnostics V10.");
        if (directAfter.Value <= directBefore.Value)
            throw new IOException("No direct paging write was recorded; the forced direct path was not exercised.");
        if (!flushFailed)
            throw new IOException("The mapped flush reported success although its direct paging write failed: false success.");
        if (lastError != 0)
            throw new IOException($"A failed direct paging write faulted the cache (0x{lastError:X8}); it owns no cached data.");
        return $"The forced direct paging write failed ({directAfter - directBefore} direct write(s)); the mapped " +
            "flush reported the error and the cache stayed healthy.";
    }

    /// <summary>Cache lifecycle under load: every read is a whole written version and the final media is the
    /// last pass. Too few lifecycle cycles during the load leave the race unexercised (SKIP).</summary>
    internal static CheckResult VerifyReleaseUnderLoad(string label, int cycles, int passes, long reads,
        int mismatches, bool finalMatches)
    {
        if (mismatches != 0)
            throw new IOException($"{label}: {mismatches} of {reads} concurrent reads returned a block that was " +
                "neither the previous nor the current written version.");
        if (!finalMatches)
            throw new IOException($"{label}: after release the file was not the last written pass.");
        var detail = $"{cycles} apply/flush/disable/release cycles ran during {passes} unbuffered write passes; " +
            $"{reads} concurrent reads each returned a whole written version and the released file matched the last pass.";
        return cycles < ReleaseCyclesRequired
            ? new(label, "SKIP", detail + $" Fewer than {ReleaseCyclesRequired} cycles overlapped the load; the race is unexercised.")
            : new(label, "PASS", detail);
    }

    /// <summary>An unmappable application paging write must still complete through the direct path.</summary>
    // The fallback is counted as a map failure and reaches the disk as a forwarded original paging write
    // (V8 source attribution); it is not a classification-time direct write.
    internal static string VerifyPagingMapFallback(bool saved, int lastError, ulong? mapBefore, ulong? mapAfter,
        ulong? directBefore, ulong? directAfter)
    {
        if (mapBefore is null || mapAfter is null || directBefore is null || directAfter is null)
            throw new NotSupportedException("Map-failure evidence requires Diagnostics V8.");
        if (mapAfter.Value <= mapBefore.Value)
            throw new IOException("No paging map failure was recorded; the simulated failure was not exercised.");
        if (directAfter.Value <= directBefore.Value)
            throw new IOException("The unmappable paging write was not forwarded to the disk as an original paging write.");
        if (!saved || lastError != 0)
            throw new IOException($"The mapped save failed or the cache faulted (saved {saved}, 0x{lastError:X8}).");
        return $"{mapAfter - mapBefore} paging write map failure(s) fell back to the ordered direct path " +
            $"({directAfter - directBefore} forwarded paging write(s)); the mapped save succeeded and the cache stayed healthy. " +
            "Counters are device-wide.";
    }

    /// <summary>A lasting allocation failure must fault the cache with the dirty version retained, not hang.</summary>
    internal static string VerifyAllocationExhaustion(ulong? before, ulong? after, bool flushFailed, int lastError,
        ulong dirtyBytes, ulong ownedBytes, double seconds)
    {
        if (before is null || after is null)
            throw new NotSupportedException("Allocation exhaustion evidence requires Diagnostics V11.");
        var retries = after.Value - before.Value;
        if (retries < AllocationAttempts - 1)
            throw new IOException($"Only {retries} lower IRP build retries before the fault; the bound was not reached.");
        if (!flushFailed || unchecked((uint)lastError) != InsufficientResources)
            throw new IOException($"Exhausted allocation did not fail the flush with STATUS_INSUFFICIENT_RESOURCES " +
                $"(flush failed {flushFailed}, last error 0x{lastError:X8}).");
        if (dirtyBytes < ownedBytes)
            throw new IOException($"Expected the {ownedBytes}-byte owned version to stay dirty, found {dirtyBytes}.");
        return $"After {retries} retried IRP builds ({seconds:F1} s) the flush failed and the cache faulted with " +
            $"STATUS_INSUFFICIENT_RESOURCES; {dirtyBytes} dirty bytes (including the owned {ownedBytes}) were retained.";
    }

    /// <summary>After a failed disk write, Windows must still be able to load file data that the disk has, whether or not
    /// it is cached too (plan 242): on C: that includes the programs needed to press Retry.</summary>
    internal static string VerifyPageInAfterFailedDrain(bool flushFailed, int lastError, string? readError, bool matches,
        ulong? forwardedBefore, ulong? forwardedAfter)
    {
        if (forwardedBefore is null || forwardedAfter is null)
            throw new NotSupportedException("Page-in evidence requires Diagnostics V8.");
        if (!flushFailed || lastError == 0)
            throw new IOException($"The simulated failure did not fault the cache (flush failed {flushFailed}, last error 0x{lastError:X8}).");
        if (readError is not null)
            throw new IOException($"Windows could not load file data after a failed disk write: {readError}");
        if (!matches)
            throw new IOException("The file data loaded after a failed disk write was wrong.");
        if (forwardedAfter.Value <= forwardedBefore.Value)
            throw new IOException("No page-in reached the disk; the case was not exercised.");
        return $"With the cache faulted (0x{lastError:X8}), {forwardedAfter - forwardedBefore} page-in(s) went to the disk " +
            "and the file's bytes matched, for its cached and its uncached half.";
    }

    /// <summary>A failed old drain must stop the newer overlapping paging write before submission.</summary>
    internal static string VerifyFailedOldDrain(CacheLabGate? gate, bool directFailed, bool faulted, ulong dirtyBytes)
    {
        if (gate is null)
            throw new NotSupportedException("Failure ordering requires Diagnostics V9.");
        if (gate.Hits != 1 || gate.OldSubmitSeq == 0 || gate.OldLowerDoneSeq <= gate.OldSubmitSeq)
            throw new IOException("The owned old drain was not submitted and completed at the lower device under the gate.");
        if (gate.DirectWaitSeq == 0)
            throw new IOException("The newer paging write never waited for the held old drain.");
        if (gate.DirectSubmitSeq != 0)
            throw new IOException($"The newer paging write was submitted (sequence {gate.DirectSubmitSeq}) although the older drain failed.");
        if (!directFailed)
            throw new IOException("The newer paging write reported success although it was never written: false success.");
        if (!faulted || dirtyBytes < BlockBytes)
            throw new IOException($"Failure did not fault the cache or lost the acknowledged dirty version (dirty {dirtyBytes}).");
        return $"Old drain submitted ({gate.OldSubmitSeq}) and failed after lower completion ({gate.OldLowerDoneSeq}); " +
            $"the newer paging write waited ({gate.DirectWaitSeq}), was never submitted and reported failure; " +
            $"the cache faulted with {dirtyBytes} dirty bytes retained.";
    }

    /// <summary>A short last sparse segment must keep the whole version dirty and fault the cache.</summary>
    internal static string VerifyShortSparse(CacheLabGate? gate, bool flushFailed, bool faulted, ulong dirtyBytes,
        ulong sparseBytes)
    {
        if (gate is null)
            throw new NotSupportedException("Sparse failure requires Diagnostics V9.");
        if (gate.Hits != 1 || gate.OldSubmitSeq == 0 || gate.OldLowerDoneSeq <= gate.OldSubmitSeq)
            throw new IOException("The owned sparse version was not drained under the gate.");
        if (!flushFailed || !faulted)
            throw new IOException("A short sparse completion did not fail the flush and fault the cache: false success.");
        // Other dirty data (e.g. NTFS log writes) may coexist; the owned version must not be dropped.
        if (dirtyBytes < sparseBytes)
            throw new IOException($"Expected the whole {sparseBytes}-byte sparse version to remain dirty, found {dirtyBytes}.");
        return $"The last sparse run completed short; the flush failed, the cache faulted and {dirtyBytes} dirty bytes " +
            $"(including the whole {sparseBytes}-byte sparse version) stayed dirty for ordered retry. A short report " +
            "still wrote the data, so this retention count, not the final bytes, is the proof.";
    }

    public static IReadOnlyList<CheckResult> Run(DiskTarget target, CacheDevice device, string workDirectory)
    {
        target.ValidateCurrent();
        if (target.IsBoot || target.IsSystem || target.IsPaging ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(workDirectory)), target.Root,
                StringComparison.OrdinalIgnoreCase) || Directory.Exists(workDirectory))
            throw new IOException("Fault ordering requires a fresh owned directory on a non-OS disk.");
        if (device.GetDiagnostics().LabGate is null)
            throw new NotSupportedException("Fault ordering requires Diagnostics V9 (plan-39+ driver).");
        Directory.CreateDirectory(workDirectory);
        List<CheckResult> checks =
        [
            RunFailedOldDrain(target, device, workDirectory),
            RunShortSparse(target, device, workDirectory),
            RunCancelledBlockedWrite(target, device, workDirectory),
            RunAllocationRetry(target, device, workDirectory),
            RunAllocationExhaustion(target, device, workDirectory),
            RunDirectWriteFailure(target, device, workDirectory),
            RunReleaseUnderLoad(target, device, workDirectory),
            RunPagingMapFailure(target, device, workDirectory),
            RunPageInAfterFailedDrain(target, device, workDirectory)
        ];
        // ReFS answers the injected write failures as a real disk error: it takes the volume offline until it is
        // mounted again (event 134), and a later volume flush fails. Remount it so the volume is usable again.
        if (string.Equals(new DriveInfo(target.Root).DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase))
            checks.Add(RemountAfterInjectedFailures(target));
        return checks;
    }

    private static CheckResult RemountAfterInjectedFailures(DiskTarget target)
    {
        using (var volume = CreateFileW($@"\\.\{target.Letter}:", 0xC0000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (volume.IsInvalid)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the volume to remount it.");
            if (!DeviceIoControl(volume, 0x00090020 /* FSCTL_DISMOUNT_VOLUME */, null, 0, null, 0, out _, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot dismount the volume.");
        }
        _ = Directory.GetFileSystemEntries(target.Root); // The next access mounts the volume again.
        using var flush = CreateFileW($@"\\.\{target.Letter}:", 0xC0000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        var flushed = !flush.IsInvalid && FlushFileBuffers(flush);
        return new("ordering-faults/refs-remount", flushed ? "PASS" : "FAIL",
            "ReFS took the volume offline after the injected write failures, as it does for real disk errors; after a remount a volume flush " +
            (flushed ? "succeeded." : $"still failed (Win32 {Marshal.GetLastWin32Error()})."));
    }

    private static void ApplyEager(DiskTarget target, int budgetMiB, DrainAlgorithm drain = DrainAlgorithm.Eager) =>
        ConfigurationManager.Apply(target, new CacheConfiguration(budgetMiB, CachePreset.Fast)
        {
            Options = new CacheOptions(Drain: drain, MaxDirtyAgeMs: 3600000, Parallelism: 1, RetainWrites: false)
        }, true);

    internal static string CreateOwned(string workDirectory, string name)
    {
        // Write the whole file once so its valid data length covers every owned range. Otherwise NTFS
        // zero-fills the gap before a later write with a paging write, and the paging fence then
        // (correctly) drains the owned version early, defeating the arranged order. Since T085 that
        // zero-fill is also admitted and drained ahead of the owned write. Used by paging-coherence too.
        var path = Path.Combine(workDirectory, name);
        var zeros = new byte[MiB];
        using (var file = new AlignedFile(path, MiB, create: true))
        {
            for (var offset = 0; offset < FileBytes; offset += MiB)
                file.Write(offset, zeros);
            file.Flush();
        }
        return path;
    }

    private static long GateOffset(string path, DiskTarget target)
    {
        var disk = PagingCoherenceScenarios.DiskOffsetOf(path, Offset, target.Root);
        return disk % BlockBytes == 0 ? disk :
            throw new NotSupportedException("The owned block is not 4 KiB aligned on disk.");
    }

    // Clear the fault through the maintained Retry barrier and prove the cache is clean again.
    // Under Deferred, NTFS metadata admitted after the barrier legitimately stays dirty; there a
    // second flush must succeed and the owned bytes are proven after release instead.
    private static void Recover(CacheDevice device, string label, bool deferred = false)
    {
        device.Control(WriteCacheAction.LabGate, value: 0);
        device.SetSpecialRanges([], SpecialRangeKind.ForceDirect);
        var accepted = device.GetWriteCacheState().AcceptedBytes;
        device.Control(WriteCacheAction.Retry);
        if (deferred)
            device.Control(WriteCacheAction.Flush);
        var state = device.GetWriteCacheState();
        // NTFS repeats its failed log write right after the barrier, so a newer write may be draining here (plan 239).
        // Only then wait for it. Data left without any newer write is what Retry should have drained: fail at once.
        for (var waited = Stopwatch.StartNew();
             NewerWriteDraining(accepted, state, deferred) && waited.ElapsedMilliseconds < 5000;
             state = device.GetWriteCacheState())
            Thread.Sleep(1);
        if (!Recovered(state, deferred))
            throw new IOException($"{label}: Retry did not restore a clean healthy cache " +
                $"(error 0x{state.LastError:X8}, dirty {state.DirtyBytes}, in flight {state.InFlightBytes}).");
    }

    internal static bool Recovered(WriteCacheState state, bool deferred) =>
        state.LastError == 0 && state.InFlightBytes == 0 && (deferred || state.DirtyBytes == 0);

    /// <summary>The cache is healthy but not clean, and it accepted a write since just before Retry.</summary>
    internal static bool NewerWriteDraining(ulong acceptedBeforeRetry, WriteCacheState state, bool deferred) =>
        state.LastError == 0 && !Recovered(state, deferred) && state.AcceptedBytes != acceptedBeforeRetry;

    private static void ReleaseAndRead(CacheDevice device, string path, long offset, byte[] actual)
    {
        device.Control(WriteCacheAction.Flush);
        device.Control(WriteCacheAction.Disable);
        device.Control(WriteCacheAction.Release);
        using var file = new AlignedFile(path, actual.Length, create: false, alignment: 512);
        file.Read(offset, actual);
    }

    private static CheckResult RunFailedOldDrain(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/failed-old-drain-blocks-direct";
        var path = CreateOwned(workDirectory, "failed-old-drain.bin");
        ApplyEager(target, 64);
        var a = new byte[BlockBytes];
        var b = new byte[BlockBytes];
        new Random(104851).NextBytes(a);
        new Random(104857).NextBytes(b);
        var gateOffset = GateOffset(path, target);
        var directFailed = false;
        string evidence;
        // The waiting newer write must be a direct paging write (not T085 RAM admission).
        device.SetSpecialRanges([new DiskRange(gateOffset, BlockBytes)], SpecialRangeKind.ForceDirect);
        device.Control(WriteCacheAction.LabGate, (ulong)gateOffset, GateFail << 48 | 500UL << 32 | BlockBytes);
        try
        {
            using (var file = new AlignedFile(path, BlockBytes, create: false))
                file.Write(Offset, a);
            CacheLabGate? held = null;
            if (!SpinWait.SpinUntil(() =>
                {
                    held = device.GetDiagnostics().LabGate;
                    return held is { State: 2, OldLowerDoneSeq: > 0 };
                }, 8000))
                throw new IOException($"{label}: the old drain was not held after lower completion (state {held?.State}).");
            try
            {
                using var map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite);
                using var view = map.CreateViewAccessor(0, FileBytes, MemoryMappedFileAccess.ReadWrite);
                view.WriteArray(Offset, b, 0, b.Length);
                view.Flush();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
            {
                directFailed = true;
            }
            var state = device.GetWriteCacheState();
            evidence = VerifyFailedOldDrain(device.GetDiagnostics().LabGate, directFailed, state.LastError != 0,
                state.DirtyBytes);
        }
        finally
        {
            Recover(device, label);
        }
        // After recovery the retained old version was drained; nothing but A or B may be on media.
        var actual = new byte[BlockBytes];
        using (var file = new AlignedFile(path, BlockBytes, create: false))
            file.Read(Offset, actual);
        if (!actual.AsSpan().SequenceEqual(a) && !actual.AsSpan().SequenceEqual(b))
            throw new IOException($"{label}: after Retry the block held neither the old nor the newer version.");
        // A new explicit mapped save now succeeds and is final.
        using (var map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite))
        using (var view = map.CreateViewAccessor(0, FileBytes, MemoryMappedFileAccess.ReadWrite))
        {
            view.WriteArray(Offset, b, 0, b.Length);
            view.Flush();
        }
        ReleaseAndRead(device, path, Offset, actual);
        if (!actual.AsSpan().SequenceEqual(b))
            throw new IOException($"{label}: the repeated mapped save was not the released-cache media.");
        return new(label, "PASS", evidence + " Retry drained the retained version; a repeated mapped save succeeded " +
            "and matched after release.");
    }

    private static CheckResult RunShortSparse(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/sparse-last-segment-short-retains-version";
        var path = CreateOwned(workDirectory, "short-sparse.bin");
        // Deferred keeps both sparse runs in one version until the explicit flush drains it.
        ApplyEager(target, 64, DrainAlgorithm.Deferred);
        var first = new byte[1024];
        var second = new byte[1024];
        new Random(104869).NextBytes(first);
        new Random(104879).NextBytes(second);
        var gateOffset = GateOffset(path, target);
        var flushFailed = false;
        string evidence;
        using (var file = new AlignedFile(path, 1024 * 4, create: false, alignment: 512))
        {
            file.Write(Offset + 512, first);   // sectors 1-2
            file.Write(Offset + 2560, second); // sectors 5-6: a separate, last run
        }
        var admitted = device.GetWriteCacheState();
        if (admitted.DirtyBytes < 2048)
            throw new IOException($"{label}: the 2048-byte sparse version was not admitted ({admitted.DirtyBytes} dirty bytes).");
        device.Control(WriteCacheAction.LabGate, (ulong)gateOffset, GateShort << 48 | 50UL << 32 | BlockBytes);
        try
        {
            try
            {
                device.Control(WriteCacheAction.Flush);
            }
            catch (Win32Exception)
            {
                flushFailed = true;
            }
            var state = device.GetWriteCacheState();
            evidence = VerifyShortSparse(device.GetDiagnostics().LabGate, flushFailed, state.LastError != 0,
                state.DirtyBytes, 2048);
        }
        finally
        {
            Recover(device, label);
        }
        var expected = new byte[BlockBytes];
        first.CopyTo(expected, 512);
        second.CopyTo(expected, 2560);
        var actual = new byte[BlockBytes];
        ReleaseAndRead(device, path, Offset, actual);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new IOException($"{label}: after Retry the sparse runs or untouched guard sectors were wrong.");
        return new(label, "PASS", evidence + " Retry rewrote the whole version; both runs and all four untouched " +
            "guard sectors matched after release.");
    }

    private static CheckResult RunCancelledBlockedWrite(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/cancel-capacity-blocked-write";
        const int writerBytes = 32 * MiB;
        var path = Path.Combine(workDirectory, "cancelled-writer.bin");
        var baseline = new byte[MiB];
        var update = new byte[MiB];
        new Random(104891).NextBytes(baseline);
        new Random(104903).NextBytes(update);
        // Baseline written while caching is released: valid data length covers the whole file on media.
        using (var file = new AlignedFile(path, MiB, create: true))
            for (var offset = 0; offset < writerBytes; offset += MiB)
                file.Write(offset, baseline);
        ApplyEager(target, 16);
        var throttleBefore = device.GetWriteCacheState().ThrottleWaits;
        var completedBlocks = 0;
        Exception? writerError = null;
        device.Control(WriteCacheAction.LabDelay, value: 200);
        var cancelled = false;
        try
        {
            using var writerFile = new AlignedFile(path, MiB, create: false);
            var writer = Task.Run(() =>
            {
                try
                {
                    for (var offset = 0; offset < writerBytes; offset += MiB)
                    {
                        writerFile.Write(offset, update);
                        Interlocked.Increment(ref completedBlocks);
                    }
                }
                catch (Exception exception)
                {
                    writerError = exception;
                }
            });
            if (!SpinWait.SpinUntil(() => writer.IsCompleted ||
                    device.GetWriteCacheState().ThrottleWaits > throttleBefore, 15000) || writer.IsCompleted)
                throw new IOException($"{label}: the writer never became capacity-blocked.");
            Thread.Sleep(300); // Let the blocked request settle in the capacity wait.
            // NTFS splits a write whose range lies in two extents into associated requests, and cancelling the write
            // does not reach those: it completes normally. So cancel again until a write in one extent is hit (plan 239).
            var deadline = Stopwatch.StartNew();
            do
                cancelled |= writerFile.CancelPending();
            while (!writer.Wait(100) && deadline.ElapsedMilliseconds < 10000);
            if (!writer.IsCompleted)
                throw new IOException($"{label}: the cancelled capacity-blocked write did not complete within 10 s.");
        }
        finally
        {
            device.Control(WriteCacheAction.LabDelay, value: 0);
        }
        var state = device.GetWriteCacheState();
        if (state.LastError != 0)
            throw new IOException($"{label}: cancellation faulted the cache (0x{state.LastError:X8}).");
        var cancelledBlock = Volatile.Read(ref completedBlocks);
        var aborted = writerError is Win32Exception { NativeErrorCode: 995 };
        if (writerError is not null && !aborted)
            throw new IOException($"{label}: the writer failed with an unexpected error.", writerError);
        var actual = new byte[MiB];
        ReleaseAndRead(device, path, 0, actual);
        using (var file = new AlignedFile(path, MiB, create: false))
            for (var block = 0; block < writerBytes / MiB; block++)
            {
                file.Read((long)block * MiB, actual);
                var expected = block < cancelledBlock ? update : baseline;
                if (!actual.AsSpan().SequenceEqual(expected))
                    throw new IOException($"{label}: block {block} held the wrong version after release " +
                        $"(completed {cancelledBlock}, aborted {aborted}).");
            }
        var detail = $"{cancelledBlock} acknowledged 1 MiB write(s) persisted; ";
        if (!cancelled || !aborted)
            return new(label, "SKIP", detail + "the blocked write completed before cancellation reached it " +
                $"(cancel issued {cancelled}); cancellation of a capacity-blocked request is unproven.");
        return new(label, "PASS", detail + $"the capacity-blocked write {cancelledBlock} was cancelled " +
            "(ERROR_OPERATION_ABORTED), was not admitted (its range and all later blocks kept the baseline after release), " +
            "and the cache stayed healthy.");
    }

    private static (string Path, byte[] Data) WriteDeferred(DiskTarget target, CacheDevice device, string workDirectory,
        string name, int seed, string label)
    {
        var path = CreateOwned(workDirectory, name);
        ApplyEager(target, 64, DrainAlgorithm.Deferred);
        var data = new byte[MiB];
        new Random(seed).NextBytes(data);
        using (var file = new AlignedFile(path, MiB, create: false))
            file.Write(Offset, data);
        var admitted = device.GetWriteCacheState();
        if (admitted.DirtyBytes < MiB)
            throw new IOException($"{label}: the owned 1 MiB was not held dirty ({admitted.DirtyBytes} dirty bytes).");
        return (path, data);
    }

    private static CheckResult RunAllocationRetry(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/drain-allocation-retry";
        var (path, data) = WriteDeferred(target, device, workDirectory, "allocation-retry.bin", 104917, label);
        var before = device.GetDiagnostics().LowerAllocationRetries;
        var flushSucceeded = true;
        device.Control(WriteCacheAction.LabFault, value: FaultTransientAllocation);
        try
        {
            device.Control(WriteCacheAction.Flush);
        }
        catch (Win32Exception)
        {
            flushSucceeded = false;
        }
        finally
        {
            device.Control(WriteCacheAction.LabFault, value: 0);
        }
        var state = device.GetWriteCacheState();
        string evidence;
        try
        {
            evidence = VerifyAllocationRetry(before, device.GetDiagnostics().LowerAllocationRetries, flushSucceeded,
                state.LastError);
        }
        finally
        {
            Recover(device, label, deferred: true);
        }
        var actual = new byte[MiB];
        ReleaseAndRead(device, path, Offset, actual);
        if (!actual.AsSpan().SequenceEqual(data))
            throw new IOException($"{label}: the owned 1 MiB did not match after release.");
        return new(label, "PASS", evidence + " The owned 1 MiB matched after release.");
    }

    private static CheckResult RunAllocationExhaustion(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/drain-allocation-exhaustion-faults";
        var (path, data) = WriteDeferred(target, device, workDirectory, "allocation-exhaustion.bin", 104933, label);
        var before = device.GetDiagnostics().LowerAllocationRetries;
        var flushFailed = false;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        string evidence;
        device.Control(WriteCacheAction.LabFault, value: FaultExhaustedAllocation);
        try
        {
            try
            {
                device.Control(WriteCacheAction.Flush);
            }
            catch (Win32Exception)
            {
                flushFailed = true;
            }
            timer.Stop();
            var state = device.GetWriteCacheState();
            evidence = VerifyAllocationExhaustion(before, device.GetDiagnostics().LowerAllocationRetries, flushFailed,
                state.LastError, state.DirtyBytes, MiB, timer.Elapsed.TotalSeconds);
        }
        finally
        {
            device.Control(WriteCacheAction.LabFault, value: 0);
            Recover(device, label, deferred: true);
        }
        var actual = new byte[MiB];
        ReleaseAndRead(device, path, Offset, actual);
        if (!actual.AsSpan().SequenceEqual(data))
            throw new IOException($"{label}: after Retry the owned 1 MiB did not match after release.");
        return new(label, "PASS", evidence + " Retry drained it and the owned 1 MiB matched after release.");
    }

    internal static void MappedSave(string path, byte[] data, bool shareAll = false)
    {
        using var stream = shareAll ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete) : null;
        using var map = stream is null
            ? MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite)
            : MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: true);
        using var view = map.CreateViewAccessor(0, FileBytes, MemoryMappedFileAccess.ReadWrite);
        view.WriteArray(Offset, data, 0, data.Length);
        view.Flush();
    }

    private static CheckResult RunPageInAfterFailedDrain(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/page-in-after-failed-drain";
        // Written unbuffered with the cache released, so QueueCache holds nothing of this file yet.
        var readPath = Path.Combine(workDirectory, "page-in.bin");
        var expected = new byte[FileBytes];
        new Random(105071).NextBytes(expected);
        using (var file = new AlignedFile(readPath, MiB, create: true))
        {
            for (var offset = 0; offset < FileBytes; offset += MiB)
                file.Write(offset, expected.AsSpan(offset, MiB).ToArray());
            file.Flush();
        }
        // Opened before the failure, so that only the data itself is read during it.
        using var reader = new FileStream(readPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        var (path, data) = WriteDeferred(target, device, workDirectory, "page-in-dirty.bin", 105097, label);
        // QueueCache now keeps the first half clean, as it does with much-used programs; the second half stays uncached.
        var actual = new byte[FileBytes];
        var cachedBefore = device.GetWriteCacheState().CleanReadBytes;
        using (var file = new AlignedFile(readPath, MiB, create: false, sharedReadOnly: true))
        {
            var part = new byte[MiB];
            for (var offset = 0; offset < FileBytes / 2; offset += MiB)
                file.Read(offset, part);
        }
        if (device.GetWriteCacheState().CleanReadBytes < cachedBefore + FileBytes / 2)
            throw new IOException($"{label}: the cache did not keep the first half of the file, so its case was not exercised.");
        StandbyMemory.Purge(); // A virus scanner may have loaded the file into Windows' own memory.
        var flushFailed = false;
        string evidence;
        try
        {
            device.Control(WriteCacheAction.LabFault, value: FaultExhaustedAllocation);
            try
            {
                device.Control(WriteCacheAction.Flush);
            }
            catch (Win32Exception)
            {
                flushFailed = true;
            }
            finally
            {
                device.Control(WriteCacheAction.LabFault, value: 0);
            }
            var before = device.GetDiagnostics().LowerSources?.PagingForwardedReads;
            string? readError = null;
            try
            {
                reader.ReadExactly(actual);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                readError = exception.Message;
            }
            // Still faulted after the read: nothing cleared the error meanwhile.
            evidence = VerifyPageInAfterFailedDrain(flushFailed, device.GetWriteCacheState().LastError, readError,
                actual.AsSpan().SequenceEqual(expected), before, device.GetDiagnostics().LowerSources?.PagingForwardedReads);
        }
        finally
        {
            Recover(device, label, deferred: true);
        }
        var released = new byte[MiB];
        ReleaseAndRead(device, path, Offset, released);
        if (!released.AsSpan().SequenceEqual(data))
            throw new IOException($"{label}: after Retry the owned 1 MiB did not match after release.");
        return new(label, "PASS", evidence + " Retry drained the failed write and its bytes matched after release.");
    }

    private static CheckResult RunDirectWriteFailure(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/direct-paging-write-failure";
        var path = CreateOwned(workDirectory, "direct-write-failure.bin");
        ApplyEager(target, 64);
        var failed = new byte[BlockBytes];
        var saved = new byte[BlockBytes];
        new Random(104947).NextBytes(failed);
        new Random(104953).NextBytes(saved);
        var gateOffset = GateOffset(path, target);
        device.SetSpecialRanges([new DiskRange(gateOffset, BlockBytes)], SpecialRangeKind.ForceDirect);
        var directBefore = device.GetDiagnostics().PagingAdmission?.DirectWrites;
        var flushFailed = false;
        string evidence;
        try
        {
            device.Control(WriteCacheAction.LabFault, value: FaultDirectWrite);
            try
            {
                MappedSave(path, failed);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
            {
                flushFailed = true;
            }
            finally
            {
                device.Control(WriteCacheAction.LabFault, value: 0);
            }
            evidence = VerifyDirectWriteFailure(flushFailed, device.GetWriteCacheState().LastError, directBefore,
                device.GetDiagnostics().PagingAdmission?.DirectWrites);
            MappedSave(path, saved);
        }
        finally
        {
            Recover(device, label);
        }
        var actual = new byte[BlockBytes];
        ReleaseAndRead(device, path, Offset, actual);
        if (!actual.AsSpan().SequenceEqual(saved))
            throw new IOException($"{label}: the later successful save was not the released-cache media.");
        return new(label, "PASS", evidence + " A later mapped save succeeded and matched after release. The forced " +
            "write did reach the disk, so this does not prove the failed range's clean view was dropped.");
    }

    private static byte[] ReleasePattern(int pass, int block)
    {
        var data = new byte[ReleaseBlockBytes];
        new Random(unchecked(104999 + pass * 100_003 + block)).NextBytes(data);
        return data;
    }

    private static CheckResult RunReleaseUnderLoad(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/release-under-load";
        const int blocks = ReleaseFileBytes / ReleaseBlockBytes;
        var path = Path.Combine(workDirectory, "release-under-load.bin");
        // Pass 0 is written while caching is released, so valid data length covers the file.
        using (var file = new AlignedFile(path, ReleaseBlockBytes, create: true))
            for (var block = 0; block < blocks; block++)
                file.Write((long)block * ReleaseBlockBytes, ReleasePattern(0, block));
        var pass = 0;
        var cycles = 0;
        var mismatches = 0;
        long reads = 0;
        Exception? loadError = null;
        using var writerFile = new AlignedFile(path, ReleaseBlockBytes, create: false, shareRead: true);
        var writer = Task.Run(() =>
        {
            try
            {
                while (Volatile.Read(ref pass) < ReleaseMaxPasses &&
                       (Volatile.Read(ref cycles) < ReleaseCyclesRequired || Volatile.Read(ref pass) < 2))
                {
                    var next = Volatile.Read(ref pass) + 1;
                    Volatile.Write(ref pass, next);
                    for (var block = 0; block < blocks; block++)
                        writerFile.Write((long)block * ReleaseBlockBytes, ReleasePattern(next, block));
                }
            }
            catch (Exception exception)
            {
                loadError = exception;
            }
        });
        var reader = Task.Run(() =>
        {
            try
            {
                using var readFile = new AlignedFile(path, ReleaseBlockBytes, create: false, sharedReadOnly: true);
                var random = new Random(105019);
                var actual = new byte[ReleaseBlockBytes];
                while (!writer.IsCompleted)
                {
                    var block = random.Next(blocks);
                    var first = Volatile.Read(ref pass);
                    readFile.Read((long)block * ReleaseBlockBytes, actual);
                    var last = Volatile.Read(ref pass);
                    var whole = false;
                    for (var candidate = Math.Max(0, first - 1); candidate <= last && !whole; candidate++)
                        whole = actual.AsSpan().SequenceEqual(ReleasePattern(candidate, block));
                    if (!whole)
                        Interlocked.Increment(ref mismatches);
                    Interlocked.Increment(ref reads);
                }
            }
            catch (Exception exception)
            {
                loadError ??= exception;
            }
        });
        var schedule = new Random(105037);
        try
        {
            while (!writer.IsCompleted)
            {
                // Alternate drain policy and write retention: retained clean data must not outlive a release.
                var cycle = Volatile.Read(ref cycles);
                ConfigurationManager.Apply(target, new CacheConfiguration(64, CachePreset.Fast)
                {
                    Options = new CacheOptions(Drain: cycle % 2 == 0 ? DrainAlgorithm.Eager : DrainAlgorithm.Idle,
                        MaxDirtyAgeMs: 3600000, Parallelism: 1, RetainWrites: cycle % 3 != 0)
                }, true);
                Thread.Sleep(schedule.Next(20, 200));
                device.Control(WriteCacheAction.Flush);
                Thread.Sleep(schedule.Next(0, 50));
                device.Control(WriteCacheAction.Disable);
                device.Control(WriteCacheAction.Release);
                Interlocked.Increment(ref cycles);
                Thread.Sleep(schedule.Next(0, 100));
            }
        }
        finally
        {
            if (!Task.WaitAll([writer, reader], TimeSpan.FromMinutes(5)))
                throw new IOException($"{label}: the writer or reader did not finish within 5 minutes.");
        }
        if (loadError is not null)
            throw new IOException($"{label}: the concurrent load failed.", loadError);
        var state = device.GetWriteCacheState();
        if (state.LastError != 0)
            throw new IOException($"{label}: the cache faulted during the lifecycle race (0x{state.LastError:X8}).");
        var finalPass = Volatile.Read(ref pass);
        var finalMatches = true;
        var readBack = new byte[ReleaseBlockBytes];
        // The writer handle stays open until this method returns; read through a shared read-only handle.
        using (var file = new AlignedFile(path, ReleaseBlockBytes, create: false, sharedReadOnly: true))
            for (var block = 0; block < blocks && finalMatches; block++)
            {
                file.Read((long)block * ReleaseBlockBytes, readBack);
                finalMatches = readBack.AsSpan().SequenceEqual(ReleasePattern(finalPass, block));
            }
        return VerifyReleaseUnderLoad(label, Volatile.Read(ref cycles), finalPass, Interlocked.Read(ref reads),
            Volatile.Read(ref mismatches), finalMatches);
    }

    private static CheckResult RunPagingMapFailure(DiskTarget target, CacheDevice device, string workDirectory)
    {
        const string label = "ordering-faults/paging-write-map-failure";
        var path = CreateOwned(workDirectory, "paging-map-failure.bin");
        ApplyEager(target, 64);
        var data = new byte[BlockBytes];
        new Random(105059).NextBytes(data);
        var before = device.GetDiagnostics();
        var saved = false;
        string evidence;
        try
        {
            device.Control(WriteCacheAction.LabFault, value: FaultPagingMap);
            try
            {
                MappedSave(path, data);
                saved = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
            {
            }
            finally
            {
                device.Control(WriteCacheAction.LabFault, value: 0);
            }
            var after = device.GetDiagnostics();
            evidence = VerifyPagingMapFallback(saved, device.GetWriteCacheState().LastError,
                before.PagingProgress?.MapFailures, after.PagingProgress?.MapFailures,
                before.LowerSources?.PagingForwardedWrites, after.LowerSources?.PagingForwardedWrites);
        }
        finally
        {
            Recover(device, label);
        }
        var actual = new byte[BlockBytes];
        ReleaseAndRead(device, path, Offset, actual);
        if (!actual.AsSpan().SequenceEqual(data))
            throw new IOException($"{label}: the saved block did not match after release.");
        return new(label, "PASS", evidence + " The saved block matched after release.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputLength,
        byte[]? output, int outputLength, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);
}
