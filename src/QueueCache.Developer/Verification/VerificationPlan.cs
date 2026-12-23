namespace QueueCache.Developer.Verification;

public sealed record IntegrityCase(string Id, string Operation, bool? CacheEnabled = null);

public sealed record PerformanceCase(
    string Id,
    string Allocation,
    string Drain,
    int DelayMs,
    int QueueDepth,
    bool Writer,
    int Repeat,
    bool ApplicationFlush = false,
    string Workload = "interference",
    bool Resident = false,
    bool Timing = true,
    bool WarmResident = false,
    bool PrecomputedWriteBuffer = false,
    CacheLayoutStage Layout = CacheLayoutStage.None,
    int Threads = 1,
    ulong? CopyFlags = null,
    int BatchKiB = 1024,
    int Parallelism = 4)
{
    public string WriteBufferArgument => PrecomputedWriteBuffer ? "-Z1M" : "-Zr";
    /// <summary>What a median may combine: repeats of one configuration, never two layout stages or write buffers.</summary>
    /// <remarks>Not a property: the manifest stores the cases, and one that returns another case never ends.</remarks>
    public PerformanceCase WithoutRepeat() => this with { Id = "", Repeat = 0 };
}

public sealed record DrainDecisionCase(
    string Id,
    string Workload,
    int Parallelism,
    int Repeat,
    bool PendingDrain,
    int BatchKiB = 256);

public sealed record TreeDecisionCase(
    string Id,
    int Repeat,
    int Position,
    string Arm,
    bool CacheEnabled,
    ulong? CopyFlags,
    int BatchKiB,
    int Parallelism);

/// <summary>Versioned scenarios are data; they never choose filenames themselves.</summary>
public static class VerificationPlan
{
    public const int Version = 242;
    public const string ParallelCopiesSuite = "parallel-copies";
    public const int StressDefaultSeconds = 240;
    /// <summary>Suites that raise the cache's lifetime error count on purpose through lab faults and recover each with
    /// Retry. Restoration accepts that count only for them, only while the cache is healthy, and records it.</summary>
    public static bool InjectsLabFaults(string suite) => suite is DisableRetryScenario.Suite or "ordering-faults" or "stress-races" or "flush-order" or "flush-order-fua";
    public static bool IsRamReadSuite(string suite) => suite is "ram-read-reference" or "ram-read-scheduling" or "ram-read-attribution" or "ram-read-coordination" or "ram-read-async" or "ram-read-async-lifecycle" or "ram-write-reference";
    public static bool IsLayoutSuite(string suite) =>
        suite is "cache-layout" or "cache-layout-reset" or "cache-layout-steady" or "cache-layout-full";
    public static IReadOnlyList<uint> ManagedSectorSizes { get; } = Array.AsReadOnly<uint>([512, 4096]);
    public const string DiskSpdDownload = "https://github.com/microsoft/diskspd/releases";

    public static readonly string[] Suites =
    [
        "quick",
        "managed-provider",
        "managed-cli",
        "ram-disk",
        "vhdx-backed",
        "image-in-ram",
        "checkpoint-reuse",
        "managed-broker-restart",
        "managed-lifecycle-prepare",
        "managed-lifecycle-verify",
        "managed-lifecycle-cleanup",
        "disk-removal",
        "disk-removal-windows",
        "system-preflight",
        "system-files",
        "system-post-restart",
        "system-image-baseline",
        "system-active-image",
        "system-paging-recognition",
        "system-paging-ordering",
        "system-ordering-drain",
        "system-paging-ordering-drain",
        "system-app-session",
        "policies",
        "cache-allocation",
        "paging-coherence",
        PagingReadProgressScenario.Suite,
        "ordering-faults",
        DisableRetryScenario.Suite,
        DevicePowerPlan.Suite,
        "flush-order",
        "flush-order-cost",
        "flush-order-sustained",
        "flush-order-fua",
        "flush-order-fua-cost",
        "flush-order-fua-sustained",
        "stress-races",
        "app-write-profile",
        "pressure",
        "drain-decision",
        "drain-lock-diagnostic",
        "drain-flush-decision",
        "tree-decision",
        "read-tail-decision",
        "volumes",
        "trim-cache",
        ParallelCopiesSuite,
        "trim-diagnostic",
        "trim-file",
        "cache-concurrency",
        SharedBlockWritePlan.Suite,
        "cache-sustained",
        "cache-map-cost",
        "cache-recall",
        "caller-backoff",
        "priority-cost",
        "priority-affinity",
        "partial-read-accounting",
        "ram-read-reference",
        "ram-read-scheduling",
        "ram-read-attribution",
        "ram-read-coordination",
        "ram-read-async",
        "ram-read-async-lifecycle",
        "ram-write-reference",
        RamResetPlan.Suite,
        "write-performance",
        "sequential-resident",
        "cache-layout",
        "cache-layout-reset",
        "cache-layout-steady",
        "cache-layout-full",
        "cache-read-reference",
        "cache-read-bookkeeping",
        "cache-read-misses",
        "flush-interference",
        "performance",
        "full",
        "compare-drain",
        "compare-drain-sustained",
        "compare-drain-read",
        "compare-snapshot",
        "compare-ram",
        "compare-cache",
        "compare-cache-cold",
        "compare-durability-write",
        "compare-durability-churn",
        "compare-durability-verify"
    ];

    public static IReadOnlyList<DrainDecisionCase> DrainDecision(VerificationOptions options)
    {
        if (options.Suite != "drain-decision")
            return [];
        var cases = new List<DrainDecisionCase>();
        for (var repeat = 1; repeat <= options.Repeats; repeat++)
        {
            var workloads = repeat % 2 == 1
                ? new[] { "fitting-write", "cold-read" }
                : ["cold-read", "fitting-write"];
            foreach (var workload in workloads)
            {
                cases.Add(new($"{cases.Count + 1:D4}-r{repeat}-{workload}-control", workload, 1, repeat, false));
                // Plan 125: drain batch size next to parallelism (issue #15), both orders reversed every other
                // repetition so storage drift reaches every setting alike.
                var parallelism = repeat % 2 == 1 ? new[] { 1, 2, 4 } : [4, 2, 1];
                var batches = repeat % 2 == 1 ? new[] { 256, 1024 } : [1024, 256];
                foreach (var workers in parallelism)
                    foreach (var batch in batches)
                        cases.Add(new($"{cases.Count + 1:D4}-r{repeat}-{workload}-b{batch}-p{workers}", workload, workers, repeat, true, batch));
            }
        }
        return options.CaseFilter is null ? cases :
            cases.Where(test => test.Id.Contains(options.CaseFilter, StringComparison.Ordinal)).ToList();
    }

    public static IReadOnlyList<TreeDecisionCase> TreeDecision(VerificationOptions options)
    {
        if (options.Suite != "tree-decision") return [];
        TreeDecisionCase[] arms =
        [
            new("", 0, 0, "cache-off", false, null, 1024, 4),
            new("", 0, 0, "flags7-b256-p2", true, 7, 256, 2),
            new("", 0, 0, "flags15-b256-p2", true, 15, 256, 2),
            new("", 0, 0, "flags7-b1024-p4", true, 7, 1024, 4),
            new("", 0, 0, "flags15-b1024-p4", true, 15, 1024, 4)
        ];
        var cases = new List<TreeDecisionCase>();
        for (var repeat = 1; repeat <= options.Repeats; repeat++)
        {
            var offset = (repeat - 1) % arms.Length;
            for (var position = 0; position < arms.Length; position++)
            {
                var arm = arms[(position + offset) % arms.Length];
                var id = $"tree-r{repeat:D2}-p{position + 1:D2}-{arm.Arm}";
                cases.Add(arm with { Id = id, Repeat = repeat, Position = position + 1 });
            }
        }
        return options.CaseFilter is null ? cases :
            cases.Where(test => test.Id.Contains(options.CaseFilter, StringComparison.Ordinal)).ToArray();
    }

    public static IReadOnlyList<IntegrityCase> Integrity(VerificationOptions options) => options.Suite switch
    {
        "quick" => [new("file-integrity", "files")],
        "managed-provider" => [new("managed-provider-lifecycle", "managed-provider")],
        "managed-cli" => [new("managed-product-cli", "managed-cli")],
        "ram-disk" => [new("managed-pure-ram-lifecycle", "ram-disk")],
        "vhdx-backed" => [new("managed-backed-vhdx-persistence", "vhdx-backed")],
        "checkpoint-reuse" => [new("checkpoint-reuse", "checkpoint-reuse")],
        "image-in-ram" => [new("managed-whole-image-checkpoints", "image-in-ram")],
        "managed-broker-restart" => [new("managed-broker-restart", "managed-broker-restart")],
        "managed-lifecycle-prepare" => [new("managed-lifecycle-prepare", "managed-lifecycle-prepare")],
        "managed-lifecycle-verify" => [new("managed-lifecycle-verify", "managed-lifecycle-verify")],
        "managed-lifecycle-cleanup" => [new("managed-lifecycle-cleanup", "managed-lifecycle-cleanup")],
        "disk-removal" => [new("disk-orderly-eject-reconnect", "disk-removal")],
        "disk-removal-windows" => [new("disk-windows-eject-reconnect", "disk-removal")],
        "system-preflight" => [new("system-preflight", "system-preflight")],
        "system-files" => [new("system-file-create", "system-file-create")],
        "system-post-restart" => [new("system-file-verify", "system-file-verify")],
        "system-image-baseline" => [new("system-image-baseline", "system-image-baseline")],
        "system-active-image" =>
        [
            new("system-active-image-fast", "system-active-image"),
            new("system-active-image-strict", "system-active-image")
        ],
        "system-paging-recognition" => [new("system-paging-recognition-v234", "system-paging-recognition")],
        "system-paging-ordering" => [new("system-paging-ordering-v212", "system-paging-ordering")],
        "system-ordering-drain" => [new("system-ordering-drain-v213", "system-ordering-drain")],
        "system-paging-ordering-drain" => [new("system-paging-ordering-drain-v214", "system-paging-ordering-drain")],
        "system-app-session" => [new("system-app-session", "system-app-session")],
        "policies" => [new("policy-integrity", "policies")],
        "cache-allocation" => [new("cache-allocation-bounds", "cache-allocation")],
        "paging-coherence" => [new("paging-coherence", "paging-coherence")],
        PagingReadProgressScenario.Suite => [new("paging-read-progress-v215", PagingReadProgressScenario.Suite)],
        "cache-concurrency" => [new("concurrent-neighbor-sectors", "concurrent-sectors")],
        SharedBlockWritePlan.Suite => SharedBlockWritePlan.Cases(),
        RamResetPlan.Suite => RamResetPlan.Cases(),
        DevicePowerPlan.Suite => [new(DevicePowerPlan.CaseId, DevicePowerPlan.Suite)],
        "partial-read-accounting" => [new("partial-read-accounting", "partial-read-accounting")],
        var suite when IsRamReadSuite(suite) => [new("ram-read-reference", "ram-read-reference")],
        "flush-order" => [new("flush-order-v238", "flush-order")],
        "flush-order-cost" => [new("flush-order-cost", "flush-order-cost")],
        "flush-order-sustained" => [new("flush-order-sustained", "flush-order-sustained")],
        "flush-order-fua" => [new("flush-order-fua-v201", "flush-order-fua")],
        "flush-order-fua-cost" => [new("flush-order-fua-cost", "flush-order-fua-cost")],
        "flush-order-fua-sustained" => [new("flush-order-fua-sustained", "flush-order-fua-sustained")],
        DisableRetryScenario.Suite =>
        [
            new("disable-retry-v231-write", DisableRetryScenario.Write),
            new("disable-retry-v231-flush", DisableRetryScenario.Flush)
        ],
        "ordering-faults" => [new("ordering-faults", "ordering-faults")],
        "stress-races" => [new("stress-races", "stress-races")],
        "app-write-profile" => [new("app-write-profile-v234", "app-write-profile")],
        "pressure" => [new("pressure-integrity-v190", "pressure")],
        "full" => [new("file-integrity", "files"), new("policy-integrity", "policies")],
        "trim-diagnostic" => [new("trim-cache-enabled", "files", true), new("trim-cache-disabled", "files", false)],
        "trim-file" => [new("trim-file", "trim-file")],
        "volumes" =>
        [
            new("volume-registration", "volume-registration"),
            new("volume-raw-disk-commands", "volume-raw-disk-commands"),
            new("volume-shared-disk", "volume-shared-disk"),
            new("volume-resize", "volume-resize"),
            new("volume-snapshot", "volume-snapshot"),
            // Plan 172 (#21): a virtual disk detached with pending Fast writes keeps them.
            new("volume-detach", "volume-detach")
        ],
        "trim-cache" => [new("trim-cache", "trim-cache")],
        // Plan 165: the policies parallel-copies scenario alone, alternating the 2048 KiB default and 1024 KiB batches.
        ParallelCopiesSuite => Enumerable.Range(1, options.Repeats).SelectMany(r => (r % 2 == 1 ? new[] { 2048, 1024 } : [1024, 2048])
            .Select(batch => new IntegrityCase($"parallel-copies-b{batch}-r{r}", $"parallel-copies-{batch}"))).ToArray(),
        var suite when ComparisonPlan.IsComparison(suite) => [new(suite + (options.GrowthMarkers ? "-growth-v207" :
            SystemPreflightGuard.IsSystemDurability(options.Volume, suite) ? "-system-v207" : ""), suite)],
        _ => []
    };

    /// <summary>
    /// Expands the selected suite into a stable, ordered list of immutable cases.
    /// The order is part of the recorded plan: console test numbers and raw-evidence
    /// filenames are derived from these IDs.
    /// </summary>
    public static IReadOnlyList<PerformanceCase> Performance(VerificationOptions options)
    {
        var cases = new List<PerformanceCase>();
        if (options.Suite == "drain-lock-diagnostic")
            return DrainLockDiagnostic.Cases(options);
        if (options.Suite == "cache-read-misses")
            return CacheReadMisses.Cases(options);

        if (IsLayoutSuite(options.Suite))
        {
            var stages = options.Suite switch
            {
                "cache-layout-reset" => new[] { CacheLayoutStage.Fresh, CacheLayoutStage.SequentialReuse, CacheLayoutStage.ResetAfterSequential,
                    CacheLayoutStage.RandomReuse, CacheLayoutStage.ResetAfterRandom, CacheLayoutStage.Recreated },
                // Never cleared: random-read churn over a file twice the cache, then the same file is re-read.
                "cache-layout-steady" => new[] { CacheLayoutStage.Fresh, CacheLayoutStage.Churned, CacheLayoutStage.ResetAscending },
                // Full cache: sequential fill past capacity, random 16K recency churn, then the file is re-read.
                "cache-layout-full" => new[] { CacheLayoutStage.Fresh, CacheLayoutStage.ChurnedFull, CacheLayoutStage.ResetAscending },
                _ => new[] { CacheLayoutStage.Fresh, CacheLayoutStage.SequentialReuse, CacheLayoutStage.RandomReuse, CacheLayoutStage.Recreated }
            };
            for (var repeat = 1; repeat <= options.Repeats; repeat++)
            foreach (var depth in repeat % 2 == 1 ? new[] { 1, 8 } : new[] { 8, 1 })
            foreach (var stage in stages)
                cases.Add(new($"{NextNumber(cases)}-r{repeat}-sequential-read-q{depth}-{stage}",
                    "Automatic", "Idle", 0, depth, false, repeat, Workload: "sequential-read",
                    Resident: true, Timing: false, WarmResident: true, Layout: stage));
            return cases; // Each group is ordered; partial groups are not supported.
        }

        if (options.Suite == "cache-read-reference")
        {
            // Plan 120: where a resident 1 MiB read's time goes. One submitter at Q1 (served on the caller)
            // and Q8 (copy threads), and four submitters at aggregate Q8. Timing-off windows give the
            // scores; timing-on windows add lock and queue time from the native counters.
            var shapes = new[] { (1, 1), (8, 1), (2, 4) };
            for (var repeat = 1; repeat <= options.Repeats; repeat++)
            foreach (var (depth, threads) in repeat % 2 == 1 ? shapes : shapes.Reverse())
            foreach (var timing in repeat % 2 == 1 ? new[] { false, true } : [true, false])
                cases.Add(new($"{NextNumber(cases)}-r{repeat}-sequential-read-q{depth}-t{threads}-timing{timing}",
                    "Automatic", "Idle", 0, depth, false, repeat, Workload: "sequential-read",
                    Resident: true, Timing: timing, WarmResident: true, Threads: threads));
            return cases;
        }

        if (options.Suite == "cache-read-bookkeeping")
        {
            // Plan 120 bookkeeping comparison, now flags 11/15 so both arms keep miss offload enabled.
            // Flag 4 adds one lookup per block and run-based recency moves. Q8T1 is the target;
            // Q1T1 (caller thread) and Q2T4 are controls.
            var shapes = new[] { (8, 1), (1, 1), (2, 4) };
            for (var repeat = 1; repeat <= options.Repeats; repeat++)
            foreach (var (depth, threads) in repeat % 2 == 1 ? shapes : shapes.Reverse())
            foreach (var candidate in repeat % 2 == 1 ? new[] { false, true } : [true, false])
                cases.Add(new($"{NextNumber(cases)}-r{repeat}-sequential-read-q{depth}-t{threads}-{(candidate ? "candidate" : "original")}",
                    "Automatic", "Idle", 0, depth, false, repeat, Workload: "sequential-read",
                    Resident: true, Timing: false, WarmResident: true, Threads: threads,
                    CopyFlags: candidate ? CacheReadBookkeeping.CandidateFlags : CacheReadBookkeeping.OriginalFlags));
            return cases;
        }

        if (options.Suite == "sequential-resident")
        {
            for (var repeat = 1; repeat <= options.Repeats; repeat++)
            foreach (var (workload, precomputed) in new[] { ("sequential-read", false), ("sequential-write", false), ("sequential-write", true) })
                cases.Add(new($"{NextNumber(cases)}-r{repeat}-{workload}-q8-warm{(precomputed ? "-precomputed" : "")}",
                    "Automatic", "Idle", 0, 8, false, repeat, Workload: workload,
                    Resident: true, Timing: false, WarmResident: true, PrecomputedWriteBuffer: precomputed));
            return options.CaseFilter is null ? cases : cases.Where(test => test.Id.Contains(options.CaseFilter, StringComparison.Ordinal)).ToList();
        }

        if (options.Suite == "write-performance")
        {
            for (var repeat = 1; repeat <= options.Repeats; repeat++)
            foreach (var (workload, depth) in new[] { ("random-write", 1), ("random-write", 32), ("sequential-write", 1), ("sequential-write", 8) })
            foreach (var drain in repeat % 2 == 1 ? new[] { "Off", "Eager", "Idle" } : new[] { "Idle", "Eager", "Off" })
            foreach (var timing in repeat % 2 == 1 ? new[] { false, true } : new[] { true, false })
                cases.Add(new PerformanceCase($"{NextNumber(cases)}-r{repeat}-{workload}-q{depth}-{drain}-timing{timing}",
                    "Automatic", drain, 0, depth, false, repeat, Workload: workload, Resident: true, Timing: timing));
            return options.CaseFilter is null ? cases : cases.Where(test => test.Id.Contains(options.CaseFilter, StringComparison.Ordinal)).ToList();
        }

        if (options.Suite == "flush-interference")
        {
            AddFlushInterferenceCases(cases, options.Repeats);
            return cases;
        }

        AddInterferenceCases(cases, options.Repeats);
        AddScalingCases(cases, options.Repeats);

        if (options.Suite == "full")
        {
            AddFocusedCases(cases, options);
        }

        return cases;
    }

    private static void AddInterferenceCases(List<PerformanceCase> cases, int repeats)
    {
        for (var repeat = 1; repeat <= repeats; repeat++)
        {
            // Alternate order between repeats instead of comparing two long,
            // fixed-order policy runs.
            var allocations = repeat % 2 == 1
                ? new[] { "Automatic", "Fixed" }
                : ["Fixed", "Automatic"];

            var drainPolicies = repeat % 2 == 1
                ? new[] { "Eager", "Idle" }
                : ["Idle", "Eager"];

            foreach (var allocation in allocations)
            {
                foreach (var drain in drainPolicies)
                {
                    foreach (var delayMs in new[] { 0, 25 })
                    {
                        foreach (var queueDepth in new[] { 8, 32, 128 })
                        {
                            foreach (var writer in new[] { false, true })
                            {
                                // "loaded" means the foreground reader runs alongside an
                                // independent writer; "alone" is the matching control case.
                                var id = $"{NextNumber(cases)}-r{repeat}-{allocation}-{drain}" +
                                    $"-d{delayMs}-q{queueDepth}-{(writer ? "loaded" : "alone")}";

                                cases.Add(new PerformanceCase(
                                    id,
                                    allocation,
                                    drain,
                                    delayMs,
                                    queueDepth,
                                    writer,
                                    repeat));
                            }
                        }
                    }
                }
            }
        }
    }

    private static void AddScalingCases(List<PerformanceCase> cases, int repeats)
    {
        string[] workloads =
        [
            "sequential-read",
            "sequential-write",
            "random-read",
            "random-write",
            "mixed"
        ];

        // Independent scaling and cold-read cells complement the hot-reader
        // interference matrix.
        for (var repeat = 1; repeat <= repeats; repeat++)
        {
            foreach (var workload in workloads)
            {
                foreach (var queueDepth in new[] { 1, 32 })
                {
                    foreach (var cacheMode in new[] { "Off", "Eager" })
                    {
                        var id = $"{NextNumber(cases)}-r{repeat}-{workload}" +
                            $"-q{queueDepth}-{cacheMode}";

                        cases.Add(new PerformanceCase(
                            id,
                            "Automatic",
                            cacheMode,
                            DelayMs: 0,
                            queueDepth,
                            Writer: false,
                            repeat,
                            ApplicationFlush: false,
                            workload));
                    }
                }
            }
        }
    }

    private static void AddFlushInterferenceCases(List<PerformanceCase> cases, int repeats)
    {
        for (var repeat = 1; repeat <= repeats; repeat++)
        {
            var allocations = repeat % 2 == 1
                ? new[] { "Automatic", "Fixed" }
                : ["Fixed", "Automatic"];

            foreach (var allocation in allocations)
            {
                foreach (var applicationFlush in new[] { false, true })
                {
                    var id = $"{NextNumber(cases)}-r{repeat}-{allocation}" +
                        $"-flush{applicationFlush}";

                    cases.Add(new PerformanceCase(
                        id,
                        allocation,
                        "Eager",
                        DelayMs: 25,
                        QueueDepth: 128,
                        Writer: true,
                        repeat,
                        applicationFlush));
                }
            }
        }
    }

    private static void AddFocusedCases(
        List<PerformanceCase> cases,
        VerificationOptions options)
    {
        var focusedCases = Performance(options with
        {
            Suite = "flush-interference"
        });

        foreach (var focusedCase in focusedCases)
        {
            cases.Add(focusedCase with
            {
                Id = $"{NextNumber(cases)}-focused-{focusedCase.Id}"
            });
        }
    }

    private static string NextNumber(IReadOnlyCollection<PerformanceCase> cases) =>
        $"{cases.Count + 1:D4}";

    /// <summary>
    /// Rejects an unknown suite, unsafe resource/time bounds, and unusable DiskSpd
    /// configuration before the runner captures state or opens the workload disk.
    /// Quick correctness suites do not need DiskSpd, so its path is checked only for
    /// suites that contain performance measurements.
    /// </summary>
    public static void Validate(VerificationOptions options)
    {
        if (options.Suite == DevicePowerPlan.Suite &&
            (options.Volume.Length != 0 || options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException("device-power uses only its Lab fixture and takes no volume, DiskSpd or case filter.");
        if (options.Suite == PagingReadProgressScenario.Suite &&
            (options.BudgetMiB != PagingReadProgressScenario.BudgetMiB || options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException("paging-read-progress requires --budget-mib 256, a fresh disposable NTFS lab, and no DiskSpd/case filter.");
        if (options.Suite is SharedBlockWritePlan.Suite or DisableRetryScenario.Suite && (options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException($"{options.Suite} sizes its own cache and files and takes no DiskSpd or case filter.");
        if (options.Suite == RamResetPlan.Suite && (options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException($"{RamResetPlan.Suite} owns its RAM disk and workload and takes no DiskSpd or case filter.");
        if (!Suites.Contains(options.Suite))
        {
            throw new ArgumentException("Unknown verification suite.");
        }
        SystemPreflightGuard.ValidateOptions(options);
        if (options.GrowthMarkers && (!SystemPreflightGuard.IsSystemDurability(options.Volume, options.Suite) ||
            options.Suite != "compare-durability-write" || options.DurableCheckpoint || options.WriteThroughGeneration2))
            throw new ArgumentException("--growth-markers requires guarded C: compare-durability-write without other cut variants.");
        if (options.WriteThroughGeneration2 && (options.Suite != "compare-durability-write" ||
            options.Product?.StartsWith("QueueCache", StringComparison.OrdinalIgnoreCase) != true))
            throw new ArgumentException("--write-through-generation2 requires compare-durability-write and a QueueCache product label.");
        if (options.DurableCheckpoint && (options.Suite != "compare-durability-write" ||
            options.Product?.StartsWith("QueueCache", StringComparison.OrdinalIgnoreCase) != true))
            throw new ArgumentException("--durable-checkpoint requires compare-durability-write and a QueueCache product label.");
        if (options.Suite == "drain-lock-diagnostic") DrainLockDiagnostic.ValidateOptions(options);
        ComparisonDrain.ValidateOptions(options);
        if (ComparisonPlan.IsComparison(options.Suite))
        {
            if (string.IsNullOrWhiteSpace(options.Product))
                throw new ArgumentException("Comparison suites require --product \"<name> <version> <mode>\" (for example \"PrimoCache 4.4.1 L1 2 GiB defer-write\").");
            if (options.Repeats is < 1 or > 3 || options.CaseFilter is not null || options.SoakSeconds is not null || options.KeepWorkloads)
                throw new ArgumentException("Comparison suites take --repeats 1..3 and no case filter, soak or --keep-workloads.");
            if ((options.Suite == "compare-durability-verify") != (options.OraclePath is not null))
                throw new ArgumentException("--oracle (the durability-oracle.json of the write phase) is required only for compare-durability-verify.");
            if (ComparisonPlan.UsesDiskSpd(options.Suite) != (options.DiskSpd is not null))
                throw new ArgumentException(ComparisonPlan.UsesDiskSpd(options.Suite)
                    ? $"Suite '{options.Suite}' requires --diskspd <path-to-exe> (the same binary for every product)."
                    : $"Suite '{options.Suite}' does not use DiskSpd.");
            if (options.DiskSpd is not null && !File.Exists(Path.GetFullPath(options.DiskSpd)))
                throw new FileNotFoundException("DiskSpd executable was not found or is not accessible.", Path.GetFullPath(options.DiskSpd));
            return;
        }
        if (options.Product is not null) throw new ArgumentException("--product applies only to comparison suites.");
        if (options.Suite is "flush-order-cost" or "flush-order-fua-cost" && (options.BudgetMiB != FlushOrderCostPlan.BudgetMiB ||
            options.Repeats is < 1 or > 3 || options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException($"{options.Suite} requires --budget-mib {FlushOrderCostPlan.BudgetMiB}, --repeats 1..3 and no DiskSpd/case filter.");
        if (options.Suite == "flush-order-sustained" && (options.BudgetMiB != FlushOrderSustainedPlan.BudgetMiB ||
            options.Repeats is < 1 or > 2 || options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException($"flush-order-sustained requires --budget-mib {FlushOrderSustainedPlan.BudgetMiB}, --repeats 1..2 and no DiskSpd/case filter.");
        if (options.Suite == "flush-order-fua-sustained" && (options.BudgetMiB != FlushOrderSustainedPlan.BudgetMiB ||
            options.Repeats is < 1 or > 3 || options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException($"flush-order-fua-sustained requires --budget-mib {FlushOrderSustainedPlan.BudgetMiB}, --repeats 1..3 and no DiskSpd/case filter.");
        var managedLifecycle = options.Suite is "managed-broker-restart" or "managed-lifecycle-prepare" or "managed-lifecycle-verify" or "managed-lifecycle-cleanup";
        if (managedLifecycle)
        {
            if (options.DiskSpd is not null || options.CaseFilter is not null)
                throw new ArgumentException("Managed lifecycle phases do not accept DiskSpd or case filters.");
            if (options.Suite is "managed-lifecycle-verify" or "managed-lifecycle-cleanup")
            {
                if (string.IsNullOrWhiteSpace(options.ManagedOraclePath)) throw new ArgumentException("This phase requires --managed-oracle from the completed preparation run.");
            }
            else if (options.ManagedOraclePath is not null) throw new ArgumentException("Preparation chooses its own unique manifest path; --managed-oracle applies only to verify/cleanup.");
            if ((options.Suite == "managed-lifecycle-verify") != (options.ManagedTransition is not null) ||
                options.ManagedTransition is { } transition && !Enum.IsDefined(transition))
                throw new ArgumentException("--managed-transition is required only for managed-lifecycle-verify and must name a supported externally observed transition.");
        }
        else if (options.ManagedOraclePath is not null || options.ManagedTransition is not null)
            throw new ArgumentException("Managed lifecycle oracle/transition options require a managed lifecycle phase.");
        if ((options.Suite is "sequential-resident" or "cache-read-reference" or "cache-read-bookkeeping" or "cache-read-misses" or "tree-decision" or "read-tail-decision" or "drain-flush-decision" || IsLayoutSuite(options.Suite)) && options.BudgetMiB != 2048)
            throw new ArgumentException("Resident sequential, tree, read-tail, drain-flush and layout suites require --budget-mib 2048 for their fixed workload size.");
        if (options.Suite == "tree-decision" && options.Repeats != 3)
            throw new ArgumentException("tree-decision requires exactly three alternated repetitions.");
        if (options.Suite == "read-tail-decision" &&
            (options.Repeats != ReadTailDecision.RequiredRepeats || options.DiskSpd is not null || options.CaseFilter is not null))
            throw new ArgumentException("read-tail-decision requires exactly three repetitions and does not accept DiskSpd or case filters.");
        if (options.Suite == "drain-flush-decision")
            DrainFlushDecision.ValidateOptions(options);
        if (CacheExercisePlan.Contains(options.Suite) && options.BudgetMiB % 8 != 0)
            throw new ArgumentException("Cache exercises require --budget-mib divisible by eight for complete fitting stream files.");
        if (options.Suite == "cache-recall" && options.BudgetMiB < 1024)
            throw new ArgumentException("cache-recall requires --budget-mib of at least 1024 so its whole-file passes are not dominated by request overhead.");
        if (options.Suite is "disk-removal" or "disk-removal-windows")
        {
            if (string.IsNullOrWhiteSpace(options.DisposableInstance) || options.DisposableBytes is null or <= 0)
                throw new ArgumentException("disk-removal requires --disposable-instance and --disposable-bytes for the disposable physical disk.");
            if (options.BudgetMiB > 512 || options.DiskSpd is not null)
                throw new ArgumentException("disk-removal requires --budget-mib 256..512 and does not use DiskSpd.");
        }
        else if (options.DisposableInstance is not null || options.DisposableBytes is not null)
            throw new ArgumentException("Disposable disk identity arguments require disk-removal.");
        if (options.CaseFilter is not null &&
            (options.Suite is not ("write-performance" or "sequential-resident" or "drain-decision" or "tree-decision" or "cache-concurrency" or "cache-map-cost" or "cache-recall" or "caller-backoff" or "priority-cost" or "priority-affinity") || string.IsNullOrWhiteSpace(options.CaseFilter)))
            throw new ArgumentException("--case-filter requires a focused performance suite and a nonempty case-sensitive ID substring.");

        // These are runner safety limits, not driver limits. They bound VM RAM use,
        // repeated work, individual sample duration, and unattended run duration.
        if (options.BudgetMiB is < 256 or > 8192 ||
            options.Repeats is < 1 or > 10 ||
            options.DurationSeconds is < 5 or > 60 ||
            options.DeadlineMinutes is < 0 or > 1440 || options.PreparationFlushSeconds is < 180 or > 3600)
        {
            throw new ArgumentException(
                "Budget 256..8192 MiB, repeats 1..10, duration 5..60 seconds, " +
                "deadline 0 (unlimited) or 1..1440 minutes.");
        }

        if (options.SoakSeconds is not null && options.Suite is not ("cache-sustained" or "stress-races") ||
            options.Suite == "cache-sustained" && (options.Repeats != 1 || (options.SoakSeconds ?? 1800) is < 120 or > 3600 || (options.SoakSeconds ?? 1800) % 6 != 0))
            throw new ArgumentException("cache-sustained requires --repeats 1 and soak 120..3600 seconds divisible by six; --soak-seconds applies only to that suite and stress-races.");
        if (options.Suite == "stress-races" && (options.Repeats != 1 || (options.SoakSeconds ?? StressDefaultSeconds) is < 60 or > 3600))
            throw new ArgumentException("stress-races runs once (--repeats 1) with a busy window of 60..3600 seconds (--soak-seconds, default 240).");

        if (options.CaseFilter is not null &&
            (CacheExercisePlan.Contains(options.Suite) ? CacheExercisePlan.Cases(options).Count : options.Suite is "write-performance" or "sequential-resident" ? Performance(options).Count : options.Suite == "tree-decision" ? TreeDecision(options).Count : DrainDecision(options).Count) == 0)
            throw new ArgumentException("--case-filter matched no cases; no tests started.");

        if (options.Suite == "drain-decision" && options.BudgetMiB > 4096)
            throw new ArgumentException("drain-decision requires --budget-mib 256..4096 so its deterministic 25% dirty set remains bounded.");

        if (options.Suite == "ram-read-attribution") RamReadAttribution.RequireSymbols(options.TraceSymbols);
        else if (options.TraceSymbols is not null) throw new ArgumentException("--trace-symbols applies only to ram-read-attribution.");
        if (options.Suite == "ram-read-async-lifecycle" && options.Repeats != 1)
            throw new ArgumentException("RAM asynchronous read lifecycle checks run once (--repeats 1).");
        if (options.Suite == "ram-read-async" && options.Repeats is not (1 or 2 or 3))
            throw new ArgumentException("RAM asynchronous read comparison uses --repeats 3 (1..3 permitted; acceptance requires 3).");
        if (options.Suite is "ram-write-reference" or "cache-read-reference" or "cache-read-bookkeeping" or "cache-read-misses" && options.Repeats is not (1 or 2 or 3))
            throw new ArgumentException("Plan 120 reference suites use --repeats 3 (1..3 permitted).");
        if (options.Suite == "ram-read-coordination" && options.Repeats is not (1 or 2))
            throw new ArgumentException("RAM coordination permits one off/on/off batch, or one explicit correction/retry (--repeats 1..2).");
        if (IsRamReadSuite(options.Suite) && options.BudgetMiB != RamReadReferencePlan.DiskMiB)
            throw new ArgumentException("RAM read suites require --budget-mib 2048 for their owned 2 GiB disks and 1 GiB files.");
        if (options.Suite is not ("performance" or "full" or "flush-interference" or "write-performance" or "sequential-resident" or "cache-read-reference" or "cache-read-bookkeeping" or "cache-read-misses" or "drain-decision" or "drain-lock-diagnostic") && !IsRamReadSuite(options.Suite) && !IsLayoutSuite(options.Suite) && !CacheExercisePlan.Contains(options.Suite))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(options.DiskSpd))
        {
            throw new ArgumentException(
                $"Suite '{options.Suite}' requires --diskspd <path-to-exe>.\n" +
                $"Use Microsoft DiskSpd ({DiskSpdDownload}, extracted amd64\\diskspd.exe) " +
                "or CrystalDiskMark's CdmResource\\DiskSpd\\DiskSpd64.exe on x64 Windows.\n" +
                $"Example: qcache developer verify Q: --suite {options.Suite} " +
                "--diskspd \"C:\\Tools\\DiskSpd\\amd64\\diskspd.exe\"");
        }

        var path = Path.GetFullPath(options.DiskSpd);

        if (Directory.Exists(path))
        {
            throw new ArgumentException(
                $"--diskspd points to a directory, not an executable: {path}\n" +
                "Select Microsoft's amd64\\diskspd.exe or CrystalDiskMark's " +
                "CdmResource\\DiskSpd\\DiskSpd64.exe on x64 Windows.");
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"DiskSpd executable was not found or is not accessible: {path}\n" +
                "Check the exact filename and quote paths containing spaces.\n" +
                $"Supported: Microsoft's amd64\\diskspd.exe ({DiskSpdDownload}) or " +
                "CrystalDiskMark's CdmResource\\DiskSpd\\DiskSpd64.exe.",
                path);
        }
    }
}
