using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using QueueCache.Management;
using QueueCache.Operations;
using QueueCache.Operations.ManagedDisks;

namespace QueueCache.Developer.Verification;

/// <summary>R4 (plan 232, <see cref="RamResetPlan"/>): an owned private RAM disk, published without a partition table,
/// written in 1 MiB requests by four writers per provider worker, each to its own slot and reading every write back,
/// while Windows resets the disk's Storport bus. Nothing else writes to the disk; all evidence stays in the run.</summary>
[SupportedOSPlatform("windows")]
internal static class RamResetScenario
{
    public static async Task<IReadOnlyList<CheckResult>> RunAsync(CacheDevice host, string evidence)
    {
        var checks = new List<CheckResult>(); var phases = new List<RamResetPhase>(); var trace = new List<object>();
        using var provider = WindowsRamDisk.Connect();
        var budget = host.GetWriteCacheState().GlobalReservedBytes;
        var capabilities = provider.Capabilities();
        var statistics = capabilities.Flags.HasFlag(RamDiskFlags.StatisticsSupported);
        var id = Guid.NewGuid(); RamDiskSnapshot? ram = null; WindowsDiskStorage? physical = null;
        var writers = new List<Writer>(); var hung = false;
        Exception? primaryFailure = null;
        void Save(Exception? cleanupFailure = null) => RunStorage.AtomicJson(evidence, new
        {
            ResourceId = id, Environment.ProcessorCount, Writers = writers.Count, StatisticsSupported = statistics,
            Phases = phases, Checks = checks, Trace = trace, PrimaryFailure = primaryFailure?.ToString(), CleanupFailure = cleanupFailure?.ToString()
        });
        try
        {
            RamResetPlan.RequireEmptyAdapter(provider.Enumerate());
            var created = provider.Create(id, RamResetPlan.CapacityBytes, RamResetPlan.SectorBytes);
            if (created.ResourceId != id || created.BootEpoch != capabilities.BootEpoch)
                throw new IOException("Cannot establish ownership of the new RAM disk.");
            ram = created;
            trace.Add(new { Stage = "Created", Native = ram });
            if (created.CapacityBytes != RamResetPlan.CapacityBytes || created.SectorBytes != RamResetPlan.SectorBytes ||
                created.Flags != RamDiskFlags.None)
                throw new IOException("Unexpected RAM disk geometry or state before publication.");
            var published = provider.Publish(created);
            published.RequireSameCreation(created);
            ram = published;
            physical = await WindowsDiskStorage.ResolveRamAsync(provider, ram, default);
            using var control = WindowsDiskStorage.OpenHandle(physical.Path, writable: false);
            byte[] CheckAdapter()
            {
                var scsi = WindowsDiskStorage.Control(control, 0x41018, [], 8); // IOCTL_SCSI_GET_ADDRESS
                RamResetPlan.RequireExclusiveDisk(provider.Enumerate(), created, provider.PortNumber, scsi);
                return scsi;
            }
            var address = CheckAdapter();
            trace.Add(new { Stage = "Published", Native = ram, physical.Path, physical.Number, Port = address[4], PathId = address[5], TargetId = address[6], Lun = address[7] });
            Save();
            var count = RamResetPlan.Writers(Environment.ProcessorCount);
            for (var slot = 0; slot < count; slot++) writers.Add(new Writer(physical.Path, slot));
            RamDiskSnapshot current = ram;
            RamResetCounters Counters()
            {
                var state = provider.Query(current);
                return new(state.WriteBytes, state.Errors, statistics ? provider.Statistics(current)?.WriteRequests : null,
                    provider.ResetProbe(current).Detached);
            }
            RamResetPhase Phase(string name, byte tag, RamResetControl? reset)
            {
                var before = Counters();
                Exception? phaseFailure = null;
                var stop = 0; var clock = Stopwatch.StartNew();
                int issued = 0, accepted = 0; var refused = new List<int>(); var latency = new List<double>();
                try
                {
                    foreach (var writer in writers) writer.Start(tag, () => Volatile.Read(ref stop) != 0);
                    while (clock.Elapsed < RamResetPlan.WarmUpLimit && writers.Any(w => Interlocked.Read(ref w.Writes) == 0 && w.Failure is null))
                        Thread.Sleep(10);
                    if (reset is not { } kind) Thread.Sleep(RamResetPlan.ControlTime);
                    else
                    {
                        var request = RamResetPlan.Request(kind, address[5], address[6], address[7]);
                        var limit = Stopwatch.StartNew();
                        while (issued < RamResetPlan.MaxResets && limit.Elapsed < RamResetPlan.ResetPhaseLimit && writers.All(w => w.Failure is null))
                        {
                            CheckAdapter(); // Outside reset timing and the catch for refused reset IOCTLs.
                            var call = Stopwatch.StartNew(); issued++;
                            try { WindowsDiskStorage.Control(control, RamResetPlan.Code(kind), request, 0); accepted++; }
                            catch (System.ComponentModel.Win32Exception ex) { refused.Add(ex.NativeErrorCode); }
                            latency.Add(call.Elapsed.TotalMilliseconds);
                            Thread.Sleep(RamResetPlan.ResetGap);
                        }
                    }
                }
                catch (Exception ex) { phaseFailure = ex; }
                finally
                {
                    // The writers own their buffers until they finish; never release them while one still runs.
                    Volatile.Write(ref stop, 1);
                    var drain = Stopwatch.StartNew();
                    foreach (var writer in writers)
                        if (!writer.Join(RamResetPlan.DrainLimit - drain.Elapsed)) hung = true;
                }
                if (hung)
                    throw new IOException($"{name}: a writer's request did not complete within {RamResetPlan.DrainLimit.TotalSeconds:F0} s after the last reset; " +
                        "the owned RAM disk is left in place for inspection.", phaseFailure);
                if (phaseFailure is not null)
                    throw new IOException($"{name}: stopped after {issued} reset calls: {phaseFailure.Message}", phaseFailure);
                var seconds = clock.Elapsed.TotalSeconds;
                var after = Counters();
                var failure = writers.Select(w => w.Failure).FirstOrDefault(f => f is not null) ??
                              writers.Select(w => w.Verify()).FirstOrDefault(f => f is not null);
                var phase = new RamResetPhase(name, reset, writers.Count, writers.Sum(w => Interlocked.Read(ref w.Writes)), seconds,
                    issued, accepted, [.. refused], [.. latency], before, after, failure);
                foreach (var writer in writers) writer.Writes = 0;
                phases.Add(phase); Save();
                return phase;
            }

            RamResetProbe WaitFor(RamResetState expected)
            {
                var timer = Stopwatch.StartNew();
                while (true)
                {
                    var probe = provider.ResetProbe(current);
                    if (probe.State == expected) return probe;
                    if (timer.Elapsed > TimeSpan.FromSeconds(4) || probe.State == RamResetState.Expired)
                        throw new IOException($"Expected worker state {expected}, observed {probe}.");
                    Thread.Sleep(5);
                }
            }

            // Hold the original write twice, first between chunks and then before completion.
            // An OS retry can legitimately overwrite the newer bytes once the request completes.
            var expected = writers[1].ReadProbe();
            var initial = Counters();
            var armed = provider.ResetProbe(current, RamResetCommand.Arm);
            if (armed.State != RamResetState.Armed) throw new IOException($"Cannot arm reset probe: {armed}.");
            RamResetProbe held, beforeRelease, inspect;
            RamResetCounters atInspection;
            string? mismatch;
            var older = Task.Run(() => writers[0].WriteProbe(RamResetPlan.OldBytes, 0, 0xA5));
            try
            {
                held = WaitFor(RamResetState.Held);
                var scsi = CheckAdapter();
                const RamResetControl kind = RamResetControl.StorageResetBus;
                WindowsDiskStorage.Control(control, RamResetPlan.Code(kind), RamResetPlan.Request(kind, scsi[5], scsi[6], scsi[7]), 0);
                writers[1].WriteProbe(RamResetPlan.NewBytes, RamResetPlan.FirstChunk, 0xB6);
                beforeRelease = provider.ResetProbe(current);
                provider.ResetProbe(current, RamResetCommand.Resume);
                inspect = WaitFor(RamResetState.Inspect);
                Array.Fill(expected, (byte)0xA5, 0, RamResetPlan.FirstChunk);
                Array.Fill(expected, (byte)0xB6, RamResetPlan.FirstChunk, RamResetPlan.NewBytes);
                mismatch = RamResetPlan.Mismatch(expected, writers[1].ReadProbe());
                atInspection = Counters();
                if (provider.ResetProbe(current) != inspect) throw new IOException("Worker did not remain paused through inspection.");
            }
            finally
            {
                try { provider.ResetProbe(current, RamResetCommand.Release); }
                finally { await older; } // Always join before closing the handle or freeing the buffer.
            }
            Array.Fill(expected, (byte)0xA5);
            mismatch ??= RamResetPlan.Mismatch(expected, writers[1].ReadProbe());
            var overlap = new RamResetOverlap(armed, held, beforeRelease, inspect, provider.ResetProbe(current),
                initial, atInspection, Counters(), mismatch);
            trace.Add(new { Stage = "ExecutingWrite", Overlap = overlap });
            checks.Add(RamResetPlan.OverlapCheck(overlap)); Save();

            var controlPhase = Phase("control", RamResetPlan.ControlTag, null);
            checks.Add(RamResetPlan.ControlCheck(controlPhase)); Save();
            var resetPhases = RamResetPlan.Controls.Select(kind => Phase(RamResetPlan.Name(kind), RamResetPlan.Tag(kind), kind)).ToList();
            checks.Add(RamResetPlan.ResetsCheck(resetPhases, controlPhase));
            checks.Add(RamResetPlan.QueuedWritesCheck(resetPhases)); Save();

            // A distinct pattern after the resets: no completed or abandoned write may land later, and the write gate
            // (every admitted write ended once) and request references must be balanced.
            string? afterFailure = null;
            foreach (var writer in writers)
                if (!writer.Once(RamResetPlan.AfterTag)) afterFailure ??= writer.Failure;
            Thread.Sleep(RamResetPlan.SettleTime);
            afterFailure ??= writers.Select(w => w.Verify()).FirstOrDefault(f => f is not null);
            var owner = Guid.NewGuid();
            var freeze = Task.Run(() => provider.Freeze(current, owner));
            if (!freeze.Wait(RamResetPlan.GateLimit))
            {
                hung = true;
                throw new IOException($"Freeze did not drain the write gate within {RamResetPlan.GateLimit.TotalSeconds:F0} s: an admitted write was never ended.");
            }
            current = provider.Thaw(await freeze, owner);
            afterFailure ??= writers.Select(w => w.Verify()).FirstOrDefault(f => f is not null);
            trace.Add(new { Stage = "AfterReset", Native = current, Failure = afterFailure });
            checks.Add(afterFailure is null
                ? new CheckResult(RamResetPlan.CheckNames[4], "PASS", $"A distinct pattern written to all {writers.Count} slots after the resets read back equal " +
                    $"after {RamResetPlan.SettleTime.TotalMilliseconds:F0} ms and again after Freeze drained the write gate (every admitted write ended) and Thaw.")
                : new CheckResult(RamResetPlan.CheckNames[4], "FAIL", afterFailure));
            ram = current; Save();
        }
        catch (Exception ex) { primaryFailure = ex; throw; }
        finally
        {
            Exception? cleanupFailure = null;
            if (hung)
                cleanupFailure = new IOException("Teardown skipped: a request or the write gate did not finish; removing the disk would wait for it.");
            else
            {
                try
                {
                    foreach (var writer in writers) writer.Dispose();
                    physical?.Dispose(); physical = null;
                    if (ram is not null)
                    {
                        RamDiskSnapshot owned = ram;
                        var removal = Task.Run(() => provider.Remove(owned));
                        if (!removal.Wait(RamResetPlan.DrainLimit))
                            throw new IOException($"Removal did not finish within {RamResetPlan.DrainLimit.TotalSeconds:F0} s: a request still holds the disk.");
                        await removal;
                    }
                    if (provider.Enumerate().Any(d => d.ResourceId == id)) throw new IOException("The owned RAM disk survived removal.");
                    if (host.GetWriteCacheState().GlobalReservedBytes != budget) throw new IOException("Teardown did not return the exact shared RAM reservation.");
                    if (primaryFailure is null)
                        checks.Add(new(RamResetPlan.CheckNames[5], "PASS", "Removal finished (no request still referenced the disk) and returned the exact shared RAM reservation."));
                }
                catch (Exception ex) { cleanupFailure = ex; }
            }
            Save(cleanupFailure);
            if (cleanupFailure is not null)
                throw new IOException("RAM reset fixture teardown requires recovery; preserve its evidence.",
                    primaryFailure is null ? cleanupFailure : new AggregateException(primaryFailure, cleanupFailure));
        }
        return checks;
    }

    /// <summary>One slot, one synchronous handle and two page-aligned 1 MiB buffers: the last good write and a read-back.</summary>
    private sealed unsafe class Writer : IDisposable
    {
        private readonly SafeFileHandle handle;
        private readonly byte* written, read;
        private readonly int slot;
        private uint generation;
        private Thread? thread;
        public long Writes;
        public volatile string? Failure;
        public Writer(string path, int slot)
        {
            this.slot = slot;
            written = (byte*)NativeMemory.AlignedAlloc(RamResetPlan.SlotBytes, 4096);
            try
            {
                read = (byte*)NativeMemory.AlignedAlloc(RamResetPlan.SlotBytes, 4096);
                try { handle = WindowsDiskStorage.OpenHandle(path, writable: true); }
                catch { NativeMemory.AlignedFree(read); throw; }
            }
            catch { NativeMemory.AlignedFree(written); throw; }
        }
        private Span<byte> Written => new(written, RamResetPlan.SlotBytes);
        private Span<byte> ReadBack => new(read, RamResetPlan.SlotBytes);
        public void WriteProbe(int bytes, int shift, byte value)
        {
            Written[..bytes].Fill(value);
            RandomAccess.Write(handle, Written[..bytes], RamResetPlan.SlotOffset(0) + shift);
        }
        public byte[] ReadProbe()
        {
            var range = ReadBack[..RamResetPlan.OldBytes];
            if (RandomAccess.Read(handle, range, RamResetPlan.SlotOffset(0)) != range.Length)
                throw new IOException("Short read during executing-write reset probe.");
            return range.ToArray();
        }
        public void Start(byte tag, Func<bool> stop)
        {
            thread = new Thread(() => { while (Failure is null && !stop() && Once(tag)) { } }) { IsBackground = true, Name = "ram-reset-" + slot };
            thread.Start();
        }
        public bool Join(TimeSpan limit) => thread is null || thread.Join(limit > TimeSpan.Zero ? limit : TimeSpan.Zero);
        /// <summary>Writes the next generation and reads it back; false (with <see cref="Failure"/>) on any error.</summary>
        public bool Once(byte tag)
        {
            var next = generation + 1;
            RamResetPlan.Fill(Written, tag, slot, next);
            try { RandomAccess.Write(handle, Written, RamResetPlan.SlotOffset(slot)); }
            catch (IOException ex)
            {
                Failure = $"slot {slot}: write of generation {next} failed (Win32 {ex.HResult & 0xFFFF}): {ex.Message}";
                return false;
            }
            generation = next;
            if (Verify() is { } mismatch) { Failure = $"generation {next}: {mismatch}"; return false; }
            Interlocked.Increment(ref Writes);
            return true;
        }
        /// <summary>Null when the slot holds the last good write.</summary>
        public string? Verify()
        {
            if (Failure is not null || generation == 0) return Failure;
            try
            {
                var count = RandomAccess.Read(handle, ReadBack, RamResetPlan.SlotOffset(slot));
                if (count != RamResetPlan.SlotBytes) return $"slot {slot}: read {count} bytes back";
            }
            catch (IOException ex) { return $"slot {slot}: read-back failed (Win32 {ex.HResult & 0xFFFF}): {ex.Message}"; }
            return RamResetPlan.Mismatch(Written, ReadBack) is { } mismatch ? $"slot {slot}: {mismatch}" : null;
        }
        /// <summary>Only after its thread finished: the buffers belong to the thread until then.</summary>
        public void Dispose()
        {
            handle.Dispose();
            NativeMemory.AlignedFree(written);
            NativeMemory.AlignedFree(read);
        }
    }
}
