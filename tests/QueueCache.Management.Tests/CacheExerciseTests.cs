using System.Text.Json;
using QueueCache.Developer.Verification;
using QueueCache.Management;
using QueueCache.Operations;

internal static class CacheExerciseTests
{
    public static void Run()
    {
        void Check(bool value, string name) { if (!value) throw new Exception(name); }
        void Reject(Action action)
        {
            try { action(); } catch (Exception e) when (e is ArgumentException or InvalidDataException) { return; }
            throw new Exception("Expected exercise rejection.");
        }
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mismatch = new IOException("fixture byte mismatch");
        var stopped = CacheExerciseTasks.CompleteWorkload(pending.Task, Task.FromException(mismatch));
        Check(stopped.IsFaulted && !pending.Task.IsCompleted, "A failed oracle is reported before the workload completes.");
        try { stopped.GetAwaiter().GetResult(); } catch (IOException error) { Check(ReferenceEquals(error, mismatch), "Oracle failure retains its original error."); }
        var finishing = CacheExerciseTasks.CompleteWorkload(pending.Task, Task.CompletedTask);
        Check(!finishing.IsCompleted, "An early successful oracle still waits for the workload.");
        pending.SetResult(7);
        Check(finishing.GetAwaiter().GetResult() == 7, "Successful score and oracle both complete before recording.");
        ConcurrentSectorOracle.ValidateTarget("ntfs", 512, 8);
        foreach (var (fileSystem, sector, cluster) in new[] { ("NTFS", 4096u, 1u), ("NTFS", 512u, 4u), ("FAT32", 512u, 8u) })
        {
            try { ConcurrentSectorOracle.ValidateTarget(fileSystem, sector, cluster); }
            catch (NotSupportedException) { continue; }
            throw new Exception("Sector oracle accepted an unsupported or unaligned shared-block target.");
        }
        var options = new VerificationOptions("Q:", "cache-concurrency", DiskSpd: Environment.ProcessPath, BudgetMiB: 2048);
        VerificationPlan.Validate(options);
        var locality = options with { Suite = CacheLocality.Suite, BudgetMiB = 512, DurationSeconds = 5 };
        VerificationPlan.Validate(locality);
        var placements = CacheExercisePlan.Cases(locality);
        Check(placements.Count == 12 && placements.Select(c => c.Id).Distinct().Count() == 12 &&
              placements.All(c => c.Id.StartsWith("locality-v226-") && c.QueueDepth == 8 && c.Streams == 1 &&
                  c.Seconds == 5 && !c.BackgroundDrain), "Locality scores use identical single-file Q8 windows.");
        foreach (var work in new[] { "read", "write" })
            Check(placements.Where(c => c.Workload == work).Select(c => c.FillRunBlocks).SequenceEqual([64, 6, 6, 64, 64, 6]),
                "Locality pairs reverse within each workload.");
        Reject(() => VerificationPlan.Validate(locality with { BudgetMiB = 1024 }));
        Reject(() => VerificationPlan.Validate(locality with { Repeats = 4 }));
        Reject(() => VerificationPlan.Validate(locality with { CaseFilter = "run6" }));
        Reject(() => CacheLocality.BlockOrder(0));
        foreach (var run in new[] { 64, 6 })
        {
            var order = CacheLocality.BlockOrder(run);
            Check(order.Order().SequenceEqual(Enumerable.Range(0, 256)), "Locality seed writes every block once.");
            var links = order.Chunk(64).Select(chunk => (byte)chunk.Zip(chunk.Skip(1)).Count(pair => pair.Second == pair.First + 1)).ToArray();
            Check(links.SequenceEqual(run == 64 ? new byte[] { 63, 63, 63, 63 } : [53, 52, 53, 52]),
                "Aligned locality fills yield the expected adjacent disk links per chunk.");
            var map = new CacheLayoutMap(262144, 7, 1024, Enumerable.Repeat((byte)64, 1024).ToArray(),
                new byte[1024], new byte[1024], Enumerable.Repeat(links, 256).SelectMany(a => a).ToArray());
            CacheLocality.ValidateMap(map, 7, run);
            Reject(() => CacheLocality.ValidateMap(map, 8, run));
            Reject(() => CacheLocality.ValidateMap(map with { TotalChunks = 1025 }, 7, run));
            Reject(() => CacheLocality.ValidateMap(map with { Used = new byte[1024] }, 7, run));
            Reject(() => CacheLocality.ValidateMap(map, 7, run == 6 ? 64 : 6));
        }
#pragma warning disable CA1416 // Pure plan, address and comparison contracts in the Windows-targeted assembly.
        var paired = locality with { Suite = CachePlacement.Suite };
        VerificationPlan.Validate(paired);
        var windows = CacheExercisePlan.Cases(paired);
        Check(windows.Count == 24 && windows.Select(c => c.Id).Distinct().Count() == 24 &&
              windows.All(c => c.Id.StartsWith("placement-v227-") && c.QueueDepth == 8 && c.Streams == 1 &&
                  c.Seconds == 5 && !c.BackgroundDrain), "Placement is a short, fixed, opt-in comparison.");
        var shapes = windows.GroupBy(c => (c.Workload, c.FillRunBlocks)).ToArray();
        Check(shapes.Select(g => g.Key).SequenceEqual([("read", 6), ("write", 6), ("read", 64), ("random-read", 0)]) &&
              shapes.All(g => g.Select(c => c.CopyFlags).SequenceEqual([15UL, 31UL, 31UL, 15UL, 15UL, 31UL])),
            "All four placement pairs alternate modes and preserve identical inputs.");
        Reject(() => VerificationPlan.Validate(paired with { BudgetMiB = 1024 }));
        Reject(() => VerificationPlan.Validate(paired with { Repeats = 2 }));
        Reject(() => VerificationPlan.Validate(paired with { DurationSeconds = 4 }));
        Reject(() => VerificationPlan.Validate(paired with { CaseFilter = "run6" }));
        Reject(() => VerificationPlan.Validate(paired with { DiskSpd = null }));
        var byteChecks = paired with { Suite = CachePlacement.CheckSuite, DiskSpd = null, Repeats = 1 };
        VerificationPlan.Validate(byteChecks);
        Check(VerificationPlan.Integrity(byteChecks).Select(test => test.Operation)
                .SequenceEqual(["concurrent-sectors", "partial-read-accounting"]) &&
            CacheExercisePlan.Cases(byteChecks).Count == 0 && VerificationPlan.Integrity(paired).Count == 0,
            "Placement byte tests run separately from the timing-off comparison.");
        Reject(() => VerificationPlan.Validate(byteChecks with { Repeats = 3 }));
        Reject(() => VerificationPlan.Validate(byteChecks with { DiskSpd = Environment.ProcessPath }));
        foreach (var run in new[] { 0, 6, 64 })
        {
            var offsets = CachePlacement.FillOffsets(run);
            Check(offsets.SequenceEqual(CachePlacement.FillOffsets(run)) &&
                offsets.Order().SequenceEqual(Enumerable.Range(0, 65536).Select(i => i * 4096)),
                "Each fill issues the same deterministic permutation of every file block once.");
            var links = offsets.Chunk(64).Sum(chunk => chunk.Zip(chunk.Skip(1)).Count(pair => pair.Second == pair.First + 4096));
            Check(run == 64 ? links == 63 * 1024 : run == 6 ? links == 210 * 256 : links < 100,
                "Sequential, interleaved and shuffled inputs have distinct adjacency.");
        }
        Reject(() => CachePlacement.FillOffsets(2));
        var pairedSamples = windows.Select(c => new CachePlacementReport.Sample(c.Id, c.CopyFlags == 15 ? 100 : 107,
            c.FillRunBlocks == 0 && c.CopyFlags == 31 ? 104 : 100)).ToArray();
        var comparisons = CachePlacementReport.Compare(pairedSamples);
        Check(comparisons.Count == 8 && comparisons.Count(c => c.Outcome == "TARGET_MET") == 1 &&
              comparisons.Single(c => c.Outcome == "INVESTIGATE") is { RunBlocks: 0, Metric: "Fill ms" } &&
              comparisons.All(c => c.PairedChangesPercent.Length == 3), "A target win cannot hide a slower random fill.");
        Reject(() => CachePlacementReport.Compare(pairedSamples[..^1]));
        Reject(() => CachePlacementReport.Compare([pairedSamples[1], .. pairedSamples[1..]]));
        Reject(() => CachePlacementReport.Compare([pairedSamples[0] with { FillMilliseconds = 0 }, .. pairedSamples[1..]]));
        pairedSamples[0] = pairedSamples[0] with { MiBPerSecond = 108 };
        Check(CachePlacementReport.Compare(pairedSamples).Any(c => c.Outcome == "TARGET_NOT_MET"),
            "Overlapping ranges and a reversed pair block a placement win despite the higher median.");
#pragma warning restore CA1416
        var concurrency = CacheExercisePlan.Cases(options);
        foreach (var streams in new[] { 1, 2, 4 })
        {
            var targets = CacheExercisePlan.Targets(2048, streams);
            Check(targets.Count == streams && targets.Sum(file => file.MiB) == 1024 &&
                  targets.All(file => file.MiB == 1024 / streams), "Complete stream files fit the fixed half-budget working set.");
        }
        Check(CacheExercisePlan.AllTargets(2048).Select(file => file.Name).Distinct().Count() == 7,
            "Each stream shape owns distinct complete files; no unaccessed tails require disk reads.");
        Reject(() => CacheExercisePlan.Targets(2048, 3));
        Reject(() => CacheExercisePlan.Targets(257, 4));
        Reject(() => VerificationPlan.Validate(options with { BudgetMiB = 257 }));
        Check(VerificationPlan.Integrity(options).Single().Operation == "concurrent-sectors", "Concurrency verifies neighboring-sector bytes before performance.");
        Check(concurrency.Count == 36 && concurrency.Select(c => c.Id).Distinct().Count() == 36, "Concurrent plan has unique complete repetitions.");
        Check(concurrency.Where(c => c.QueueDepth != 1 || c.Streams != 1).All(c => c.Streams * c.QueueDepth == 8), "Concurrent shapes keep total queue depth at eight.");
        Check(concurrency.Where(c => c.Workload == "read").All(c => !c.BackgroundDrain), "Read controls never enable background drain.");
        Check(concurrency[0].Streams == 1 && concurrency[12].Streams == 4, "Concurrent repetitions reverse shape order.");
        foreach (var scenario in concurrency)
        {
            var prime = CacheExercisePlan.WritePrimeArguments(scenario, 2048);
            Check((prime.Length != 0) == (scenario.Workload == "write" && !scenario.BackgroundDrain),
                "Only RAM-only write windows prime writable-file metadata before the strict boundary.");
            if (prime.Length != 0)
                Check(prime.Contains("-w100") && prime.Contains("-b1M") && prime.Contains("-o1") &&
                    prime.Contains("-W0") && prime.Contains("-d3") && prime.Contains($"-f{1024 / scenario.Streams}M"),
                    "Write priming covers the same complete owned targets without a hidden warmup.");
        }
        VerificationPlan.Validate(options with { Suite = "cache-map-cost" });
        Check(CacheExercisePlan.Cases(options with { Suite = "cache-map-cost" }).Select(c => c.MapIntervalMs).SequenceEqual([0, 2000, 250, 250, 2000, 0, 0, 2000, 250]), "Map controls alternate normal and stress polling.");
        var sustained = options with { Suite = "cache-sustained", Repeats = 1 };
        VerificationPlan.Validate(sustained);
        Check(CacheExercisePlan.Cases(sustained).Sum(c => c.Seconds) == 1800, "Sustained default contains thirty minutes of mixed I/O.");
        var sustainedCases = CacheExercisePlan.Cases(sustained);
        Check(sustainedCases.Count == 6 && sustainedCases.Select(c => c.Id).Distinct().Count() == 6 &&
              sustainedCases.All(c => c.Id.Contains("-sustained-v206-", StringComparison.Ordinal)) &&
              CacheExercisePlan.FreshReadQuietSeconds == 10,
            "Fresh-read preparation has a ten-second quiet observation and six immutable versioned sustained cases.");
        Reject(() => VerificationPlan.Validate(sustained with { Repeats = 3 }));
        Reject(() => VerificationPlan.Validate(sustained with { SoakSeconds = 121 }));
        Reject(() => VerificationPlan.Validate(sustained with { CaseFilter = "mixed" }));
        Reject(() => VerificationPlan.Validate(options with { SoakSeconds = 1800 }));
        Reject(() => VerificationPlan.Validate(options with { CaseFilter = "missing" }));
        Reject(() => VerificationPlan.Validate(options with { DiskSpd = null }));
        var recall = options with { Suite = "cache-recall" };
        VerificationPlan.Validate(recall);
        var recallCases = CacheExercisePlan.Cases(recall);
        Check(recallCases.Count == 12 && recallCases.Select(c => c.Id).Distinct().Count() == 12 &&
              recallCases.All(c => c.Recall is 0 or 1 && c.Workload is "reread" or "scan"), "Recall plan has unique repetitions of both workloads and modes.");
        Check(recallCases.GroupBy(c => (c.Workload, c.Recall)).All(g => g.Count() == 3), "Each workload/mode pair repeats three times.");
        Check(recallCases.Take(4).Select(c => (c.Workload, c.Recall)).SequenceEqual([("reread", 0), ("reread", 1), ("scan", 0), ("scan", 1)]) &&
              recallCases.Skip(4).Take(4).Select(c => (c.Workload, c.Recall)).SequenceEqual([("scan", 1), ("scan", 0), ("reread", 1), ("reread", 0)]),
            "Recall repetitions reverse both workload and mode order.");
        Check(CacheExercisePlan.Cases(options).All(c => c.Recall == -1), "Other exercises never change the recall mode.");
        var recallFiles = CacheExercisePlan.RecallTargets(2048);
        Check(recallFiles.Single(f => f.Name == "recall-stale.dat").MiB > 2048 && recallFiles.Single(f => f.Name == "recall-scan.dat").MiB > 2048 &&
              recallFiles.Single(f => f.Name == "recall-file.dat").MiB == 1024 && recallFiles.Single(f => f.Name == "recall-hot.dat").MiB == 512,
            "Stale data and the scan exceed the cache; the reread file and hot set fit.");
        Check(CacheExercisePlan.Cases(recall with { CaseFilter = "scan-recall1" }).Count == 3, "Recall cases can be selected by ID.");
        Reject(() => VerificationPlan.Validate(recall with { BudgetMiB = 512 }));
        Check(CacheExercisePlan.Cases(options with { Suite = "quick" }).Count == 0, "New exercises are opt-in.");
        var caller = options with { Suite = "caller-backoff" };
        VerificationPlan.Validate(caller);
        var callerCases = CacheExercisePlan.Cases(caller);
        Check(callerCases.Count == 24 && callerCases.Select(c => c.Id).Distinct().Count() == 24 &&
            callerCases.All(c => c.CallerBackoff is 0 or 256 && !c.BackgroundDrain && c.Recall == -1),
            "caller cooldown comparison is complete, opt-in, and keeps other policies fixed");
        Check(callerCases.GroupBy(c => (c.Workload, c.QueueDepth, c.CallerBackoff)).All(g => g.Count() == 3),
            "caller mode and shape pairs have three repetitions");
        Check(callerCases.Take(2).Select(c => c.CallerBackoff).SequenceEqual([256, 0]) &&
            callerCases.Skip(8).Take(2).Select(c => c.CallerBackoff).SequenceEqual([0, 256]),
            "caller mode and shape order alternate");
        Check(CacheExercisePlan.Cases(caller with { CaseFilter = "mixed" }).Count == 12,
            "focused mixed caller selection keeps both modes and all repetitions");
        Reject(() => VerificationPlan.Validate(caller with { CaseFilter = "missing" }));
        var priorityOptions = options with { Suite = "priority-cost" };
        VerificationPlan.Validate(priorityOptions);
        var priorityCases = CacheExercisePlan.Cases(priorityOptions);
        Check(priorityCases.Count == 36 && priorityCases.Select(c => c.Id).Distinct().Count() == 36 &&
            priorityCases.All(c => c.Priority is not null && c.CallerBackoff == -1 && c.Recall == -1 && !c.BackgroundDrain),
            "independent priorities compare only fitting resident reads, without changing caller/recall/drain policy");
        Check(priorityCases.GroupBy(c => (c.Workload, c.QueueDepth, c.Priority)).All(g => g.Count() == 3),
            "each priority/shape has three complete repetitions");
        Check(priorityCases.Take(4).Select(c => c.Priority).SequenceEqual(Enum.GetValues<ReadPriority>().Select(p => (ReadPriority?)p)) &&
            priorityCases.Skip(12).Take(4).Select(c => c.Priority).SequenceEqual(Enum.GetValues<ReadPriority>().Reverse().Select(p => (ReadPriority?)p)),
            "priority and shape order reverse in the second repetition");
        Check(CacheExercisePlan.Cases(priorityOptions with { CaseFilter = "read-q8" }).Count == 12,
            "priority Q8 selection keeps every control and repetition");
        var affinityOptions = options with { Suite = "priority-affinity" };
        VerificationPlan.Validate(affinityOptions);
        var affinityCases = CacheExercisePlan.Cases(affinityOptions);
        Check(affinityCases.Count == 36 && affinityCases.Select(c => c.Id).Distinct().Count() == 36 &&
            affinityCases.GroupBy(c => (c.Workload, c.QueueDepth, c.Priority, c.DisableAffinity)).All(g => g.Count() == 3),
            "CPU priority and affinity form an independent 36-window factorial");
        Check(affinityCases.All(c => c.Priority is ReadPriority.Normal or ReadPriority.CpuBelowNormal &&
            c.Recall == -1 && c.CallerBackoff == -1 && c.Streams == 1 && !c.BackgroundDrain), "affinity controls preserve policy and memory/I/O hints");
        var affinityCampaign = VerificationCampaignPlan.Create(new(options with { Suite = "quick" }, "focused", "W:", FocusSuite: "priority-affinity"));
        Check(affinityCampaign.Single(p => p.Options.Suite == "priority-affinity").Role == CampaignTargetRole.NtfsLab,
            "cache priority/affinity measurements run on the caller-controlled NTFS lab volume");
        DiagnosticContracts.Run();
        new ProcessScheduling(System.Diagnostics.ProcessPriorityClass.Normal, 5).Validate();
        new ProcessScheduling(System.Diagnostics.ProcessPriorityClass.BelowNormal, 2).Validate();
        Reject(() => new ProcessScheduling(System.Diagnostics.ProcessPriorityClass.High, 5).Validate());
        Reject(() => new ProcessScheduling(System.Diagnostics.ProcessPriorityClass.Normal, 0).Validate());
        Reject(() => new ProcessScheduling(System.Diagnostics.ProcessPriorityClass.Normal, 6).Validate());

        // A completed run removes only its own workload folder and that folder's sector-oracle sibling.
        var cleanupRoot = Directory.CreateTempSubdirectory("qc-cleanup-").FullName;
        try
        {
            const string run = "QueueCache-Verify-20261009-000000-0123456789abcdef0123456789abcdef";
            foreach (var name in new[] { run, run + "-sector-oracle", "QueueCache-Verify-other", "keep" })
            {
                Directory.CreateDirectory(Path.Combine(cleanupRoot, name, "nested"));
                File.WriteAllText(Path.Combine(cleanupRoot, name, "nested", "f.dat"), "x");
            }
            var removed = WorkloadCleanup.Remove(cleanupRoot, run);
            Check(removed.Count == 2 && !Directory.Exists(Path.Combine(cleanupRoot, run)) && !Directory.Exists(Path.Combine(cleanupRoot, run + "-sector-oracle")) &&
                  Directory.Exists(Path.Combine(cleanupRoot, "QueueCache-Verify-other")) && Directory.Exists(Path.Combine(cleanupRoot, "keep")),
                "Cleanup removes exactly the run's folder and its sector-oracle sibling.");
            Check(WorkloadCleanup.Remove(cleanupRoot, run).Count == 0, "Cleanup of an already removed run is a no-op.");
            foreach (var bad in new[] { "keep", "QueueCache-Verify-x/../keep", "..", "" })
                Reject(() => WorkloadCleanup.Remove(cleanupRoot, bad));
            Check(Directory.Exists(Path.Combine(cleanupRoot, "keep")), "Rejected names delete nothing.");
        }
        finally { Directory.Delete(cleanupRoot, true); }
        Check(VerificationRunner.RemovesWorkloads(options) && VerificationRunner.RemovesWorkloads(options with { Suite = "quick" }) &&
              !VerificationRunner.RemovesWorkloads(options with { KeepWorkloads = true }) &&
              !VerificationRunner.RemovesWorkloads(options with { Suite = "system-files" }) &&
              !VerificationRunner.RemovesWorkloads(options with { Suite = "managed-lifecycle-prepare" }) &&
              !VerificationRunner.RemovesWorkloads(options with { Suite = "compare-durability-write" }) &&
              !VerificationRunner.RemovesWorkloads(options with { Suite = "compare-durability-churn" }) &&
              !VerificationRunner.RemovesWorkloads(options with { Suite = "disk-removal" }),
            "Suites whose later phases read their workloads, and --keep-workloads, keep them.");

        var state = new WriteCacheState(1 | 32 | 256 | 512, 0, 200UL << 30, 2UL << 30, 2UL << 30, 0, 0, 1UL << 30, 1, 0, 0, 0, 0, 0, 0, 0)
        { Instance = 7, Generation = 3 };
        var disabled = state with { Flags = state.Flags & ~1u, Generation = 4, OccupiedSlots = 0 };
        ConcurrentSectorOracle.ValidateDisabled(state, disabled);
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { Generation = 3 }));
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { Generation = 5 }));
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { Instance = 8 }));
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { Flags = state.Flags }));
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { DirtyBytes = 512 }));
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { OccupiedSlots = 1 }));
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { Errors = 1 }));
        Reject(() => ConcurrentSectorOracle.ValidateDisabled(state, disabled with { ReservedBytes = 0 }));
        var performance = JsonSerializer.Deserialize<CachePerformance>("{\"Frequency\":10000000}")!;
        var diagnostics = new CacheDiagnostics(0, 0, 0, 0, 0, 0, 0, 0, 0) { Attribution = JsonSerializer.Deserialize<CacheAttribution>("{}")! };
        var before = new CacheLayoutSnapshot(state, performance, diagnostics);
#pragma warning disable CA1416 // In-memory snapshots and map validation only, without device access.
        var initial = new RecoverySnapshot(1, new DiskTarget('Q', 1, 8L << 30, "fixture"), state, false,
            "", DateTimeOffset.UtcNow, "test", CopyFlags: 15, FlushOrderMode: 0);
        CachePlacement.ValidateOriginal(initial, before with { Diagnostics = diagnostics with { CopyFlags = 15 } });
        Reject(() => CachePlacement.ValidateOriginal(initial, before));
        Reject(() => CachePlacement.ValidateRecovery(initial with { CopyFlags = null }));
        Reject(() => CachePlacement.ValidateRecovery(initial with { CopyFlags = 31 }));
        Reject(() => CachePlacement.ValidateRecovery(initial with { FlushOrderMode = 1 }));
        Reject(() => CachePlacement.ValidateRecovery(initial with { FlushOrderMode = null }));
        var checkedBytes = before with { State = disabled, Diagnostics = diagnostics with { CopyFlags = 31 } };
        CachePlacement.ValidateCheck(initial, checkedBytes);
        Reject(() => CachePlacement.ValidateCheck(initial, before));
        Reject(() => CachePlacement.ValidateCheck(initial, checkedBytes with { State = disabled with { Instance = 8 } }));
        Reject(() => CachePlacement.ValidateCheck(initial, checkedBytes with { State = disabled with { Errors = 1 } }));
        var prepared = state with { BudgetBytes = 512UL << 20, PayloadCapacity = 480UL << 20, Options = new(Drain: DrainAlgorithm.Deferred) };
        var start = before with { State = prepared, Diagnostics = diagnostics with { FlushOrder = JsonSerializer.Deserialize<CacheFlushOrder>("{\"Mode\":0}") } };
        var resetSteps = new List<WriteCacheAction>();
        CachePlacement.Reset(resetSteps.Add);
        Check(resetSteps.SequenceEqual([WriteCacheAction.Flush, WriteCacheAction.DropClean, WriteCacheAction.LabResetFreeOrder]),
            "placement reset flushes and drops clean slots before requiring an empty allocation");
        foreach (var stopAt in resetSteps)
        {
            var attempted = new List<WriteCacheAction>();
            Reject(() => CachePlacement.Reset(action =>
            {
                attempted.Add(action);
                if (action == stopAt) throw new InvalidDataException("control refused");
            }));
            Check(attempted.SequenceEqual(resetSteps.Take(resetSteps.IndexOf(stopAt) + 1)),
                "placement setup stops at the first refusal without retrying");
        }
        CachePlacement.ValidateStart(start);
        Reject(() => CachePlacement.ValidateStart(start with { State = prepared with { OccupiedSlots = 65 } }));
        Reject(() => CachePlacement.ValidateStart(start with { State = prepared with { Flags = prepared.Flags & ~32u } }));
        Reject(() => CachePlacement.ValidateStart(start with { State = prepared with { Options = new() } }));
        CachePlacement.ValidateBoundary(state, state, 31, 31);
        Reject(() => CachePlacement.ValidateBoundary(state, state, 15, 31));
        Reject(() => CachePlacement.ValidateBoundary(state, state, null, 31));
        Reject(() => CachePlacement.ValidateBoundary(state, state with { Generation = 4 }, 31, 31));
        Reject(() => CachePlacement.ValidateBoundary(state, state with { Instance = 8 }, 31, 31));
        var full = new CacheLayoutMap(262144, 3, 1024, Enumerable.Repeat((byte)64, 1024).ToArray(),
            new byte[1024], new byte[1024], Enumerable.Repeat((byte)63, 1024).ToArray());
        var allocation = prepared with { PayloadCapacity = 256UL << 20 };
        var broken = full with { Ordered = Enumerable.Repeat((byte)52, 1024).ToArray() };
        CachePlacement.ValidateMap(full, 7, allocation, 64, 15);
        CachePlacement.ValidateMap(full, 7, allocation, 6, 31);
        CachePlacement.ValidateMap(broken, 7, allocation, 6, 15);
        CachePlacement.ValidateMap(broken, 7, allocation, 6, 31); // No gain is still a valid result.
        CachePlacement.ValidateMap(full with { Ordered = new byte[1024] }, 7, allocation, 0, 31);
        Reject(() => CachePlacement.ValidateMap(full, 7, allocation, 6, 15));
        Reject(() => CachePlacement.ValidateMap(full, 7, allocation, 0, 31));
        Reject(() => CachePlacement.ValidateMap(broken, 7, allocation, 64, 31));
        Reject(() => CachePlacement.ValidateMap(full, 8, allocation, 6, 31));
        Reject(() => CachePlacement.ValidateMap(full, 7, prepared, 6, 31));
        Reject(() => CachePlacement.ValidateMap(full with { Generation = 4 }, 7, allocation, 6, 31));
        Reject(() => CachePlacement.ValidateMap(full with { Used = new byte[1024] }, 7, allocation, 6, 31));
#pragma warning restore CA1416
        var after = before with { State = state with { AcceptedBytes = 4096, ReadHitBytes = 4096 } };
        var callerFirst = before with { Diagnostics = diagnostics with { CallerRouting = new(256, 10, 0, 0, 0, 0, 0, 0, 0) } };
        var callerLast = after with { Diagnostics = diagnostics with { CallerRouting = new(256, 20, 0, 0, 0, 0, 0, 5, 0) } };
        Check(CacheExerciseEvidence.CallerRouting(callerFirst, callerLast, 8192, 256).BackoffRequests == 5,
            "caller measurement accounts for both read and write bytes and reports cooldown declines");
        Reject(() => CacheExerciseEvidence.CallerRouting(before, callerLast, 4096, 256));
        Reject(() => CacheExerciseEvidence.CallerRouting(callerFirst, callerLast, 4096, 0));
        Reject(() => CacheExerciseEvidence.CallerRouting(callerFirst, callerLast, 8193, 256));
        CacheExerciseEvidence.Validate(before, after, 4096, "write", false);
        CacheExerciseEvidence.Validate(before, after, 4096, "read", false);
        var recallState = state;
        CacheLayoutSnapshot Recall(ulong mode, ulong hits, ulong misses, ulong evictions = 0) => new(recallState with { ReadHitBytes = hits, ReadMissBytes = misses, Evictions = evictions },
            JsonSerializer.Deserialize<CachePerformance>("{}")!, new CacheDiagnostics(0, 0, 0, 0, 0, 0, 0, 0, 0) { ReadRecall = new(mode, 0, 0) });
        var pass = CacheRecallEvidence.Pass("p", "file", Recall(1, 0, 0), Recall(1, 3 << 20, 1 << 20, 5), new(4 << 20, 4, 0.5), 1);
        Check(pass.HitPercent == 75 && pass.Evictions == 5 && Math.Abs(pass.MiBPerSecond - 8) < 1e-9, "Recall pass records hits, misses, evictions and speed.");
        Check(CacheRecallEvidence.Pass("p", "file", Recall(1, 0, 0), Recall(1, 4 << 20, 1 << 20), new(4 << 20, 4, 1), 1).HitBytes == 4 << 20,
            "Other readers may add bytes to a pass.");
        Reject(() => CacheRecallEvidence.Pass("p", "file", Recall(1, 0, 0), Recall(1, 1 << 20, 1 << 20), new(4 << 20, 4, 1), 1));
        Reject(() => CacheRecallEvidence.Pass("p", "file", Recall(0, 0, 0), Recall(0, 4 << 20, 0), new(4 << 20, 4, 1), 1));
        Reject(() => CacheRecallEvidence.Pass("p", "file", Recall(1, 0, 0), Recall(1, 4 << 20, 0) with { State = recallState with { ReadHitBytes = 4 << 20, Generation = recallState.Generation + 1 } }, new(4 << 20, 4, 1), 1));
        Reject(() => CacheExerciseEvidence.Validate(before, after with { State = after.State with { Generation = 4 } }, 4096, "mixed", true));
        Reject(() => CacheExerciseEvidence.Validate(before, after with { State = after.State with { AcceptedBytes = 0 } }, 4096, "write", false));
        var io = after with { Diagnostics = diagnostics with { Attribution = diagnostics.Attribution! with { LowerWriteAttempts = 1 } } };
        Reject(() => CacheExerciseEvidence.Validate(before, io, 4096, "write", false));
        var completedMetadata = after with
        {
            State = after.State with { DirtyBytes = 0, InFlightBytes = 0,
                AcceptedBytes = before.State.AcceptedBytes + 8192, DrainedBytes = before.State.DrainedBytes + 8192 },
            Diagnostics = diagnostics with { Attribution = diagnostics.Attribution! with
                { LowerWriteAttempts = diagnostics.Attribution!.LowerWriteAttempts + 2 } }
        };
        Check(!CacheLayoutEvidence.IsQuiet(before, completedMetadata),
            "Completed metadata writes are not quiet even when both snapshots have no pending bytes.");
        Reject(() => CacheExerciseEvidence.Validate(before, completedMetadata, 4096, "read", false));
        var metadataRead = after with { State = after.State with { ReadMissBytes = 24576 },
            Diagnostics = diagnostics with { Attribution = diagnostics.Attribution! with { LowerReadAttempts = 3 } } };
        Reject(() => CacheExerciseEvidence.Validate(before, metadataRead, 4096, "write", false));
        CacheExerciseEvidence.Validate(before, io, 4096, "mixed", true);
        CacheExerciseEvidence.ValidateChurnedRead(before, io with { State = state with { ReadHitBytes = 2048, ReadMissBytes = 2048 } }, 4096);
        Reject(() => CacheExerciseEvidence.ValidateChurnedRead(before, io, 8192));
        Reject(() => CacheExerciseEvidence.ValidateChurnedRead(before, io with { State = state with { Generation = 4 } }, 4096));
        Reject(() => CacheExerciseEvidence.ValidateChurnedRead(before, io with { State = state with { ReadMissBytes = 4096, Errors = 1 } }, 4096));
        Reject(() => CacheExerciseEvidence.Validate(before, after with { State = after.State with { Errors = 1 } }, 4096, "mixed", true));
        Check(!CacheLayoutEvidence.IsQuiet(before, before with { State = state with { Generation = 4 } }), "Quiet waits reject allocation changes.");
        Check(ConcurrentCacheOracle.Pattern(1, 2, 4096).SequenceEqual(ConcurrentCacheOracle.Pattern(1, 2, 4096)) &&
              !ConcurrentCacheOracle.Pattern(1, 2, 4096).SequenceEqual(ConcurrentCacheOracle.Pattern(1, 3, 4096)), "Oracle epochs have deterministic distinct bytes.");
        Console.WriteLine("Cache exercise contracts passed (no driver access).");
    }
}
