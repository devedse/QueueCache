using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using QueueCache.Management;
using QueueCache.Operations;

namespace QueueCache.Developer.Verification;

/// <summary>Stabilization R3/R3a with real device power requests (<see cref="DevicePowerPlan"/>). The run creates the
/// Lab power device, so the QueueCache filter attaches to a fresh RAM device of its own, runs a healthy and a failed
/// power-down on it and removes it again. No volume, file system or user data is involved.</summary>
[SupportedOSPlatform("windows")]
internal static class DevicePowerScenario
{
    private const ulong Budget = 64UL << 20;
    // Longer than the device's own 10 s limit for a held write, so a timeout shows in its counters first.
    private static readonly TimeSpan PowerWait = TimeSpan.FromSeconds(15);

    public sealed record Observation(DevicePowerSample Device, WriteCacheState Cache, CachePowerRequests Requests, ulong Barriers);

    public static async Task<IReadOnlyList<CheckResult>> RunAsync(string journal, string reply)
    {
        var registration = DriverRegistration.Inspect().Problems();
        if (registration.Count != 0)
            throw new IOException("device-power needs the supported QueueCache registration: " + string.Join(" ", registration));
        var inf = LabPowerFixture.PackageInf();
        var before = LabPowerFixture.Observe();
        RunStorage.AtomicJson(reply + ".fixture-before.json", before);
        if (!before.Absent)
            await RemoveAsync(reply + ".leftover"); // An interrupted run's device; it holds only this suite's test data.
        RunStorage.AtomicJson(journal, new { Installing = DateTimeOffset.UtcNow, Inf = inf });
        LabPowerFixture.Install(inf);
        RunStorage.AtomicJson(reply + ".fixture-installed.json", LabPowerFixture.Observe());

        IReadOnlyList<CheckResult> checks = [];
        ExceptionDispatchInfo? failure = null;
        var settled = false;
        LabPowerDevice? fixture = null;
        try { fixture = await LabPowerDevice.OpenAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
            settled = true; // Never opened, so no cache was configured on it.
        }
        if (fixture is not null)
            using (fixture)
            using (var cache = CacheDevice.ForLockedHandle(fixture.Data, fixture.Path))
            {
                try { checks = await CyclesAsync(fixture, cache, reply); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                try
                {
                    RunStorage.AtomicJson(reply + ".settled.json", await SettleAsync(fixture, cache));
                    settled = true;
                }
                catch (Exception ex)
                {
                    RunStorage.AtomicJson(reply + ".settle-error.json", new { Error = ex.ToString() });
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                }
            }
        // A device whose cache still holds data or a fault stays for inspection; restoration reports it.
        if (settled)
        {
            try { RunStorage.AtomicJson(reply + ".fixture-removed.json", LabPowerFixture.Remove()); }
            catch (Exception ex)
            {
                RunStorage.AtomicJson(reply + ".remove-error.json", new { Error = ex.ToString() });
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }
        failure?.Throw();
        return checks;
    }

    /// <summary>The run's restoration: removes a device the case left behind if its cache can be settled, then
    /// requires that nothing of the device remains.</summary>
    public static async Task RestoreAsync(string reply)
    {
        var state = LabPowerFixture.Observe();
        if (!state.Absent)
            await RemoveAsync(reply);
        var after = LabPowerFixture.Observe();
        if (!after.Absent)
            throw new IOException("The Lab power device was not removed.");
        RunStorage.AtomicJson(reply, new { Restored = true, Before = state, After = after, At = DateTimeOffset.UtcNow });
    }

    private static async Task RemoveAsync(string evidence)
    {
        if (LabPowerDevice.OpenControl(throwOnMissing: false) is { } control)
        {
            control.Dispose();
            // Started: settle its cache first, so removal does not discard data or meet a fault.
            using var fixture = await LabPowerDevice.OpenAsync(TimeSpan.FromSeconds(5));
            using var cache = CacheDevice.ForLockedHandle(fixture.Data, fixture.Path);
            RunStorage.AtomicJson(evidence + ".settled.json", await SettleAsync(fixture, cache));
        }
        RunStorage.AtomicJson(evidence + ".removed.json", LabPowerFixture.Remove());
    }

    private static async Task<IReadOnlyList<CheckResult>> CyclesAsync(LabPowerDevice fixture, CacheDevice cache, string reply)
    {
        var start = Observe(fixture, cache);
        RunStorage.AtomicJson(reply + ".baseline.json", start);
        var state = start.Cache;
        if (start.Device.PowerState != DevicePowerPlan.D0 || start.Device.Pending != 0 || !start.Device.Disarmed)
            throw new IOException("The new Lab power device is not awake and idle.");
        if (state.Instance == 0 || state.DeviceBytes != DevicePowerPlan.Capacity || state.DistributionBuild ||
            !state.SupportsReadWrite || !state.SupportsDeferredDrain || state.Enabled || state.BudgetBytes != 0 ||
            state.Faulted || state.LastError != 0 || state.Errors != 0 || state.Suspended || state.DirtyBytes != 0 ||
            state.InFlightBytes != 0 || cache.GetStatistics().PagingPathCount != 0)
            throw new IOException("The QueueCache filter on the new Lab power device is not a fresh, released Lab cache.");
        if (start.Requests.Forwarded != 0 || start.Requests.BarrierFailures != 0 || start.Barriers != 0)
            throw new IOException("The new device's QueueCache instance already counted power requests.");

        // Known contents for every block a cycle writes, written while nothing is cached.
        foreach (var block in Blocks)
            fixture.Write(block, new byte[DevicePowerPlan.Block]);
        foreach (var block in Blocks)
            if (fixture.Read(block, (int)DevicePowerPlan.Block).Any(b => b != 0))
                throw new InvalidDataException($"The Lab power device did not read back zeros at {block}.");

        var healthy = await HealthyAsync(fixture, cache, reply + ".healthy");
        var held = await HeldFailureAsync(fixture, cache, reply + ".failed-drain");
        foreach (var block in Blocks)
            if (!fixture.Read(block, (int)DevicePowerPlan.Block).AsSpan().SequenceEqual(DevicePowerPlan.Expected(block)))
                throw new InvalidDataException($"The block at {block} read back from the device does not match.");
        return [healthy, held];
    }

    private static readonly long[] Blocks = [DevicePowerPlan.HealthyBlock, DevicePowerPlan.SparseBlock, DevicePowerPlan.FailedBlock];

    private static async Task<CheckResult> HealthyAsync(LabPowerDevice fixture, CacheDevice cache, string evidence)
    {
        Enable(cache, parallelism: 1);
        var enabled = Observe(fixture, cache);
        fixture.Write(DevicePowerPlan.HealthyBlock, DevicePowerPlan.Expected(DevicePowerPlan.HealthyBlock));
        var before = Observe(fixture, cache);
        RunStorage.AtomicJson(evidence + ".before.json", before);
        if (!before.Cache.Operational || !before.Cache.UnsafeDefer || before.Cache.DirtyBytes != DevicePowerPlan.Block ||
            before.Cache.InFlightBytes != 0 || before.Device.WriteAttempts != enabled.Device.WriteAttempts)
            throw new InvalidDataException("The write was not admitted to RAM without a device write before D3.");

        fixture.Request(DevicePowerPlan.D3);
        await fixture.SettledAsync(PowerWait);
        var down = Observe(fixture, cache);
        RunStorage.AtomicJson(evidence + ".d3.json", down);
        DevicePowerPlan.ValidateHealthyPowerDown(before.Device, down.Device);
        var cached = down.Cache;
        if (cached.Enabled || !cached.Suspended || cached.Faulted || cached.LastError != 0 || cached.DirtyBytes != 0 ||
            cached.InFlightBytes != 0 || cached.Errors != before.Cache.Errors)
            throw new InvalidDataException("A healthy power-down must leave the cache drained, disabled and suspended.");
        ValidateForwarded(before, down, DevicePowerPlan.D3, barrier: true, failed: false);

        fixture.Request(DevicePowerPlan.D0);
        await fixture.SettledAsync(PowerWait);
        var up = Observe(fixture, cache);
        RunStorage.AtomicJson(evidence + ".d0.json", up);
        DevicePowerPlan.ValidateTransition(down.Device, up.Device, DevicePowerPlan.D0);
        if (!up.Cache.Operational || up.Cache.DirtyBytes != 0 || up.Device.WriteAttempts != down.Device.WriteAttempts)
            throw new InvalidDataException("After a complete drain, D0 must enable the cache again.");
        ValidateForwarded(down, up, DevicePowerPlan.D0, barrier: false, failed: false);

        ReleaseCache(cache);
        return new(DevicePowerPlan.Healthy, "PASS",
            $"Admitted 4 KiB in RAM; on D3 the device received the drain write (order {down.Device.LastWrite}), then the flush " +
            $"({down.Device.LastFlush}), then D3 ({down.Device.D3Arrival}). D3 and D0 completed with the device's success status. " +
            "D0 enabled the cache again, and the bytes on the device matched after release.");
    }

    private static async Task<CheckResult> HeldFailureAsync(LabPowerDevice fixture, CacheDevice cache, string evidence)
    {
        Enable(cache, parallelism: DevicePowerPlan.DrainParallelism);
        var enabled = Observe(fixture, cache);
        var sparse = DevicePowerPlan.Expected(DevicePowerPlan.SparseBlock);
        fixture.Write(DevicePowerPlan.SparseBlock, sparse.AsSpan(0, (int)DevicePowerPlan.Sector));
        fixture.Write(DevicePowerPlan.SparseSecondRun, sparse.AsSpan((int)(DevicePowerPlan.SparseSecondRun - DevicePowerPlan.SparseBlock), (int)DevicePowerPlan.Sector));
        fixture.Write(DevicePowerPlan.FailedBlock, DevicePowerPlan.Expected(DevicePowerPlan.FailedBlock));
        var before = Observe(fixture, cache);
        RunStorage.AtomicJson(evidence + ".before.json", before);
        if (!before.Cache.Operational || before.Cache.DirtyBytes != 2 * DevicePowerPlan.Sector + DevicePowerPlan.Block ||
            before.Cache.InFlightBytes != 0 || before.Device.WriteAttempts != enabled.Device.WriteAttempts)
            throw new InvalidDataException("The sparse and full blocks were not admitted to RAM without a device write before D3.");

        fixture.Arm(DevicePowerPlan.SparseBlock, DevicePowerPlan.FailedBlock);
        var armed = fixture.Sample();
        if (armed.HoldOffset != DevicePowerPlan.SparseBlock || armed.FailOffset != DevicePowerPlan.FailedBlock)
            throw new InvalidDataException("The Lab power device did not arm the held and the failing write.");
        fixture.Request(DevicePowerPlan.D3);
        var failed = await fixture.WaitAsync(sample => sample.Pending == 0 ||
            sample.HoldActive == 1 && sample.FailCompleted > armed.Sequence ||
            sample.HoldTimeouts != armed.HoldTimeouts || sample.FailWaitTimeouts != armed.FailWaitTimeouts, PowerWait);
        // Give a power-down that does not wait for the held run time to reach the device.
        if (failed.HoldActive == 1)
            await Task.Delay(DevicePowerPlan.HoldWindow);
        var held = fixture.Sample();
        RunStorage.AtomicJson(evidence + ".held.json", held);
        var released = fixture.Release();
        await fixture.SettledAsync(PowerWait);
        var down = Observe(fixture, cache);
        RunStorage.AtomicJson(evidence + ".d3.json", new { Released = released, Observation = down });
        DevicePowerPlan.ValidateHeldPowerDown(armed, held, down.Device);
        if (!released)
            throw new InvalidDataException("The held run was not released by the run.");
        var cached = down.Cache;
        if (cached.Enabled || !cached.Suspended || !cached.Faulted || cached.LastError != DevicePowerPlan.IoDeviceError ||
            cached.Errors != before.Cache.Errors + 1 || cached.DirtyBytes != DevicePowerPlan.Block || cached.InFlightBytes != 0)
            throw new InvalidDataException($"After the failed drain the cache must be faulted and suspended with the failed block in RAM " +
                $"(error 0x{cached.LastError:X8}, errors {cached.Errors}, dirty {cached.DirtyBytes}, in flight {cached.InFlightBytes}).");
        ValidateForwarded(before, down, DevicePowerPlan.D3, barrier: true, failed: true);

        fixture.Request(DevicePowerPlan.D0);
        await fixture.SettledAsync(PowerWait);
        var up = Observe(fixture, cache);
        RunStorage.AtomicJson(evidence + ".d0.json", up);
        DevicePowerPlan.ValidateTransition(down.Device, up.Device, DevicePowerPlan.D0);
        if (up.Cache.Enabled || up.Cache.Suspended || !up.Cache.Faulted || up.Cache.LastError != cached.LastError ||
            up.Cache.DirtyBytes != DevicePowerPlan.Block || up.Device.WriteAttempts != down.Device.WriteAttempts)
            throw new InvalidDataException("After a failed drain, D0 must leave the cache disabled and faulted with its data in RAM.");
        ValidateForwarded(down, up, DevicePowerPlan.D0, barrier: false, failed: false);

        // R3: the explicit Retry after D0 writes the retained block out and flushes the device.
        cache.Control(WriteCacheAction.Retry);
        var retried = Observe(fixture, cache);
        RunStorage.AtomicJson(evidence + ".retried.json", retried);
        if (retried.Cache.Faulted || retried.Cache.LastError != 0 || retried.Cache.DirtyBytes != 0 || retried.Cache.InFlightBytes != 0 ||
            retried.Device.WriteAttempts != up.Device.WriteAttempts + 1 || retried.Device.FlushAttempts != up.Device.FlushAttempts + 1 ||
            retried.Device.LastFlush <= retried.Device.LastWrite)
            throw new InvalidDataException("Retry did not write the retained block and then flush the device.");
        ReleaseCache(cache);
        var order = down.Device;
        return new(DevicePowerPlan.HeldFailure, "PASS",
            $"The first sparse run was held (order {held.HoldArrival}) while the other drainer's write failed ({held.FailCompleted}); " +
            $"D3 had not reached the device {DevicePowerPlan.HoldWindow.TotalSeconds:0.#} s later. After release ({order.HoldCompleted}) the " +
            $"second run arrived ({order.LastWrite}), then D3 ({order.D3Arrival}) with no write outstanding and no flush. D3 and D0 " +
            "completed with the device's success status; the failed block stayed in RAM, D0 left the cache faulted, and Retry wrote " +
            "it and flushed. The bytes on the device matched after release.");
    }

    private static void ValidateForwarded(Observation before, Observation after, ulong state, bool barrier, bool failed)
    {
        if (after.Requests.Forwarded != before.Requests.Forwarded + 1 || after.Requests.LastState != state ||
            after.Requests.LastStatus != 0 || after.Barriers != before.Barriers + (barrier ? 1UL : 0UL) ||
            after.Requests.BarrierFailures != before.Requests.BarrierFailures + (failed ? 1UL : 0UL))
            throw new InvalidDataException($"QueueCache did not record one forwarded power request to state {state} " +
                $"(forwarded {before.Requests.Forwarded}->{after.Requests.Forwarded}, last state {after.Requests.LastState}, " +
                $"status 0x{after.Requests.LastStatus:X8}, barriers {before.Barriers}->{after.Barriers}, " +
                $"failed barriers {before.Requests.BarrierFailures}->{after.Requests.BarrierFailures}).");
    }

    /// <summary>A Fast cache with deferred drain, as ConfigurationManager applies it: written only by a barrier.</summary>
    private static void Enable(CacheDevice cache, int parallelism)
    {
        cache.Control(WriteCacheAction.FlushPolicy, value: 1);
        cache.SetOptions(new CacheOptions(Drain: DrainAlgorithm.Deferred, MaxDirtyAgeMs: 3600000, Parallelism: parallelism));
        cache.Control(WriteCacheAction.Configure, budgetBytes: Budget);
        cache.Control(WriteCacheAction.Enable);
        var watch = Stopwatch.StartNew();
        while (!cache.GetWriteCacheState().Operational)
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(10))
                throw new IOException("The Lab power device's cache did not become active.");
            Thread.Sleep(20);
        }
    }

    private static void ReleaseCache(CacheDevice cache)
    {
        cache.Control(WriteCacheAction.Disable);
        cache.Control(WriteCacheAction.Release);
        var state = cache.GetWriteCacheState();
        if (state.Enabled || state.BudgetBytes != 0 || state.DirtyBytes != 0 || state.InFlightBytes != 0 || state.Faulted)
            throw new IOException("The Lab power device's cache was not released clean.");
    }

    /// <summary>Back to an idle, awake device with a released cache. A fault the device injected is retried: its data
    /// is this suite's own. Anything that does not settle stays for inspection.</summary>
    private static async Task<Observation> SettleAsync(LabPowerDevice fixture, CacheDevice cache)
    {
        var sample = fixture.Sample();
        if (sample.HoldActive == 1)
            fixture.Release();
        // A failing write still waiting for its hold completes by itself within the device's limit.
        sample = await fixture.WaitAsync(s => s.Pending == 0 && s.HoldActive == 0 && s.FailCompleted >= s.FailArrival, PowerWait);
        if (sample.Pending != 0 || sample.HoldActive != 0 || sample.FailCompleted < sample.FailArrival)
            throw new IOException("A power request or a write is still outstanding on the Lab power device.");
        fixture.Arm(-1, -1);
        if (sample.PowerState != DevicePowerPlan.D0)
        {
            fixture.Request(DevicePowerPlan.D0);
            sample = await fixture.SettledAsync(PowerWait);
            if (sample.PowerState != DevicePowerPlan.D0)
                throw new IOException("The Lab power device did not return to D0.");
        }
        var state = cache.GetWriteCacheState();
        if (state.Faulted || state.LastError != 0)
            cache.Control(WriteCacheAction.Retry);
        if (cache.GetWriteCacheState().BudgetBytes != 0)
            ReleaseCache(cache);
        var settled = Observe(fixture, cache);
        if (settled.Cache.Enabled || settled.Cache.BudgetBytes != 0 || settled.Cache.DirtyBytes != 0 || settled.Cache.Faulted ||
            settled.Cache.Suspended || settled.Device.Pending != 0 || settled.Device.HoldActive != 0)
            throw new IOException("The Lab power device did not settle; it stays installed for inspection.");
        return settled;
    }

    private static Observation Observe(LabPowerDevice fixture, CacheDevice cache)
    {
        var state = cache.GetWriteCacheState();
        var diagnostics = cache.GetDiagnostics();
        return new(fixture.Sample(), state, diagnostics.PowerRequests ??
            throw new InvalidDataException("The loaded QueueCache filter does not report device power requests (V33)."),
            diagnostics.PowerBarriers);
    }
}
