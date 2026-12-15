using System.Text.Json;
using System.Xml.Linq;
using QueueCache.Management;
using QueueCache.Operations;

namespace QueueCache.Developer.Verification;

public sealed partial class VerificationRunner
{
    private async Task<DiskSpdScore> DiskTargets(string id, IReadOnlyList<string> files, string[] arguments, CancellationToken token,
        ProcessScheduling? scheduling = null)
    {
        var result = await RunProcess(id, options.DiskSpd!, [.. arguments, "-Rxml", "-L", "-S", .. files],
            TimeSpan.FromSeconds(int.Parse(arguments.Single(a => a.StartsWith("-d", StringComparison.Ordinal))[2..],
                System.Globalization.CultureInfo.InvariantCulture) + 120), token, scheduling);
        if (result.ExitCode != 0)
            throw new IOException($"DiskSpd XML-mode exit {result.ExitCode}: {ErrorDetail(result.Error)}.");
        if (scheduling is not null && !string.IsNullOrWhiteSpace(result.Error))
            throw new IOException("Unexpected priority comparison DiskSpd stderr; inspect raw output.");
        if (scheduling is not null)
        {
            var xml = DiskSpdParser.ParseXml(result.Output);
            var priorities = xml.Descendants("Profile").Descendants("IOPriority").Select(p => p.Value).ToArray();
            var requested = arguments.Single(a => a.StartsWith("-I", StringComparison.Ordinal))[2..];
            if (priorities.Length != files.Count || priorities.Any(p => p != requested) ||
                xml.Descendants("Profile").Descendants("Warmup").SingleOrDefault()?.Value != "3")
                throw new InvalidDataException("Priority profile did not report the requested I/O hint and warmup.");
        }
        if (options.Suite == "priority-affinity" && scheduling is not null)
            CachePriorityProfile.Validate(result.Output, arguments, files.Count);
        var score = DiskSpdParser.Parse(result.Output);
        storage.Write(id + ".score.json", score);
        return score;
    }

    private async Task WarmExercise(string id, IReadOnlyList<string> targets, int perFileMiB, CancellationToken token)
    {
        var fileBytes = checked((ulong)perFileMiB * (ulong)targets.Count << 20);
        // Scan-resistant insertion can retain a previous working set. Repeated reads
        // may promote this one naturally; never clear the sustained cache to force it.
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var prefix = $"{id}-warm{attempt}";
            // One exact pass: a timed window missed part of a 2 GiB file read from disk (plan 103, 4 GiB map cost).
            var first = await ReadPass(prefix + "-fill", targets, token);
            WarmResidentEvidence.ValidateFirstPass(first.Bytes, fileBytes);
            var before = await LayoutSnapshot(prefix + "-before.json", token);
            var warm = await DiskTargets(prefix + "-proof", targets, ["-b1M", "-o8", "-t1", "-w0", $"-f{perFileMiB}M", "-d3", "-W0"], token);
            var after = await LayoutSnapshot(prefix + "-after.json", token);
            try
            {
                WarmResidentEvidence.Validate(before.State, after.State, warm.Bytes, fileBytes);
                storage.Write(id + "-warm-summary.json", new { Attempts = attempt, FileBytes = fileBytes, Proven = true });
                return;
            }
            catch (InvalidDataException) when (attempt < 5 &&
                before.State.Operational && after.State.Operational && before.State.Instance != 0 &&
                before.State.Instance == after.State.Instance && before.State.Generation == after.State.Generation &&
                after.State.ReadMissBytes > before.State.ReadMissBytes &&
                before.State.Errors == after.State.Errors && after.State.LastError == 0)
            {
                // Preserve every failed residency proof; identity/error failures are never retried.
            }
        }
    }

    private async Task ExerciseMap(string id, CancellationToken token, CacheExerciseCase? scenario = null,
        WriteCacheState? allocation = null)
    {
        var path = await Worker(Job("layout-map") with
        {
            Reply = storage.PathFor(id + "-map.json"), Value = (ulong)(scenario?.FillRunBlocks ?? 0)
        }, token);
        if (scenario?.CopyFlags is not { } flags) return;
        var evidence = JsonSerializer.Deserialize<CachePlacement.MapEvidence>(await File.ReadAllTextAsync(path, token))
            ?? throw new InvalidDataException("Missing placement map.");
        CachePlacement.ValidateMap(evidence.Map, evidence.Instance,
            allocation ?? throw new InvalidDataException("Missing placement allocation."), scenario.FillRunBlocks, flags);
    }

    private async Task<DiskSpdScore?> MeasureExercise(CacheExerciseCase scenario, CancellationToken token)
    {
        var sustained = options.Suite == "cache-sustained";
        await Control(WriteCacheAction.LabDelay, token);
        if (!sustained || scenario.Repeat == 1)
        {
            await Control(WriteCacheAction.Flush, token);
            await Worker(Job("configure") with
            {
                Configuration = new CacheConfiguration(options.BudgetMiB, CachePreset.Fast, true)
                {
                    // Sustained use runs the product default drain (Eager since plan 164, Idle before).
                    Options = new CacheOptions(Drain: scenario.BackgroundDrain ? sustained ? new CacheOptions().Drain : DrainAlgorithm.Eager : DrainAlgorithm.Deferred,
                        HighPercent: scenario.BackgroundDrain ? 80 : 100, MaxDirtyAgeMs: scenario.BackgroundDrain ? 5000 : 3600000)
                }
            }, token, 300);
            if (options.Suite != CachePlacement.Suite)
            {
                await Control(WriteCacheAction.Flush, token);
                await Control(WriteCacheAction.DropClean, token);
            }
        }
        await Control(WriteCacheAction.PerformanceTiming, token, 0);
        if (scenario.CallerBackoff >= 0)
            await Control(WriteCacheAction.LabCallerBackoff, token, (ulong)scenario.CallerBackoff);
        var targets = CacheExercisePlan.Targets(options.BudgetMiB, scenario.Streams)
            .Select(file => Path.Combine(workDirectory, file.Name)).ToArray();
        var perFileMiB = options.BudgetMiB / 2 / scenario.Streams;
        if (!sustained && targets.Any(file => new FileInfo(file).Length != ((long)perFileMiB << 20)))
            throw new InvalidDataException("Stream file size differs from its complete fitting working set.");
        if (options.Suite == "cache-map-cost")
        {
            // Establish the hot reference before a cold scan fills the spare cache.
            // Otherwise this tests scan-resistant admission, not map polling cost.
            await WarmExercise(scenario.Id + "-pre-fill", targets, perFileMiB, token);
            await Disk(scenario.Id + "-fill", Path.Combine(workDirectory, "writer.dat"),
                ["-b1M", "-o8", "-t1", "-w0", $"-d{Math.Max(10, options.BudgetMiB / 128)}", "-W0"], token);
        }
        CacheLayoutSnapshot? filled = null;
        if (options.Suite == CachePlacement.Suite)
        {
            var flags = scenario.CopyFlags ?? throw new InvalidDataException("Missing planned placement flags.");
            await Control(WriteCacheAction.LabCopyFlags, token, flags);
            // Same-budget configuration can keep the allocation. Start both
            // arms at the same empty bitmap boundary, even across a reversed pair.
            await Worker(Job("placement-reset"), token, options.PreparationFlushSeconds);
            var path = await Worker(Job("placement-fill") with
            {
                WorkDirectory = workDirectory, Value = (ulong)scenario.FillRunBlocks, PlacementFlags = flags,
                Reply = storage.PathFor(scenario.Id + "-fill.json")
            }, token);
            var fill = JsonSerializer.Deserialize<CachePlacement.FillEvidence>(await File.ReadAllTextAsync(path, token))
                ?? throw new InvalidDataException("Missing placement fill.");
            filled = fill.AfterReadback;
            if (filled.State.Instance != original!.State.Instance || fill.RunBlocks != scenario.FillRunBlocks ||
                fill.Writes != CachePlacement.FileBytes / CachePlacement.BlockBytes ||
                fill.VerifiedBytes != CachePlacement.FileBytes || fill.WriteLoopSeconds <= 0)
                throw new InvalidDataException("Placement fill changed identity or did not cover the planned file.");
        }
        else if (options.Suite == CacheLocality.Suite)
        {
            await Worker(Job("locality-fill") with
            {
                WorkDirectory = workDirectory, Value = (ulong)scenario.FillRunBlocks,
                Reply = storage.PathFor(scenario.Id + "-fill.json")
            }, token);
        }
        else if (!sustained)
            await WarmExercise(scenario.Id, targets, perFileMiB, token);
        var primeWrite = CacheExercisePlan.WritePrimeArguments(scenario, options.BudgetMiB);
        if (primeWrite.Length != 0)
        {
            // Open/close and first-write metadata belong to preparation. The scored
            // window still requires zero lower reads, writes, flushes and drains.
            var primed = await DiskTargets(scenario.Id + "-prime-write", targets, primeWrite, token);
            WarmResidentEvidence.ValidateFirstPass(primed.Bytes, (ulong)perFileMiB * (ulong)targets.Length << 20);
        }
        if (sustained && scenario.Repeat == 1)
            await ResidentReread(scenario.Id + "-fresh", token);
        await WaitForQuiet(scenario.Id + "-start", token);
        await ExerciseMap(scenario.Id + "-before", token, scenario, filled?.State);
        var before = await LayoutSnapshot(scenario.Id + "-before.json", token);
        if (scenario.CopyFlags is { } planned)
            CachePlacement.ValidateBoundary(filled!.State, before.State, before.Diagnostics.CopyFlags, planned);
        var stop = storage.PathFor(scenario.Id + ".stop");
        var ready = storage.PathFor(scenario.Id + ".ready.json");
        using var children = CancellationTokenSource.CreateLinkedTokenSource(token);
        var telemetry = Worker(Job("telemetry") with
        {
            Reply = storage.PathFor(scenario.Id + "-telemetry.jsonl"), StopFile = stop, ReadyFile = ready,
            Seconds = scenario.Seconds + 180
        }, children.Token, scenario.Seconds + 190);
        Task<string>? polling = null, oracle = null;
        Task<DiskSpdScore>? workload = null;
        try
        {
            await TelemetryCoverage.WaitReadyAsync(ready, telemetry, TimeSpan.FromSeconds(45), token);
            var pollReady = storage.PathFor(scenario.Id + "-poll.ready.json");
            if (scenario.MapIntervalMs > 0)
                polling = Worker(Job("map-poll") with
                {
                    Reply = storage.PathFor(scenario.Id + "-poll.jsonl"), StopFile = stop, ReadyFile = pollReady,
                    Value = (ulong)scenario.MapIntervalMs, Seconds = scenario.Seconds + 120
                }, children.Token, scenario.Seconds + 130);
            if (polling is not null)
                await TelemetryCoverage.WaitReadyAsync(pollReady, polling, TimeSpan.FromSeconds(45), token);
            var startClock = TelemetryClock.Capture();
            var start = DateTimeOffset.UtcNow;
            if (sustained)
                oracle = Worker(Job("concurrent-oracle") with
                {
                    Reply = storage.PathFor(scenario.Id + "-oracle.json"), WorkDirectory = workDirectory,
                    Seconds = scenario.Seconds, Value = (ulong)scenario.Repeat
                }, children.Token, scenario.Seconds + 120);
            var arguments = new List<string> { scenario.Workload is "mixed" ? "-b64K" : scenario.Workload == "random-read" ? "-b4K" : "-b1M",
                $"-o{scenario.QueueDepth}", "-t1", scenario.Workload == "write" ? "-w100" : scenario.Workload == "mixed" ? "-w30" : "-w0",
                "-Z1M", $"-d{scenario.Seconds}", "-W0" };
            if (!sustained) arguments.Add($"-f{perFileMiB}M");
            if (scenario.Workload is "mixed" or "random-read") arguments.Add(scenario.Workload == "mixed" ? "-r64K" : "-r4K");
            if (options.Suite == CachePlacement.Suite) arguments.Add($"-z{CachePlacement.Seed}");
            if (scenario.DisableAffinity) arguments.Add("-n");
            ProcessScheduling? scheduling = null;
            if (scenario.Priority is { } priority)
            {
                arguments.Remove("-W0"); arguments.Add("-W3");
                arguments.Add(priority == ReadPriority.IoLow ? "-I2" : "-I3");
                scheduling = new(priority == ReadPriority.CpuBelowNormal ? System.Diagnostics.ProcessPriorityClass.BelowNormal
                    : System.Diagnostics.ProcessPriorityClass.Normal, priority == ReadPriority.MemoryLow ? 2u : 5u);
            }
            workload = DiskTargets(scenario.Id + "-workload", sustained ? [Path.Combine(workDirectory, "writer.dat")] : targets,
                arguments.ToArray(), children.Token, scheduling);
            var score = await CacheExerciseTasks.CompleteWorkload(workload, oracle);
            var end = DateTimeOffset.UtcNow;
            var endClock = TelemetryClock.Capture();
            storage.Write(scenario.Id + "-interval.json", new { Start = start, End = end,
                StartClock = startClock, EndClock = endClock, MaximumSampleGapSeconds = 2 });
            File.WriteAllText(stop, "stop");
            await telemetry;
            if (polling is not null)
            {
                await polling;
                var polls = File.ReadAllLines(storage.PathFor(scenario.Id + "-poll.jsonl"))
                    .Select(line => JsonSerializer.Deserialize<ExercisePoll>(line) ?? throw new InvalidDataException("Missing map poll.")).ToArray();
                TelemetryCoverage.Validate(polls.Select(p => p.Clock).ToArray(), startClock, endClock,
                    scenario.MapIntervalMs / 1000.0 + 2);
                if (polls.Any(p => p.Generation != before.State.Generation || p.Instance != before.State.Instance || p.Chunks != p.TotalChunks ||
                                  p.Errors != before.State.Errors || p.LastError != 0))
                    throw new InvalidDataException("Map polling did not cover the workload with a stable, complete cache allocation.");
            }
            var samples = File.ReadAllLines(storage.PathFor(scenario.Id + "-telemetry.jsonl"))
                .Select(line => JsonSerializer.Deserialize<ExerciseSample>(line) ?? throw new InvalidDataException("Missing telemetry sample.")).ToArray();
            TelemetryCoverage.Validate(samples.Select(s => s.Clock).ToArray(), startClock, endClock);
            if (samples.Any(s => s.State.Instance != before.State.Instance || s.State.Generation != before.State.Generation ||
                                 s.State.Errors != before.State.Errors || s.State.LastError != 0))
                throw new IOException("Cache identity or error state changed during the exercise.");
            var after = await LayoutSnapshot(scenario.Id + "-after.json", token);
            CacheExerciseEvidence.Validate(before, after, score.Bytes, scenario.Workload, scenario.BackgroundDrain);
            if (scenario.CopyFlags is { } expected)
            {
                var blockBytes = scenario.Workload == "random-read" ? 4096 : 1 << 20;
                if (score.Operations <= 0 || score.Bytes != checked(score.Operations * blockBytes))
                    throw new InvalidDataException("Placement score has no completions or an unexpected transfer size.");
                CachePlacement.ValidateBoundary(before.State, after.State, after.Diagnostics.CopyFlags, expected);
                if (samples.Any(sample => sample.Diagnostics?.CopyFlags != expected))
                    throw new InvalidDataException("Missing or unexpected placement flags during scoring.");
            }
            if (scenario.CallerBackoff >= 0)
                storage.Write(scenario.Id + "-routing.json",
                    CacheExerciseEvidence.CallerRouting(before, after, score.Bytes, scenario.CallerBackoff));
            await ExerciseMap(scenario.Id + "-after", token, scenario, after.State);
            if (sustained)
            {
                // A real period of low usage precedes any explicit flush. Preserve both boundaries.
                await Task.Delay(TimeSpan.FromSeconds(20), token);
                await LayoutSnapshot(scenario.Id + "-idle.json", token);
                await ChurnedReread(scenario.Id + "-reread", token);
                if (scenario.Repeat == 6)
                {
                    await Control(WriteCacheAction.Disable, token);
                    for (var round = 1; round <= 6; round++)
                        await Worker(Job("verify-concurrent-oracle") with
                        {
                            WorkDirectory = workDirectory, OraclePath = storage.PathFor(CacheExercisePlan.Cases(options)[round - 1].Id + "-oracle.json")
                        }, token);
                }
            }
            if (scenario.CallerBackoff >= 0)
            {
                // Independent deterministic files exercise concurrent ownership after scoring,
                // then must survive an explicit drain and disabled-cache reread. They do not
                // perturb the routing score or claim to validate DiskSpd's random write buffer.
                var oraclePath = storage.PathFor(scenario.Id + "-oracle.json");
                await Worker(Job("concurrent-oracle") with
                {
                    Reply = oraclePath, WorkDirectory = workDirectory, Seconds = 5,
                    Value = ulong.Parse(scenario.Id.AsSpan(0, 4), System.Globalization.CultureInfo.InvariantCulture)
                }, token, 125);
                await Control(WriteCacheAction.Disable, token);
                await Worker(Job("verify-concurrent-oracle") with
                {
                    Reply = storage.PathFor(scenario.Id + "-oracle-persisted.json"),
                    WorkDirectory = workDirectory, OraclePath = oraclePath
                }, token);
            }
            return score;
        }
        finally
        {
            File.WriteAllText(stop, "stop");
            children.Cancel();
            foreach (var child in new Task?[] { telemetry, polling, oracle, workload })
                if (child is not null)
                    try { await child; } catch (Exception) { /* Retain the original failure. */ }
        }
    }

    private async Task ResidentReread(string id, CancellationToken token)
    {
        var files = new[] { Path.Combine(workDirectory, "resident.dat") };
        await WarmExercise(id, files, options.BudgetMiB / 2, token);
        // Warm-up handles have closed. Submit their deferred filesystem metadata
        // before flushing the cache; a quiet cache alone cannot flush NTFS buffers.
        await Worker(Job("flush-volume"), token, 180);
        await WaitForQuiet(id, token, CacheExercisePlan.FreshReadQuietSeconds);
        await ExerciseMap(id, token);
        foreach (var depth in new[] { 1, 8 })
        {
            var (before, after, score) = await RecordedReread($"{id}-q{depth}", files, depth, token);
            CacheExerciseEvidence.Validate(before, after, score.Bytes, "read", false);
        }
    }

    private async Task ChurnedReread(string id, CancellationToken token)
    {
        // The preceding idle snapshot was taken before this explicit flush. Do not
        // warm/clear/reallocate: how quickly the real cache recovers is the measurement.
        await WaitForQuiet(id, token);
        foreach (var depth in new[] { 1, 8 })
        {
            var prefix = $"{id}-q{depth}";
            var (before, after, score) = await RecordedReread(prefix, [Path.Combine(workDirectory, "resident.dat")], depth, token);
            CacheExerciseEvidence.ValidateChurnedRead(before, after, score.Bytes);
            storage.Write(prefix + "-recovery.json", new
            {
                Measurement = "Churned reread; disk misses allowed, not a RAM-only score",
                HitBytes = after.State.ReadHitBytes - before.State.ReadHitBytes,
                MissBytes = after.State.ReadMissBytes - before.State.ReadMissBytes,
                score.Bytes, score.Seconds
            });
        }
        await ExerciseMap(id, token);
    }

    private async Task<(CacheLayoutSnapshot Before, CacheLayoutSnapshot After, DiskSpdScore Score)> RecordedReread(
        string id, IReadOnlyList<string> files, int depth, CancellationToken token)
    {
        var before = await LayoutSnapshot(id + "-before.json", token);
        var stop = storage.PathFor(id + ".stop");
        var ready = storage.PathFor(id + ".ready.json");
        using var child = CancellationTokenSource.CreateLinkedTokenSource(token);
        var telemetry = Worker(Job("telemetry") with
        {
            Reply = storage.PathFor(id + "-telemetry.jsonl"), StopFile = stop, ReadyFile = ready, Seconds = 190
        }, child.Token, 200);
        try
        {
            await TelemetryCoverage.WaitReadyAsync(ready, telemetry, TimeSpan.FromSeconds(45), token);
            var startClock = TelemetryClock.Capture();
            var start = DateTimeOffset.UtcNow;
            var score = await DiskTargets(id, files,
                ["-b1M", $"-o{depth}", "-t1", "-w0", $"-f{options.BudgetMiB / 2}M", "-d10", "-W0"], child.Token);
            var end = DateTimeOffset.UtcNow;
            var endClock = TelemetryClock.Capture();
            storage.Write(id + "-interval.json", new { Start = start, End = end,
                StartClock = startClock, EndClock = endClock, MaximumSampleGapSeconds = 2 });
            File.WriteAllText(stop, "stop");
            await telemetry;
            var samples = File.ReadAllLines(storage.PathFor(id + "-telemetry.jsonl"))
                .Select(line => JsonSerializer.Deserialize<ExerciseSample>(line) ?? throw new InvalidDataException("Missing reread telemetry.")).ToArray();
            TelemetryCoverage.Validate(samples.Select(s => s.Clock).ToArray(), startClock, endClock);
            if (samples.Any(s => s.State.Instance != before.State.Instance || s.State.Generation != before.State.Generation ||
                                 !s.State.Operational || s.State.Errors != before.State.Errors || s.State.LastError != 0))
                throw new IOException("Cache identity, lifecycle or error state changed during the reread.");
            return (before, await LayoutSnapshot(id + "-after.json", token), score);
        }
        finally
        {
            File.WriteAllText(stop, "stop");
            child.Cancel();
            try { await telemetry; } catch (Exception) { /* Keep the primary failure. */ }
        }
    }

    private sealed record ExercisePoll(DateTimeOffset Utc, ulong Generation, ulong Instance, int Chunks, int TotalChunks,
        ulong Errors, int LastError, TelemetryClock? Clock);

    private sealed record ExerciseSample(DateTimeOffset Utc, WriteCacheState State, TelemetryClock? Clock,
        ExerciseDiagnostics? Diagnostics);
    private sealed record ExerciseDiagnostics(ulong? CopyFlags);
}
