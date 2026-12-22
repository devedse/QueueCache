using System.Buffers.Binary;

namespace QueueCache.Management;

public sealed record CacheAttribution(ulong LowerReadAttempts, ulong LowerWriteAttempts, ulong LowerFlushAttempts,
    ulong ControlBarriers, ulong StrictWriteBarriers, ulong DisabledWriteBarriers, ulong QuotaWriteBarriers,
    ulong ApplicationBarriers, ulong ShutdownBarriers, ulong PowerBarriers, ulong OrderedBarriers, ulong RemoveBarriers,
    ulong LastReason, ulong LastMajor, ulong LastCode, ulong LastOffset, ulong LastLength);
public sealed record CacheUsagePaths(ulong Paging, ulong Hibernation, ulong Dump);
public sealed record CacheUsageActivity(ulong InRequests, ulong OutRequests, ulong InSuccesses,
    ulong OutSuccesses, ulong InFailures, ulong OutFailures, ulong LastProcessId);
public sealed record CacheUsageActivities(CacheUsageActivity Paging, CacheUsageActivity Hibernation,
    CacheUsageActivity Dump);
public sealed record CachePagingIo(ulong ReadRequests, ulong ReadBytes, ulong WriteRequests, ulong WriteBytes,
    ulong LastMajor, ulong LastFlags, ulong LastOffset, ulong LastLength, ulong LastProcessId);
public sealed record CachePagingProgress(ulong MapFailures, ulong CapacityWaits, ulong ServicedReadMisses,
    ulong ReservedBytes, ulong MaxReadLength, ulong MaxWriteLength);
public sealed record CachePagingRoute(ulong ReadRequests, ulong ReadCompletions, ulong ReadFailures,
    ulong WriteRequests, ulong WriteCompletions, ulong WriteFailures, ulong OverlapWaits);
/// <summary>V8: paging reads executed by the per-disk paging-read thread instead of the request worker.
/// WriteWaits/IdleWaits count requests that waited for overlapping/all offloaded reads.</summary>
public sealed record CachePagingOffload(ulong OffloadedReads, ulong Completions, ulong Failures,
    ulong WriteWaits, ulong IdleWaits, ulong MaxQueued);
/// <summary>V8: lower attempts attributed at their issuing path. Generated writes are QueueCache drains;
/// Forwarded writes are original non-paging requests; PagingForwarded are original paging requests.
/// Lower flushes are always QueueCache barriers or forwarded original flushes (see attribution totals).</summary>
public sealed record CacheLowerSources(ulong GeneratedWrites, ulong ForwardedWrites, ulong PagingForwardedWrites,
    ulong PagingForwardedReads, ulong OtherReads);
/// <summary>V9 lab range gate. Sequence values share one per-disk counter; zero means not observed.
/// State: 0 off, 1 armed, 2 holding a submitted overlapping drain, 3 released.</summary>
/// <summary>
/// V10 (T085): paging-marked writes admitted to RAM versus kept on the ordered direct path, and per-request
/// paging-file recognition at dispatch. ReferenceMisses counts valid ranges overlapping the registered snapshot
/// classified as non-page-file I/O with a file object at or below APC_LEVEL.
/// </summary>
public sealed record CachePagingAdmission(ulong AdmittedWrites, ulong AdmittedBytes, ulong DirectWrites,
    ulong PagingFileRequests, ulong NoFileObject, ulong HighIrql, ulong ReferenceMisses,
    ulong ForceDirectRanges, ulong ReferenceRanges);
/// <summary>Which driver range set to replace: ForceDirect keeps matching paging traffic on the direct path;
/// Reference is observe-only paging-file extents for the recognition cross-check.</summary>
public enum SpecialRangeKind : uint { ForceDirect = 1, Reference = 2, SafePaging = 3, LabPaging = 4 }
/// <summary>One special-file range in disk byte offsets.</summary>
public sealed record DiskRange(long Start, long Length);
public sealed record CacheLabGate(ulong State, ulong Hits, ulong OldSubmitSeq, ulong OldLowerDoneSeq,
    ulong OldRetireSeq, ulong DirectWaitSeq, ulong DirectSubmitSeq, ulong DirectDoneSeq);

/// <summary>Lifetime request counters; deferred flushes are not durable flush completions.</summary>
public sealed record CacheDiagnostics(ulong ApplicationFlushes, ulong DeferredFlushes, ulong WriteThroughWrites,
    ulong DeferredWriteThroughWrites, ulong ControlBarriers, ulong OtherBarriers, ulong ShutdownBarriers,
    ulong PowerBarriers, ulong LastBarrierCode)
{
    public const int WireSize = 80;
    public const int AttributionWireSize = 216;
    public const int UsageWireSize = 240;
    public const int UsageActivityWireSize = 408;
    public const int PagingIoWireSize = 480;
    public const int PagingProgressWireSize = 528;
    public const int PagingRouteWireSize = 584;
    public const int PagingOffloadWireSize = 672;
    public const int LabGateWireSize = 736;
    public const int PagingAdmissionWireSize = 808;
    public const int AllocationRetryWireSize = 816;
    public const int PagingBypassWireSize = 824;
    public const int ReadFillWireSize = 840;
    public const int CallerPathWireSize = 864;
    public const int CopyOffloadWireSize = 872;
    public const int WriteOffloadWireSize = 880;
    public const int RepeatedPageWireSize = 896;
    public const int LayoutWireSize = 944;
    public const int CopyFlagsWireSize = 952;
    public const int ReadRecallWireSize = 976;
    public const int StagedReadWireSize = 1008;
    public const int RamReadQueueWireSize = 1064;
    public const int CallerRoutingWireSize = 1136;
    public const int DrainPriorityWireSize = 1184;
    public const int StrictBacklogWireSize = 1208;
    public const int FlushOrderWireSize = 1280;
    public const int WriteThroughGroupsWireSize = 1312;
    public const int PagingOrderWireSize = 1416;
    public const int OrderedTrimWireSize = 1464;
    public const int OrderedFlushWireSize = 1488;
    public const int PageFileGrowthWireSize = 1536;
    public const int SnapshotPreparationWireSize = 1560;
    public const int PowerRequestWireSize = 1600;
    public const int PagingClassificationWireSize = 1704;
    public const int PagingAdmissionSourcesWireSize = 1736;
    public const int OrderedTrimFailureWireSize = 1768;
    public const int PageFileOverlapWireSize = 1792;
    /// <summary>The newest version: the buffer callers offer, so the driver returns every known field.</summary>
    public const int CurrentWireSize = PageFileOverlapWireSize;
    public CacheAttribution? Attribution { get; init; }
    public CacheUsagePaths? UsagePaths { get; init; }
    public CacheUsageActivities? UsageActivity { get; init; }
    public CachePagingIo? PagingIo { get; init; }
    public CachePagingProgress? PagingProgress { get; init; }
    public CachePagingRoute? PagingRoute { get; init; }
    public CachePagingOffload? PagingOffload { get; init; }
    public CacheLowerSources? LowerSources { get; init; }
    public CacheLabGate? LabGate { get; init; }
    public CachePagingAdmission? PagingAdmission { get; init; }
    /// <summary>V11: failed lower IRP builds retried before submission (transient memory pressure).</summary>
    public ulong? LowerAllocationRetries { get; init; }
    /// <summary>V12: recognised paging-file requests forwarded straight to the disk from dispatch.</summary>
    public ulong? PagingFileBypasses { get; init; }
    /// <summary>V13: read misses kept as clean blocks: all reads, and application paging reads.</summary>
    public ulong? ReadFills { get; init; }
    public ulong? PagingReadFills { get; init; }
    /// <summary>V14: reads/writes served on the caller's thread, and attempts handed to the request worker.</summary>
    public CacheCallerPath? CallerPath { get; init; }
    /// <summary>V15: large RAM-hit reads handed to the offloaded-read threads so their copies run in parallel.</summary>
    public ulong? CopyOffloadReads { get; init; }
    /// <summary>V16: large fitting writes whose payload copy ran on those threads.</summary>
    public ulong? CopyOffloadWrites { get; init; }
    /// <summary>V17: paging reads whose buffer repeated a physical page (the memory manager's dummy page).</summary>
    public ulong? PagingReadsRepeatedPages { get; init; }
    /// <summary>V17: ordinary read misses not kept: since plan 62 because no driver-owned copy could be made
    /// (allocation failure or over 16 MiB); before, because their buffer repeated a physical page.</summary>
    public ulong? ReadFillsSkippedRepeatedPages { get; init; }
    /// <summary>V18: the last explicit layout measurement; null on older drivers.</summary>
    public CacheLayout? Layout { get; init; }
    /// <summary>V19: lab copy flags in effect (1 prefetch, 2 coalesced runs); null on older drivers.</summary>
    public ulong? CopyFlags { get; init; }
    /// <summary>V20: read-recall mode and how often a read miss was kept as recent or not; null on older drivers.</summary>
    public CacheReadRecall? ReadRecall { get; init; }
    /// <summary>V21: driver-owned lower-read attempts and bytes already known in RAM before submission;
    /// null on older drivers. Live counters are individually atomic, not a transactional snapshot.</summary>
    public CacheStagedReads? StagedReads { get; init; }
    /// <summary>V22: opt-in shared sleeping RAM read queue and lifetime counters; null on older drivers.</summary>
    public CacheRamReadQueue? RamReadQueue { get; init; }
    /// <summary>V23: configured post-overlap backoff and first-decline dispatch attribution.</summary>
    public CacheCallerRouting? CallerRouting { get; init; }
    /// <summary>V24: lab read-aware drain limit and TRIM mode with their counters; null on older drivers.</summary>
    public CacheDrainPriority? DrainPriority { get; init; }
    /// <summary>V25: Strict's backlog of separate pieces of unwritten data, its limit and the writes that waited (#16);
    /// null on older drivers.</summary>
    public CacheStrictBacklog? StrictBacklog { get; init; }
    /// <summary>V26: Fast flush-group ordering and its lower-flush/version counters.</summary>
    public CacheFlushOrder? FlushOrder { get; init; }
    /// <summary>V27 (#31): lab ordering mode 2's forced-unit-access groups and the time spent in group flushes.</summary>
    public CacheWriteThroughGroups? WriteThroughGroups { get; init; }
    /// <summary>V28: capability and evidence for safe page-file write ordering.</summary>
    public CachePagingOrder? PagingOrder { get; init; }
    /// <summary>V29 (plan 216): ordered Fast TRIMs completed when queued and their later lower TRIMs.</summary>
    public CacheOrderedTrims? OrderedTrims { get; init; }
    /// <summary>V30 (plan 217): ordered Fast explicit flushes that waited off the request worker.</summary>
    public CacheOrderedFlushes? OrderedFlushes { get; init; }
    /// <summary>V31 (plan 219): controls forwarded without draining and page-file learners that waited off the
    /// request worker.</summary>
    public CachePageFileGrowth? PageFileGrowth { get; init; }
    /// <summary>V32 (plan 223): ordered Fast shadow-copy preparations that waited off the request worker.</summary>
    public CacheSnapshotPreparations? SnapshotPreparations { get; init; }
    /// <summary>V33 (stabilization R3): device set-power requests the request worker sent down, including power-downs
    /// whose drain failed; null on older drivers.</summary>
    public CachePowerRequests? PowerRequests { get; init; }
    /// <summary>V34 (stabilization R11): which request field supplied each paging request's file object, split and
    /// unflagged split requests, and page-file requests outside the registered reference extents; null on older
    /// drivers.</summary>
    public CachePagingClassification? PagingClassification { get; init; }
    /// <summary>V35: file-object sources at paging write admission. Null through V34.</summary>
    public CachePagingSources? PagingAdmissionSources { get; init; }
    /// <summary>V36: last failed lower ordered TRIM. Null through V35 or before the first failure.</summary>
    public CacheOrderedTrimFailure? LastOrderedTrimFailure { get; init; }
    /// <summary>V37: page-file writes that overlapped older cached data. Null through V36.</summary>
    public CachePageFileOverlap? PageFileOverlap { get; init; }
    public static CacheDiagnostics Decode(ReadOnlySpan<byte> bytes)
    {
        var expectedVersion = bytes.Length switch
        {
            WireSize => 1u,
            AttributionWireSize => 2u,
            UsageWireSize => 3u,
            UsageActivityWireSize => 4u,
            PagingIoWireSize => 5u,
            PagingProgressWireSize => 6u,
            PagingRouteWireSize => 7u,
            PagingOffloadWireSize => 8u,
            LabGateWireSize => 9u,
            PagingAdmissionWireSize => 10u,
            AllocationRetryWireSize => 11u,
            PagingBypassWireSize => 12u,
            ReadFillWireSize => 13u,
            CallerPathWireSize => 14u,
            CopyOffloadWireSize => 15u,
            WriteOffloadWireSize => 16u,
            RepeatedPageWireSize => 17u,
            LayoutWireSize => 18u,
            CopyFlagsWireSize => 19u,
            ReadRecallWireSize => 20u,
            StagedReadWireSize => 21u,
            RamReadQueueWireSize => 22u,
            CallerRoutingWireSize => 23u,
            DrainPriorityWireSize => 24u,
            StrictBacklogWireSize => 25u,
            FlushOrderWireSize => 26u,
            WriteThroughGroupsWireSize => 27u,
            PagingOrderWireSize => 28u,
            OrderedTrimWireSize => 29u,
            OrderedFlushWireSize => 30u,
            PageFileGrowthWireSize => 31u,
            SnapshotPreparationWireSize => 32u,
            PowerRequestWireSize => 33u,
            PagingClassificationWireSize => 34u,
            PagingAdmissionSourcesWireSize => 35u,
            OrderedTrimFailureWireSize => 36u,
            PageFileOverlapWireSize => 37u,
            _ => 0u
        };
        if (expectedVersion == 0 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != expectedVersion ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != bytes.Length)
            throw new InvalidDataException("Unsupported diagnostics version/size.");
        var values = new ulong[9];
        for (var i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(8 + i * 8)..]);
        if (values[1] > values[0] || values[3] > values[2])
            throw new InvalidDataException("Inconsistent deferred request counters.");
        CacheAttribution? attribution = null;
        if (bytes.Length >= AttributionWireSize)
        {
            var extra = new ulong[17];
            for (var index = 0; index < extra.Length; index++)
                extra[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(WireSize + index * 8)..]);
            if (extra[12] > 9)
                throw new InvalidDataException("Unknown barrier reason.");
            attribution = new(extra[0], extra[1], extra[2], extra[3], extra[4], extra[5], extra[6],
                extra[7], extra[8], extra[9], extra[10], extra[11], extra[12], extra[13], extra[14], extra[15], extra[16]);
        }
        CacheUsagePaths? usagePaths = null;
        if (bytes.Length >= UsageWireSize)
            usagePaths = new(BinaryPrimitives.ReadUInt64LittleEndian(bytes[216..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[224..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[232..]));
        CacheUsageActivities? usageActivity = null;
        if (bytes.Length >= UsageActivityWireSize)
        {
            static CacheUsageActivity Activity(ReadOnlySpan<byte> source, int index) => new(
                BinaryPrimitives.ReadUInt64LittleEndian(source[(240 + index * 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(source[(264 + index * 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(source[(288 + index * 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(source[(312 + index * 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(source[(336 + index * 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(source[(360 + index * 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(source[(384 + index * 8)..]));
            usageActivity = new(Activity(bytes, 0), Activity(bytes, 1), Activity(bytes, 2));
        }
        CachePagingIo? pagingIo = null;
        if (bytes.Length >= PagingIoWireSize)
        {
            var paging = new ulong[9];
            for (var index = 0; index < paging.Length; index++)
                paging[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(UsageActivityWireSize + index * 8)..]);
            pagingIo = new(paging[0], paging[1], paging[2], paging[3], paging[4], paging[5], paging[6], paging[7], paging[8]);
        }
        CachePagingProgress? pagingProgress = null;
        if (bytes.Length >= PagingProgressWireSize)
        {
            var progress = new ulong[6];
            for (var index = 0; index < progress.Length; index++)
                progress[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingIoWireSize + index * 8)..]);
            pagingProgress = new(progress[0], progress[1], progress[2], progress[3], progress[4], progress[5]);
        }
        CachePagingRoute? pagingRoute = null;
        if (bytes.Length >= PagingRouteWireSize)
        {
            var route = new ulong[7];
            for (var index = 0; index < route.Length; index++)
                route[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingProgressWireSize + index * 8)..]);
            if (route[1] + route[2] > route[0] || route[4] + route[5] > route[3])
                throw new InvalidDataException("Inconsistent routed paging completion counters.");
            pagingRoute = new(route[0], route[1], route[2], route[3], route[4], route[5], route[6]);
        }
        CachePagingOffload? pagingOffload = null;
        CacheLowerSources? lowerSources = null;
        if (bytes.Length >= PagingOffloadWireSize)
        {
            var offload = new ulong[11];
            for (var index = 0; index < offload.Length; index++)
                offload[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingRouteWireSize + index * 8)..]);
            if (offload[1] + offload[2] > offload[0] || offload[5] > 64)
                throw new InvalidDataException("Inconsistent offloaded paging-read counters.");
            // The driver reads source counters before totals and increments totals first.
            if (offload[6] + offload[7] + offload[8] > attribution!.LowerWriteAttempts ||
                offload[9] + offload[10] > attribution.LowerReadAttempts)
                throw new InvalidDataException("Attributed lower attempts exceed total lower attempts.");
            pagingOffload = new(offload[0], offload[1], offload[2], offload[3], offload[4], offload[5]);
            lowerSources = new(offload[6], offload[7], offload[8], offload[9], offload[10]);
        }
        CacheLabGate? labGate = null;
        if (bytes.Length >= LabGateWireSize)
        {
            var gate = new ulong[8];
            for (var index = 0; index < gate.Length; index++)
                gate[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingOffloadWireSize + index * 8)..]);
            if (gate[0] > 3 || gate[1] > 1)
                throw new InvalidDataException("Invalid lab gate state.");
            labGate = new(gate[0], gate[1], gate[2], gate[3], gate[4], gate[5], gate[6], gate[7]);
        }
        CachePagingAdmission? pagingAdmission = null;
        if (bytes.Length >= PagingAdmissionWireSize)
        {
            var admission = new ulong[9];
            for (var index = 0; index < admission.Length; index++)
                admission[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(LabGateWireSize + index * 8)..]);
            if (admission[7] > SpecialRangeMap.MaxRanges || admission[8] > SpecialRangeMap.MaxRanges)
                throw new InvalidDataException("Invalid driver range-set size.");
            pagingAdmission = new(admission[0], admission[1], admission[2], admission[3], admission[4], admission[5],
                admission[6], admission[7], admission[8]);
        }
        ulong? allocationRetries = bytes.Length >= AllocationRetryWireSize
            ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[PagingAdmissionWireSize..])
            : null;
        ulong? pagingBypasses = bytes.Length >= PagingBypassWireSize
            ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[AllocationRetryWireSize..])
            : null;
        ulong? readFills = null, pagingReadFills = null;
        if (bytes.Length >= ReadFillWireSize)
        {
            readFills = BinaryPrimitives.ReadUInt64LittleEndian(bytes[PagingBypassWireSize..]);
            pagingReadFills = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingBypassWireSize + 8)..]);
        }
        CacheCallerPath? callerPath = bytes.Length >= CallerPathWireSize
            ? new(BinaryPrimitives.ReadUInt64LittleEndian(bytes[ReadFillWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(ReadFillWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(ReadFillWireSize + 16)..]))
            : null;
        ulong? copyOffloadReads = bytes.Length >= CopyOffloadWireSize
            ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[CallerPathWireSize..])
            : null;
        ulong? copyOffloadWrites = bytes.Length >= WriteOffloadWireSize
            ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[CopyOffloadWireSize..])
            : null;
        ulong? pagingRepeated = null, fillsSkippedRepeated = null;
        if (bytes.Length >= RepeatedPageWireSize)
        {
            pagingRepeated = BinaryPrimitives.ReadUInt64LittleEndian(bytes[WriteOffloadWireSize..]);
            fillsSkippedRepeated = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(WriteOffloadWireSize + 8)..]);
        }
        CacheLayout? layout = null;
        if (bytes.Length >= LayoutWireSize)
        {
            var v = new ulong[6];
            for (var i = 0; i < v.Length; i++)
                v[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RepeatedPageWireSize + i * 8)..]);
            layout = new(v[0], v[1], v[2], v[3], v[4], v[5]);
        }
        ulong? copyFlags = bytes.Length >= CopyFlagsWireSize ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[LayoutWireSize..]) : null;
        var readRecall = bytes.Length >= ReadRecallWireSize
            ? new CacheReadRecall(BinaryPrimitives.ReadUInt64LittleEndian(bytes[CopyFlagsWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(CopyFlagsWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(CopyFlagsWireSize + 16)..]))
            : null;
        var stagedReads = bytes.Length >= StagedReadWireSize
            ? new CacheStagedReads(BinaryPrimitives.ReadUInt64LittleEndian(bytes[ReadRecallWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(ReadRecallWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(ReadRecallWireSize + 16)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(ReadRecallWireSize + 24)..]))
            : null;
        var ramReadQueue = bytes.Length >= RamReadQueueWireSize
            ? new CacheRamReadQueue(BinaryPrimitives.ReadUInt64LittleEndian(bytes[StagedReadWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StagedReadWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StagedReadWireSize + 16)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StagedReadWireSize + 24)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StagedReadWireSize + 32)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StagedReadWireSize + 40)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StagedReadWireSize + 48)..]))
            : null;
        if (ramReadQueue?.Mode > 2) throw new InvalidDataException("Invalid RAM read queue mode.");
        var callerRouting = bytes.Length >= CallerRoutingWireSize
            ? new CacheCallerRouting(BinaryPrimitives.ReadUInt64LittleEndian(bytes[RamReadQueueWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 16)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 24)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 32)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 40)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 48)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 56)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(RamReadQueueWireSize + 64)..]))
            : null;
        if (callerRouting?.Backoff > 256) throw new InvalidDataException("Invalid caller routing backoff.");
        var drainPriority = bytes.Length >= DrainPriorityWireSize
            ? new CacheDrainPriority(BinaryPrimitives.ReadUInt64LittleEndian(bytes[CallerRoutingWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(CallerRoutingWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(CallerRoutingWireSize + 16)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(CallerRoutingWireSize + 24)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(CallerRoutingWireSize + 32)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(CallerRoutingWireSize + 40)..]))
            : null;
        if (drainPriority is { ReadAware: > 8 } or { TrimMode: > 7 }) throw new InvalidDataException("Invalid read-aware limit or TRIM mode.");
        var strictBacklog = bytes.Length >= StrictBacklogWireSize
            ? new CacheStrictBacklog(BinaryPrimitives.ReadUInt64LittleEndian(bytes[DrainPriorityWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(DrainPriorityWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(DrainPriorityWireSize + 16)..]))
            : null;
        if (strictBacklog is { Limit: > 0 and < 256 }) throw new InvalidDataException("Invalid Strict backlog limit.");
        var flushOrder = bytes.Length >= FlushOrderWireSize
            ? new CacheFlushOrder(BinaryPrimitives.ReadUInt64LittleEndian(bytes[StrictBacklogWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 16)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 24)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 32)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 40)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 48)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 56)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(StrictBacklogWireSize + 64)..]))
            : null;
        var writeThroughGroups = bytes.Length >= WriteThroughGroupsWireSize
            ? new CacheWriteThroughGroups(BinaryPrimitives.ReadUInt64LittleEndian(bytes[FlushOrderWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(FlushOrderWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(FlushOrderWireSize + 16)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(FlushOrderWireSize + 24)..]))
            : null;
        CachePagingOrder? pagingOrder = null;
        if (bytes.Length >= PagingOrderWireSize)
        {
            var fields = new ulong[13];
            for (var i = 0; i < fields.Length; ++i)
                fields[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(WriteThroughGroupsWireSize + 8 * i)..]);
            if (fields[7] > SpecialRangeMap.MaxRanges || fields[8] > 10)
                throw new InvalidDataException("Invalid safe paging-range state.");
            pagingOrder = new(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5],
                fields[6], fields[7], fields[8], fields[9], fields[10], fields[11], fields[12]);
        }
        CacheOrderedTrims? orderedTrims = null;
        if (bytes.Length >= OrderedTrimWireSize)
        {
            var fields = new ulong[6];
            for (var i = 0; i < fields.Length; ++i)
                fields[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingOrderWireSize + 8 * i)..]);
            orderedTrims = new(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5]);
            // One snapshot under the cache lock; Sent + Dropped + Pending == Queued is a quiescent check for scenarios.
            if (orderedTrims.Failures > orderedTrims.Sent || orderedTrims.Sent + orderedTrims.Dropped > orderedTrims.Queued ||
                orderedTrims.Pending > orderedTrims.Queued)
                throw new InvalidDataException("Inconsistent ordered TRIM counters.");
        }
        CacheOrderedFlushes? orderedFlushes = null;
        if (bytes.Length >= OrderedFlushWireSize)
        {
            orderedFlushes = new(BinaryPrimitives.ReadUInt64LittleEndian(bytes[OrderedTrimWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(OrderedTrimWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(OrderedTrimWireSize + 16)..]));
            // At most QcOrderedFlushMax wait at once, each counted when it was offloaded.
            if (orderedFlushes.Pending > orderedFlushes.Offloaded || orderedFlushes.Pending > 4)
                throw new InvalidDataException("Inconsistent ordered flush counters.");
        }
        CachePageFileGrowth? pageFileGrowth = null;
        if (bytes.Length >= PageFileGrowthWireSize)
        {
            var fields = new ulong[6];
            for (var i = 0; i < fields.Length; ++i)
                fields[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(OrderedFlushWireSize + 8 * i)..]);
            pageFileGrowth = new(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5]);
            // At most QcPagingLearnMax wait at once, each counted when it was offloaded; an action is 32 bits.
            if (pageFileGrowth.LearnPending > pageFileGrowth.LearnOffloaded || pageFileGrowth.LearnPending > 32 ||
                pageFileGrowth.LastBarrierAction > uint.MaxValue)
                throw new InvalidDataException("Inconsistent page-file growth counters.");
        }
        CacheSnapshotPreparations? snapshotPreparations = null;
        if (bytes.Length >= SnapshotPreparationWireSize)
        {
            snapshotPreparations = new(BinaryPrimitives.ReadUInt64LittleEndian(bytes[PageFileGrowthWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PageFileGrowthWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PageFileGrowthWireSize + 16)..]));
            // At most QcOrderedFlushMax wait at once, each counted when it was offloaded.
            if (snapshotPreparations.Pending > snapshotPreparations.Offloaded || snapshotPreparations.Pending > 4)
                throw new InvalidDataException("Inconsistent snapshot preparation counters.");
        }
        CachePowerRequests? powerRequests = null;
        if (bytes.Length >= PowerRequestWireSize)
        {
            var fields = new ulong[5];
            for (var i = 0; i < fields.Length; ++i)
                fields[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(SnapshotPreparationWireSize + 8 * i)..]);
            powerRequests = new(fields[0], fields[1], fields[2], fields[3], fields[4]);
            // One snapshot under the cache lock: each failure was first counted as a power barrier (V1 PowerBarriers),
            // and the last request's fields are set with the count that includes it. Its state and status are 32 bits.
            if (powerRequests.BarrierFailures > values[7] || powerRequests.LastState > uint.MaxValue ||
                powerRequests.LastStatus > uint.MaxValue ||
                (powerRequests.Forwarded == 0 && (powerRequests.LastState != 0 || powerRequests.LastStatus != 0 ||
                                                  powerRequests.LastPowerDownTime != 0)))
                throw new InvalidDataException("Inconsistent device power counters.");
        }
        CachePagingClassification? pagingClassification = null;
        if (bytes.Length >= PagingClassificationWireSize)
        {
            var fields = new ulong[13];
            for (var i = 0; i < fields.Length; ++i)
                fields[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PowerRequestWireSize + 8 * i)..]);
            pagingClassification = new(new(fields[0], fields[1], fields[2], fields[3]),
                new(fields[4], fields[5], fields[6], fields[7]), fields[8], fields[9], fields[10], fields[11], fields[12]);
            // Live interlocked counters, individually atomic. The driver counts an unflagged split before its reference
            // hit and reads the hits first, so only that pair is ordered within a snapshot.
            if (pagingClassification.UnflaggedSplitReferenceHits > pagingClassification.UnflaggedSplits)
                throw new InvalidDataException("Inconsistent unflagged split counters.");
        }
        // The admission count and the four sources are individually sampled, not an atomic tuple.
        CachePagingSources? pagingAdmissionSources = bytes.Length >= PagingAdmissionSourcesWireSize
            ? new(BinaryPrimitives.ReadUInt64LittleEndian(bytes[PagingClassificationWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingClassificationWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingClassificationWireSize + 16)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingClassificationWireSize + 24)..]))
            : null;
        CacheOrderedTrimFailure? lastOrderedTrimFailure = null;
        if (bytes.Length >= OrderedTrimFailureWireSize)
        {
            var status = BinaryPrimitives.ReadUInt64LittleEndian(bytes[PagingAdmissionSourcesWireSize..]);
            var flags = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingAdmissionSourcesWireSize + 8)..]);
            var count = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingAdmissionSourcesWireSize + 16)..]);
            var firstBytes = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(PagingAdmissionSourcesWireSize + 24)..]);
            if (orderedTrims!.Failures != 0)
            {
                // !NT_SUCCESS also includes warning statuses. The driver zero-extends the original 32 bits.
                if (status is < 0x80000000 or > uint.MaxValue || flags > uint.MaxValue ||
                    count is 0 or > uint.MaxValue || firstBytes == 0)
                    throw new InvalidDataException("Invalid lower ordered TRIM failure.");
                lastOrderedTrimFailure = new(status, flags, count, firstBytes);
            }
            else if (status != 0 || flags != 0 || count != 0 || firstBytes != 0)
                throw new InvalidDataException("Lower ordered TRIM failure details without a failure.");
        }
        CachePageFileOverlap? pageFileOverlap = null;
        if (bytes.Length >= PageFileOverlapWireSize)
        {
            pageFileOverlap = new(BinaryPrimitives.ReadUInt64LittleEndian(bytes[OrderedTrimFailureWireSize..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(OrderedTrimFailureWireSize + 8)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[(OrderedTrimFailureWireSize + 16)..]));
            if (pageFileOverlap.Waited > pageFileOverlap.Writes)
                throw new InvalidDataException("Invalid page-file overlap counters.");
        }
        if (writeThroughGroups is { Available: > 1 })
            throw new InvalidDataException("Invalid write-through availability.");
        if (flushOrder is { Mode: > 2 } || flushOrder is { CurrentEpoch: 0 } or { DrainingEpoch: 0 } ||
            flushOrder is not null && flushOrder.DrainingEpoch > flushOrder.CurrentEpoch)
            throw new InvalidDataException("Invalid Fast flush-group ordering state.");
        return new(values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7], values[8])
        {
            Attribution = attribution,
            UsagePaths = usagePaths,
            UsageActivity = usageActivity,
            PagingIo = pagingIo,
            PagingProgress = pagingProgress,
            PagingRoute = pagingRoute,
            PagingOffload = pagingOffload,
            LowerSources = lowerSources,
            LabGate = labGate,
            PagingAdmission = pagingAdmission,
            LowerAllocationRetries = allocationRetries,
            PagingFileBypasses = pagingBypasses,
            ReadFills = readFills,
            PagingReadFills = pagingReadFills,
            CallerPath = callerPath,
            CopyOffloadReads = copyOffloadReads,
            CopyOffloadWrites = copyOffloadWrites,
            PagingReadsRepeatedPages = pagingRepeated,
            ReadFillsSkippedRepeatedPages = fillsSkippedRepeated,
            Layout = layout,
            CopyFlags = copyFlags,
            ReadRecall = readRecall,
            StagedReads = stagedReads,
            RamReadQueue = ramReadQueue,
            CallerRouting = callerRouting,
            DrainPriority = drainPriority,
            StrictBacklog = strictBacklog,
            FlushOrder = flushOrder,
            WriteThroughGroups = writeThroughGroups,
            PagingOrder = pagingOrder,
            OrderedTrims = orderedTrims,
            OrderedFlushes = orderedFlushes,
            PageFileGrowth = pageFileGrowth,
            SnapshotPreparations = snapshotPreparations,
            PowerRequests = powerRequests,
            PagingClassification = pagingClassification,
            PagingAdmissionSources = pagingAdmissionSources,
            LastOrderedTrimFailure = lastOrderedTrimFailure,
            PageFileOverlap = pageFileOverlap
        };
    }
}
/// <summary>Last explicit layout measurement (Measurements 0: never measured). Of the cached blocks,
/// Neighbors also have the next disk block cached; Contiguous/Reversed hold it in the next/previous
/// 4 KiB of memory. FreeChunks: 256 KiB chunks with every slot free.</summary>
public sealed record CacheLayout(ulong Measurements, ulong Blocks, ulong Neighbors, ulong Contiguous, ulong Reversed, ulong FreeChunks)
{
    public double? ContiguousShare => Neighbors == 0 ? null : (double)Contiguous / Neighbors;
}
/// <summary>Read recall (driver readrecall.h). Mode 1: a read miss whose block was used more recently than
/// the oldest used block still cached is kept as recent (Recalled); history matches that were not are Denied.
/// Mode 0: the earlier bimodal insertion (one miss in 16 kept as recent); both counters then stay unchanged.</summary>
public sealed record CacheReadRecall(ulong Mode, ulong Recalled, ulong Denied);
/// <summary>Runtime RAM read queue mode and individually atomic lifetime counters.
/// Queued/completed counts include cancelled and standard-path fallback requests.</summary>
public sealed record CacheRamReadQueue(ulong Mode, ulong Queued, ulong Completed, ulong Cancelled,
    ulong Inline, ulong QueueFull, ulong Fallback);

/// <summary>Dispatch candidates only (eligible buffer/IRQL/stack, active routing). Each
/// declined candidate has one first reason; later cache-service declines are in CallerPath.
/// Snapshots are individually atomic. Backoff is configured length, not requests remaining.</summary>
/// <summary>V25 (#16): separate pieces of unwritten data Strict holds now, the most it holds before a write that adds
/// dirty data waits (about two seconds of the drain's measured rate, at least 256; 0 in Fast mode, which has no
/// limit), and how often a write waited for it (each wait counts, like capacity waits). Pieces may exceed the limit by
/// the writes admitted before it was reached.</summary>
public sealed record CacheStrictBacklog(ulong Pieces, ulong Limit, ulong Waits);
/// <summary>V27 (#31): lab ordering mode 2. Groups finished by forced-unit-access writes without a lower flush and those
/// writes (lifetime counts), whether the lower device reported write-through support when mode 2 was selected (1; 0 for other
/// modes), and performance-counter ticks spent in group flushes while timing was on.</summary>
public sealed record CacheWriteThroughGroups(ulong Groups, ulong Writes, ulong Available, ulong FlushTicks);
/// <summary>V26: Fast write-ordering groups; Mode 1 is ordering, lab mode 2 adds forced-unit-access small groups (#31).
/// MaxSubmittedEpoch resets with the allocation or mode. Other counters are lifetime counts.</summary>
public sealed record CacheFlushOrder(ulong Mode, ulong CurrentEpoch, ulong DrainingEpoch, ulong Seals,
    ulong Flushes, ulong VersionCopies, ulong TrimWaits, ulong FlushFailures, ulong MaxSubmittedEpoch);
/// <summary>V24: read-aware drain limit and waits, TRIM flags, indexed drops, async sends and fallback sends.</summary>
public sealed record CacheDrainPriority(ulong ReadAware, ulong ReadAwareWaits, ulong TrimMode, ulong TrimLookups,
    ulong TrimAsync, ulong TrimAsyncFallbacks);
public sealed record CacheCallerRouting(ulong Backoff, ulong Candidates, ulong Controls, ulong Queued,
    ulong WorkerActive, ulong OwnerActive, ulong Offloaded, ulong BackoffRequests, ulong Probes)
{
    public CacheCallerRouting Since(CacheCallerRouting before)
    {
        if (Backoff != before.Backoff || Candidates < before.Candidates || Controls < before.Controls ||
            Queued < before.Queued || WorkerActive < before.WorkerActive || OwnerActive < before.OwnerActive ||
            Offloaded < before.Offloaded || BackoffRequests < before.BackoffRequests || Probes < before.Probes)
            throw new InvalidDataException("Caller routing mode changed or counters decreased.");
        var delta = new CacheCallerRouting(Backoff, Candidates - before.Candidates, Controls - before.Controls,
            Queued - before.Queued, WorkerActive - before.WorkerActive, OwnerActive - before.OwnerActive,
            Offloaded - before.Offloaded, BackoffRequests - before.BackoffRequests, Probes - before.Probes);
        if (checked(delta.Controls + delta.Queued + delta.WorkerActive + delta.OwnerActive + delta.Offloaded +
            delta.BackoffRequests + delta.Probes) > delta.Candidates)
            throw new InvalidDataException("Caller routing declines exceed quiescent candidates.");
        return delta;
    }
}

/// <summary>Submitted staged reads, including lower failures. CachedBytes is the valid sector overlap
/// pinned before submission, not bytes subsequently filled, completed traffic, or timing-window data.
/// Allocation failures, original/paging reads and fully cached reads are outside these counters.</summary>
public sealed record CacheStagedReads(ulong Requests, ulong Bytes, ulong MixedRequests, ulong CachedBytes)
{
    /// <summary>Difference between quiescent boundaries. Live snapshots can straddle an update;
    /// only a completed scenario window may enforce relationships between counters.</summary>
    public CacheStagedReads Since(CacheStagedReads before)
    {
        if (Requests < before.Requests || Bytes < before.Bytes || MixedRequests < before.MixedRequests || CachedBytes < before.CachedBytes)
            throw new InvalidDataException("Staged-read counters decreased; the driver/window identity changed.");
        var result = new CacheStagedReads(Requests - before.Requests, Bytes - before.Bytes,
            MixedRequests - before.MixedRequests, CachedBytes - before.CachedBytes);
        if (result.MixedRequests > result.Requests || result.CachedBytes > result.Bytes)
            throw new InvalidDataException("Staged-read boundaries do not describe a quiescent window.");
        return result;
    }
}
/// <summary>Requests served on the dispatching thread instead of the request worker.</summary>
public sealed record CacheCallerPath(ulong Reads, ulong Writes, ulong Declined);

/// <summary>V29 (plan 216), ordered Fast only: TRIMs completed to their caller when queued; their lower TRIMs sent
/// by the drain after every earlier group, and the sent ones that failed (the caller had already succeeded); queued
/// ones never sent because no request could be built at their turn; TRIMs completed without any lower TRIM because no
/// fence slot or memory was free; and those queued now, including one being sent. Lifetime counts except Pending.</summary>
public sealed record CacheOrderedTrims(ulong Queued, ulong Sent, ulong Failures, ulong Dropped, ulong Skipped, ulong Pending);
/// <summary>Lower NTSTATUS and DSM flags, range count and first range length after merging.</summary>
public sealed record CacheOrderedTrimFailure(ulong NtStatus, ulong Flags, ulong RangeCount, ulong FirstRangeBytes);
/// <summary>V37, write ordering off: page-file writes that found cached data for their own sectors that was not on the
/// disk yet (left by a file deleted before the page file grew into its place), the bytes dropped instead of being
/// written later over the page file, and those writes that waited for a lower write already issued or a read of such a
/// block. Lifetime counts.</summary>
public sealed record CachePageFileOverlap(ulong Writes, ulong DiscardedBytes, ulong Waited);
/// <summary>V30 (plan 217), ordered Fast only: explicit flushes that waited for the groups sealed before them on an
/// offload thread, leaving the request worker free; those that used the barrier because no offload entry was free; and
/// those waiting now. Lifetime counts except Pending.</summary>
public sealed record CacheOrderedFlushes(ulong Offloaded, ulong Fallbacks, ulong Pending);
/// <summary>V31 (plan 219): Windows' page-file preparation requests and data-set notifications forwarded without
/// draining (they change no stored data); the data-set action of the control behind the last other barrier (0: not a
/// data-set request); and first writes into a page-file range not yet known safe that waited for their earlier groups
/// off the request worker, those that used the barrier instead, and those waiting now. Lifetime counts except
/// LastBarrierAction and LearnPending.</summary>
public sealed record CachePageFileGrowth(ulong PreparationsForwarded, ulong NotificationsForwarded, ulong LastBarrierAction,
    ulong LearnOffloaded, ulong LearnFallbacks, ulong LearnPending);
/// <summary>V32 (plan 223), ordered Fast only: shadow-copy preparations (volsnap's prepare-for-snapshot) that waited for
/// the groups written before them on an offload thread, leaving the request worker free, and then continued to volsnap;
/// those forwarded at once because no offload entry was free or the cache was paused or faulted; and those waiting now.
/// Lifetime counts except Pending.</summary>
public sealed record CacheSnapshotPreparations(ulong Offloaded, ulong Fallbacks, ulong Pending);
/// <summary>V33 (stabilization R3): device set-power requests the request worker handled, on a routed volume not yet
/// removed (an inactive volume passes them straight down uncounted). BarrierFailures: power-downs whose drain failed (a
/// failed lower write or flush, a cache already faulted, or the volume gone) and that were still sent down; the cache then
/// stays faulted with its unwritten data in RAM and does not resume at D0. Forwarded: requests sent down whose lower
/// completion returned. LastState (1 = D0, 4 = D3) and LastStatus (the lower stack's NTSTATUS) describe the last of those;
/// LastPowerDownTime is the last power-down from the start of its drain to its lower completion, in 100 ns units.
/// Lifetime counts except the Last fields.</summary>
public sealed record CachePowerRequests(ulong BarrierFailures, ulong Forwarded, ulong LastState, ulong LastStatus,
    ulong LastPowerDownTime);
/// <summary>File-object sources at dispatch (V34, unless skipped by lab DiagnosticMode 4)
/// or for admitted paging writes (V35, counted independently at admission).
/// OwnStack: the filter's own stack location (documented). Original: the request's original file object, a field the IRP
/// reference reserves for the system (an unsplit paging request the file system passed down). MasterOriginal and
/// MasterStack: for a request the file system split into associated requests, the master request's original file object
/// or its current (the file system's) stack location. Requests without a file object are V10 NoFileObject.</summary>
public sealed record CachePagingSources(ulong OwnStack, ulong Original, ulong MasterOriginal, ulong MasterStack)
{
    public ulong Total => checked(OwnStack + Original + MasterOriginal + MasterStack);
    /// <summary>Decided through a field reserved for the system (either original file object).</summary>
    public ulong Reserved => Original + MasterOriginal;
    public CachePagingSources Since(CachePagingSources before)
    {
        if (OwnStack < before.OwnStack || Original < before.Original || MasterOriginal < before.MasterOriginal ||
            MasterStack < before.MasterStack)
            throw new InvalidDataException("Paging classification counters decreased; the driver changed.");
        return new(OwnStack - before.OwnStack, Original - before.Original, MasterOriginal - before.MasterOriginal,
            MasterStack - before.MasterStack);
    }
}
/// <summary>V34 (stabilization R11), lifetime counts. Reads and Writes: where paging requests' file objects came from.
/// NotFileObjects: paging requests whose pointer was not a file object (unknown origin, also in NoFileObject).
/// SplitRequests: paging requests that are associated requests (split by the file system). UnflaggedSplits: associated
/// reads and writes without the paging flag whose master request is paging I/O; the driver routes them as ordinary I/O
/// and never classifies them. UnflaggedSplitReferenceHits: those inside a registered reference (paging-file) extent,
/// sampled separately from paging-flagged requests. PagingFileOutsideReference: requests recognised
/// as paging-file I/O outside every registered reference extent. The map can be stale or incomplete.</summary>
public sealed record CachePagingClassification(CachePagingSources Reads, CachePagingSources Writes, ulong NotFileObjects,
    ulong SplitRequests, ulong UnflaggedSplits, ulong UnflaggedSplitReferenceHits, ulong PagingFileOutsideReference)
{
    public CachePagingClassification Since(CachePagingClassification before)
    {
        if (NotFileObjects < before.NotFileObjects || SplitRequests < before.SplitRequests ||
            UnflaggedSplits < before.UnflaggedSplits || UnflaggedSplitReferenceHits < before.UnflaggedSplitReferenceHits ||
            PagingFileOutsideReference < before.PagingFileOutsideReference)
            throw new InvalidDataException("Paging classification counters decreased; the driver changed.");
        return new(Reads.Since(before.Reads), Writes.Since(before.Writes), NotFileObjects - before.NotFileObjects,
            SplitRequests - before.SplitRequests, UnflaggedSplits - before.UnflaggedSplits,
            UnflaggedSplitReferenceHits - before.UnflaggedSplitReferenceHits,
            PagingFileOutsideReference - before.PagingFileOutsideReference);
    }
}
/// <summary>V28. Presence is the loaded driver's system-volume ordering capability. Clears counts invalidations; since
/// plan 220 an overlapping write or TRIM removes only its part of the set (a full clear only on lifecycle events or when a
/// split does not fit). Last clear reason:
/// 0 none, 1 enable, 2 disable, 3 allocation, 4 mode, 5 usage, 6 removal, 7 cached write,
/// 8 other direct write, 9 TRIM, 10 seed replacement. Classification counters count writes only.</summary>
public sealed record CachePagingOrder(ulong Bypasses, ulong BypassBytes, ulong LearnBarriers,
    ulong UnidentifiedDirectBarriers, ulong OverlapFound, ulong TableFull, ulong Clears,
    ulong SafeRanges, ulong LastClearReason, ulong PagingFileWrites, ulong NoFileObjectWrites,
    ulong HighIrqlWrites, ulong SeedSequence);
