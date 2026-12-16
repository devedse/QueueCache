using QueueCache.Developer.Verification;
using QueueCache.Management;
using QueueCache.Operations;

/// <summary>R2 (plans 228 and 235): the shared-block-writes plan, layouts, byte oracle and counter verdicts, on every host.</summary>
internal static class SharedBlockWriteContracts
{
    public static void Run(Action<bool, string> check, Action<Action> reject)
    {
        DelayedWriter(check);
        Admission(check, reject);
        const string suite = SharedBlockWritePlan.Suite;
        var options = new VerificationOptions("Q:", suite);
        VerificationPlan.Validate(options);
        foreach (var invalid in new[] { options with { DiskSpd = Environment.ProcessPath }, options with { CaseFilter = "fast" } })
        {
            try { VerificationPlan.Validate(invalid); throw new Exception("Accepted shared-block-writes with DiskSpd or a case filter."); }
            catch (ArgumentException) { }
        }
        var cases = VerificationPlan.Integrity(options);
        check(VerificationPlan.Suites.Contains(suite) &&
            cases.Select(c => c.Id).SequenceEqual(["shared-block-writes-v228-fast", "shared-block-writes-v228-strict", "shared-block-writes-v228-ordered-fast",
                "shared-block-writes-v235-fast-admission"]) &&
            cases.Select(c => c.Operation).SequenceEqual(["shared-block-writes-fast", "shared-block-writes-strict", "shared-block-writes-ordered-fast",
                "shared-block-writes-fast-admission"]) &&
            cases.All(c => c.CacheEnabled is null && SharedBlockWritePlan.IsOperation(c.Operation)) &&
            cases.Select(c => SharedBlockWritePlan.ModeOf(c.Operation)).SequenceEqual(SharedBlockWritePlan.Modes),
            "plan 235 appends warmed Fast admission to the three immutable plan 228 races");
        check(VerificationPlan.Integrity(options with { Suite = "cache-concurrency" }).Single().Id == "concurrent-neighbor-sectors" &&
            !new[] { "quick", "full", "policies", "cache-concurrency" }.Any(other =>
                VerificationPlan.Integrity(options with { Suite = other }).Any(c => SharedBlockWritePlan.IsOperation(c.Operation))) &&
            !SharedBlockWritePlan.IsOperation("concurrent-sectors"),
            "the shared-block cases are a standalone suite; cache-concurrency keeps its two-sector oracle unchanged");
        try { SharedBlockWritePlan.ModeOf("shared-block-writes-unknown"); throw new Exception("Accepted an unknown shared-block operation."); }
        catch (InvalidOperationException) { }

        // Geometry: every large write reaches the driver's offload size and pin bound; only the control covers whole blocks.
        const int block = SharedBlockWritePlan.Block, sector = SharedBlockWritePlan.Sector;
        check(SharedBlockWritePlan.LargeBytes == SharedBlockWritePlan.CopyOffloadMinBytes + sector &&
            SharedBlockWritePlan.CopyOffloadMinBytes == 256 * 1024 && SharedBlockWritePlan.MinIterations <= SharedBlockWritePlan.MaxIterations &&
            SharedBlockWritePlan.Layouts.Select(l => l.Pattern).SequenceEqual(Enum.GetValues<SharedBlockPattern>()),
            "the large write is one sector above the 256 KiB copy-offload minimum; the aligned control runs first");
        foreach (var layout in SharedBlockWritePlan.Layouts)
        {
            var blocks = (layout.LargeEnd - layout.LargeOffset / block * block + block - 1) / block;
            var ranges = new List<(long Start, long End)> { (layout.LargeOffset, layout.LargeEnd), (layout.SmallOffset, layout.SmallOffset + sector) };
            if (layout.SeedOffset is { } seed) ranges.Add((seed, seed + sector));
            check(layout.LargeLength >= SharedBlockWritePlan.CopyOffloadMinBytes && blocks <= 256 &&
                ranges.All(r => r.Start % sector == 0 && r.End % sector == 0 && r.Start >= block && r.End <= SharedBlockWritePlan.FileBytes - block) &&
                ranges.SelectMany((a, i) => ranges.Skip(i + 1).Select(b => a.End <= b.Start || b.End <= a.Start)).All(disjoint => disjoint),
                $"{layout.Name}: sector-aligned, byte-disjoint writes inside guarded 1 MiB files, at most 256 cache blocks");
            check(layout.Pattern == SharedBlockPattern.AlignedControl
                    ? layout.WholeBlocks && !layout.SharesBlock && layout.SmallBlock == layout.LargeEnd
                    : !layout.WholeBlocks && layout.SharesBlock &&
                      (layout.SeedOffset is not { } seed2 || seed2 / block * block == layout.SmallBlock),
                $"{layout.Name}: only the control is whole-block; every other pattern shares the 512-byte write's block");
        }
        var trailing = SharedBlockWritePlan.Layout(SharedBlockPattern.TrailingEdge);
        var leading = SharedBlockWritePlan.Layout(SharedBlockPattern.LeadingEdge);
        check(trailing.LargeOffset % block == 0 && trailing.LargeEnd % block == sector && trailing.SmallBlock == trailing.LargeEnd / block * block &&
            leading.LargeEnd % block == 0 && leading.LargeOffset % block == block - sector && leading.SmallBlock == leading.LargeOffset / block * block,
            "the trailing edge shares the large write's last block, the leading edge its first");

        // Byte oracle: only the written ranges change, and a mismatch names its region.
        var expected = ConcurrentCacheOracle.Pattern(1, 0, SharedBlockWritePlan.FileBytes);
        var original = (byte[])expected.Clone();
        var partial = SharedBlockWritePlan.Layout(SharedBlockPattern.PartiallyValid);
        var large = ConcurrentCacheOracle.Pattern(2, 1, partial.LargeLength);
        var small = ConcurrentCacheOracle.Pattern(3, 1, sector);
        var earlier = ConcurrentCacheOracle.Pattern(4, 1, sector);
        var earlierOffset = partial.SeedOffset ?? throw new Exception("The partly valid layout lacks its earlier sector.");
        SharedBlockWritePlan.Apply(expected, partial, large, small, earlier);
        check(expected.AsSpan((int)partial.LargeOffset, partial.LargeLength).SequenceEqual(large) &&
            expected.AsSpan((int)partial.SmallOffset, sector).SequenceEqual(small) &&
            expected.AsSpan((int)earlierOffset, sector).SequenceEqual(earlier) &&
            expected.AsSpan(0, (int)partial.LargeOffset).SequenceEqual(original.AsSpan(0, (int)partial.LargeOffset)) &&
            expected.AsSpan((int)partial.SmallOffset + sector, sector).SequenceEqual(original.AsSpan((int)partial.SmallOffset + sector, sector)) &&
            expected.AsSpan((int)earlierOffset + sector).SequenceEqual(original.AsSpan((int)earlierOffset + sector)),
            "the oracle changes the large write, the 512-byte write and the earlier sector, and nothing else");
        foreach (var (bad, label) in new[] { (Array.Empty<byte>(), "large"), (new byte[1024], "small") })
        {
            try
            {
                SharedBlockWritePlan.Apply(expected, partial, label == "large" ? bad : large, label == "small" ? bad : small, earlier);
                throw new Exception("Accepted a pattern of the wrong size.");
            }
            catch (ArgumentException) { }
        }
        try { SharedBlockWritePlan.Apply(expected, trailing, ConcurrentCacheOracle.Pattern(2, 1, trailing.LargeLength), small, earlier); throw new Exception("Accepted a seed the layout has no sector for."); }
        catch (ArgumentException) { }
        check(SharedBlockWritePlan.Mismatch(partial, expected, (byte[])expected.Clone()) is null, "identical bytes match");
        string? Flip(long offset)
        {
            var observed = (byte[])expected.Clone();
            observed[offset] ^= 0x5A;
            return SharedBlockWritePlan.Mismatch(partial, expected, observed);
        }
        check(Flip(partial.LargeEnd - 1)?.Contains("large write") == true &&
            Flip(partial.SmallOffset)?.Contains("512-byte write") == true &&
            Flip(earlierOffset)?.Contains("earlier sector of the shared block") == true &&
            Flip(partial.SmallBlock + block - 1)?.Contains("untouched sector of the shared block") == true &&
            Flip(0)?.Contains("untouched guard") == true &&
            Flip(partial.LargeEnd - 1)!.Contains($"file offset {partial.LargeEnd - 1}") &&
            SharedBlockWritePlan.Mismatch(partial, expected, new byte[16])?.Contains("read 16 bytes") == true,
            "a mismatch names the first differing offset and whether it is a written range, the shared block or a guard");
        var aligned = SharedBlockWritePlan.Layout(SharedBlockPattern.AlignedControl);
        check(SharedBlockWritePlan.Region(aligned, aligned.SmallBlock + block - 1) == "untouched guard" &&
            SharedBlockWritePlan.Region(aligned, aligned.LargeEnd - 1) == "large write",
            "the control has no shared block: the rest of the 512-byte write's block is a guard");

        // Verdicts: partial edges must never be offloaded; the control must be; Fast forwards nothing; ordered Fast seals.
        SharedBlockPhase Phase(SharedBlockMode mode, SharedBlockPattern pattern, ulong? offloaded)
        {
            var layout = SharedBlockWritePlan.Layout(pattern);
            const int iterations = SharedBlockWritePlan.MaxIterations;
            return new(mode, pattern, iterations, 100, 2.5, offloaded, 7, 0, mode == SharedBlockMode.OrderedFast ? (ulong)iterations : null,
                (ulong)iterations * (ulong)(layout.LargeLength + sector + (layout.SeedOffset is null ? 0 : sector)), true);
        }
        foreach (var mode in SharedBlockWritePlan.RaceModes)
        {
            var control = Phase(mode, SharedBlockPattern.AlignedControl, 300);
            SharedBlockWritePlan.Validate(control);
            reject(() => SharedBlockWritePlan.Validate(control with { OffloadedWrites = 0 }));
            reject(() => SharedBlockWritePlan.Validate(control with { OffloadedWrites = null }));
            foreach (var pattern in new[] { SharedBlockPattern.TrailingEdge, SharedBlockPattern.LeadingEdge, SharedBlockPattern.PartiallyValid })
            {
                var edge = Phase(mode, pattern, 0);
                SharedBlockWritePlan.Validate(edge);
                check(SharedBlockWritePlan.Describe(edge).Contains($"shared block {SharedBlockWritePlan.Layout(pattern).SmallBlock}"),
                    "evidence names the shared block");
                reject(() => SharedBlockWritePlan.Validate(edge with { OffloadedWrites = 1 })); // An unfixed driver offloads them.
                reject(() => SharedBlockWritePlan.Validate(edge with { OffloadedWrites = null }));
                reject(() => SharedBlockWritePlan.Validate(edge with { Iterations = SharedBlockWritePlan.MinIterations - 1 }));
                reject(() => SharedBlockWritePlan.Validate(edge with { Healthy = false }));
                reject(() => SharedBlockWritePlan.Validate(edge with { AcceptedBytes = edge.AcceptedBytes - 1 }));
            }
            if (mode == SharedBlockMode.Strict)
                SharedBlockWritePlan.Validate(control with { ForwardedWrites = 5 }); // Strict: NTFS journal writes go to the disk.
            else
            {
                reject(() => SharedBlockWritePlan.Validate(control with { ForwardedWrites = 1 }));
                reject(() => SharedBlockWritePlan.Validate(control with { ForwardedWrites = null }));
            }
            if (mode == SharedBlockMode.OrderedFast)
            {
                reject(() => SharedBlockWritePlan.Validate(control with { Seals = (ulong)control.Iterations - 1 }));
                reject(() => SharedBlockWritePlan.Validate(control with { Seals = null }));
            }
        }

        // Checks: every pattern, then flush and disable, all PASS in order; or one not-applicable SKIP.
        foreach (var mode in SharedBlockWritePlan.Modes)
        {
            var prefix = SharedBlockWritePlan.CheckPrefix(mode);
            CheckResult[] complete = [.. SharedBlockWritePlan.LayoutsFor(mode).Select(l => new CheckResult($"{prefix}/{l.Name}", "PASS", "fixture")),
                new($"{prefix}/after-flush", "PASS", "fixture"), new($"{prefix}/after-disable", "PASS", "fixture")];
            SharedBlockWritePlan.ValidateChecks(mode, complete);
            SharedBlockWritePlan.ValidateChecks(mode, [new($"{prefix}/not-applicable", "SKIP", "4Kn")]);
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, complete[..^1]));
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, [.. complete, complete[0]]));
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, [complete[1], complete[0], .. complete[2..]]));
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, [.. complete[..1], complete[1] with { Result = "FAIL" }, .. complete[2..]]));
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, [complete[0] with { Result = "SKIP" }, .. complete[1..]]));
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, [new($"{prefix}/not-applicable", "SKIP", "4Kn"), complete[0]]));
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, [new($"{prefix}/not-applicable", "PASS", "4Kn")]));
            reject(() => SharedBlockWritePlan.ValidateChecks(mode, []));
        }
        reject(() => SharedBlockWritePlan.ValidateChecks(SharedBlockMode.Fast,
            [new(SharedBlockWritePlan.CheckPrefix(SharedBlockMode.Strict) + "/not-applicable", "SKIP", "4Kn")]));

        // Targets: 4Kn is reported, never passed; other unsupported targets fail in ValidateTarget.
        check(SharedBlockWritePlan.NotApplicable("NTFS", 512) is null && SharedBlockWritePlan.NotApplicable("ntfs", 4096)?.StartsWith("Not applicable") == true &&
            SharedBlockWritePlan.NotApplicable("ReFS", 4096) is null,
            "a 4Kn NTFS volume is not applicable; 512-byte NTFS runs; other file systems are left to the target check");

        // Configuration and patterns.
        foreach (var mode in SharedBlockWritePlan.RaceModes)
        {
            var configuration = SharedBlockWritePlan.Configuration(mode);
            configuration.Validate(acceptVolatileFlush: true);
            check(configuration.BudgetMiB == SharedBlockWritePlan.BudgetMiB && configuration.Enabled && configuration.Options == new CacheOptions() &&
                configuration.Preset == (mode == SharedBlockMode.Strict ? CachePreset.Strict : CachePreset.Fast) &&
                configuration.WriteOrdering == (mode == SharedBlockMode.OrderedFast) &&
                SharedBlockWritePlan.LargeWriteThrough(mode) == (mode == SharedBlockMode.OrderedFast),
                "each mode uses product-default Eager policies; ordering and a write-through large write only in ordered Fast");
        }
        var seeds = SharedBlockWritePlan.Modes.SelectMany(mode => Enum.GetValues<SharedBlockPattern>()
            .SelectMany(pattern => new[] { 0, 1, 2, 9 }.Select(role => SharedBlockWritePlan.Seed(mode, pattern, role)))).ToArray();
        var delays = Enumerable.Range(1, 64).Select(SharedBlockWritePlan.SmallDelayMicroseconds).ToArray();
        check(seeds.Distinct().Count() == seeds.Length && delays.Min() == 0 && delays.Max() == 90 && delays.Distinct().Count() == 16,
            "patterns differ per mode, pattern and role; the 512-byte write's start spreads over 0..90 us");
    }

    private static void Admission(Action<bool, string> check, Action<Action> reject)
    {
        const SharedBlockMode mode = SharedBlockMode.FastAdmission;
        var config = SharedBlockWritePlan.Configuration(mode);
        config.Validate(acceptVolatileFlush: true);
        check(config.Enabled && config.Preset == CachePreset.Fast && config.WriteOrdering == false &&
            config.Options == new CacheOptions(Drain: DrainAlgorithm.Deferred, MaxDirtyAgeMs: 3_600_000) &&
            SharedBlockWritePlan.LayoutsFor(mode) is [{ Pattern: SharedBlockPattern.TrailingEdge }] &&
            !SharedBlockWritePlan.LargeWriteThrough(mode), "one fitting trailing-edge write with deferred draining and ordering off");

        var layout = SharedBlockWritePlan.LayoutsFor(mode).Single();
        var measured = ConcurrentCacheOracle.Pattern(SharedBlockWritePlan.Seed(mode, layout.Pattern, 0), 1, layout.LargeLength);
        var warmup = SharedBlockWritePlan.AdmissionWarmup(measured);
        check(warmup.Length == 262656 && measured.Length == warmup.Length &&
            warmup.Zip(measured).All(pair => pair.First != pair.Second),
            "the warm-up covers exactly the measured range and cannot mask a stale byte");

        const ulong budget = 256UL << 20;
        var start = new WriteCacheState(1 | 32 | 256 | 512 | 4096, 0, 1UL << 30, budget, budget, 0, 0,
            budget / 2, 0, 4096, 4096, 0, 0, 0, 0, 4096)
        {
            Instance = 7, Generation = 3, Options = config.Options, ExtendedCountersAvailable = true
        };
        var end = start with { AcceptedBytes = start.AcceptedBytes + SharedBlockWritePlan.LargeBytes,
            DirtyBytes = SharedBlockWritePlan.LargeBytes, OccupiedSlots = 65, PeakDirtyBytes = SharedBlockWritePlan.LargeBytes };
        var totals = new CacheAttribution(5, 9, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var sources = new CacheLowerSources(4, 3, 2, 1, 4);
        var diagnostics = new CacheDiagnostics(0, 0, 0, 0, 0, 0, 0, 0, 0)
        {
            Attribution = totals, LowerSources = sources, LowerAllocationRetries = 1, CopyOffloadWrites = 2,
            FlushOrder = new(0, 0, 0, 0, 0, 0, 0, 0, 0), OrderedTrims = new(2, 2, 0, 0, 0, 0)
        };
        SharedBlockWritePlan.ValidateAdmissionStart(start);
        reject(() => SharedBlockWritePlan.ValidateAdmissionStart(start with { OccupiedSlots = 1 }));
        reject(() => SharedBlockWritePlan.ValidateAdmissionStart(start with { DirtyBytes = 512 }));
        reject(() => SharedBlockWritePlan.ValidateAdmissionStart(start with { InFlightBytes = 512 }));
        SharedBlockWritePlan.ValidateAdmission(start, diagnostics, end, diagnostics);
        // VM .955 admitted an extra 4 KiB paging write despite flat lower attempts.
        reject(() => SharedBlockWritePlan.ValidateAdmission(start, diagnostics, end with
        {
            AcceptedBytes = start.AcceptedBytes + 266752, DirtyBytes = 266752, OccupiedSlots = 66
        }, diagnostics));
        // Change just one field, on either side: no missing group, increase or regression may look like zero.
        foreach (var changed in new[]
        {
            diagnostics with { Attribution = null }, diagnostics with { LowerSources = null },
            diagnostics with { LowerAllocationRetries = null }, diagnostics with { OrderedTrims = null },
            diagnostics with { FlushOrder = null }, diagnostics with { CopyOffloadWrites = null },
            diagnostics with { Attribution = totals with { LowerReadAttempts = 6 } },
            diagnostics with { Attribution = totals with { LowerWriteAttempts = 10 } },
            diagnostics with { Attribution = totals with { LowerFlushAttempts = 3 } },
            diagnostics with { LowerSources = sources with { GeneratedWrites = 5 } },
            diagnostics with { LowerSources = sources with { ForwardedWrites = 4 } },
            diagnostics with { LowerSources = sources with { PagingForwardedWrites = 3 } },
            diagnostics with { LowerSources = sources with { PagingForwardedReads = 2 } },
            diagnostics with { LowerSources = sources with { OtherReads = 5 } },
            diagnostics with { LowerAllocationRetries = 2 }, diagnostics with { CopyOffloadWrites = 3 },
            diagnostics with { OrderedTrims = diagnostics.OrderedTrims with { Sent = 1 } }
        })
        {
            reject(() => SharedBlockWritePlan.ValidateAdmission(start, diagnostics, end, changed));
            reject(() => SharedBlockWritePlan.ValidateAdmission(start, changed, end, diagnostics));
        }
        foreach (var changed in new[]
        {
            end with { Flags = end.Flags & ~512u }, end with { Flags = end.Flags & ~32u },
            end with { Options = new() }, end with { Instance = 8 }, end with { Generation = 4 }, end with { Errors = 1 },
            end with { AcceptedBytes = start.AcceptedBytes - 1 }, end with { AcceptedBytes = end.AcceptedBytes - 1 },
            end with { AcceptedBytes = end.AcceptedBytes + 1 }, end with { DirtyBytes = 0 }, end with { InFlightBytes = 512 },
            end with { OccupiedSlots = 66 }, end with { DirtyBytes = 266752 },
            end with { DrainedBytes = 0 }, end with { LowerWrites = 1 }, end with { ThrottleWaits = 1 },
            end with { TrimRequests = 1 }, end with { ExtendedCountersAvailable = false }
        })
            reject(() => SharedBlockWritePlan.ValidateAdmission(start, diagnostics, changed, diagnostics));
        reject(() => SharedBlockWritePlan.ValidateAdmission(start with { OccupiedSlots = 1 }, diagnostics, end, diagnostics));
    }

    private static void DelayedWriter(Action<bool, string> check)
    {
        using var gate = new Barrier(2);
        using var release = new ManualResetEventSlim();
        using var entered = new CountdownEvent(2);
        var limit = TimeSpan.FromSeconds(10);
        var failure = new IOException("Simulated writer failure");
        var finished = false;
        var pair = SharedBlockWriters.RunAsync(gate, () =>
        {
            entered.Signal();
            throw failure;
        }, () =>
        {
            entered.Signal();
            if (!release.Wait(limit)) throw new TimeoutException("Delayed writer was never released.");
            finished = true;
        }, 0);

        var pending = entered.Wait(limit) && !pair.IsCompleted;
        release.Set();
        try
        {
            pair.GetAwaiter().GetResult();
            throw new Exception("Lost the first writer's failure.");
        }
        catch (IOException error) when (error == failure) { }
        check(pending, "the pair stays pending while one writer is held");
        check(finished, "the delayed writer finished before the pair propagated its peer's failure");
    }
}
