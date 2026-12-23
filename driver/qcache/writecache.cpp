// SPDX-License-Identifier: MIT
// Serialized block cache: dirty FIFO, clean write/read LRUs and a single versioned index.
#include "writecache.h"
#include <ntddstor.h>
#include <ntdddisk.h>
#include <ntddscsi.h>
#include "observation.h"
#include "sectorcoverage.h"
#include "readrecall.h"
#include "cacheallocation.h"
#include "../shared/lockedpages.h"
#include "../shared/memorybudget.h"
static constexpr ULONG Chunk = 4096, SlabBytes = 262144, SlotsPerSlab = SlabBytes / Chunk, Tag = 'wCCQ';
static constexpr ULONG NoSlot = MAXULONG;
static constexpr ULONG MaxBatchBytes = 2 * 1024 * 1024; // Ceiling and default since plan 164.
static QC_MEMORY_BUDGET SharedMemoryBudget{};
static volatile LONG64 NextInstance;
// One cache or RAM disk holds at most 128 GiB. The shared limit leaves room for the bookkeeping of one that large.
static constexpr ULONGLONG MaxCacheBytes = 128ULL << 30, MaxSharedBytes = MaxCacheBytes + (1ULL << 30);
static ULONGLONG MemoryLimit()
{
    auto ranges = MmGetPhysicalMemoryRangesEx2(nullptr, 0);
    if (!ranges)
        return 0;
    ULONGLONG total = 0;
    for (auto r = ranges; r->NumberOfBytes.QuadPart; ++r)
        total += r->NumberOfBytes.QuadPart;
    ExFreePool(ranges);
    return min(MaxSharedBytes, total / 4 * 3);
}
QC_MEMORY_BUDGET* QcSharedMemoryBudget() { return &SharedMemoryBudget; }
void QcInitializeMemoryBudget()
{
    InterlockedExchange64(&SharedMemoryBudget.LimitBytes, static_cast<LONG64>(MemoryLimit()));
}

static ULONGLONG NowMs()
{
    return KeQueryInterruptTime() / 10000;
}
void QcCacheForegroundReadDone(QC_CACHE* c)
{
    InterlockedExchange64(&c->LastForegroundReadMs, static_cast<LONG64>(NowMs()));
    InterlockedDecrement(&c->ForegroundReads);
}
#include "cacheblocks.inl"
static void PagingReader(PVOID context);
struct QC_PAGING_READ;
static NTSTATUS RunAsyncTrim(QC_CACHE* c, const QC_PAGING_READ* entry);
static NTSTATUS RunOrderedFlush(QC_CACHE* c, const QC_PAGING_READ* entry);
static void RunSnapshotPreparation(QC_CACHE* c, const QC_PAGING_READ* entry);
static NTSTATUS SendQueuedTrim(QC_CACHE* c, const DEVICE_DATA_SET_RANGE* ranges, ULONG count, ULONG flags, bool* sent);
static void FinishAsyncTrim(QC_CACHE* c, ULONG fence, NTSTATUS status, bool sent = true);
static bool TrimsOverlap(QC_CACHE* c, LONGLONG first, LONGLONG end);
static bool RangesOverlap(const QC_SPECIAL_RANGE* ranges, ULONG count, LONGLONG first, LONGLONG end);
#if QCACHE_LAB_CONTROLS
// Lab gate evidence: store the next per-disk sequence once. Returns true if set.
static bool RecordLabSequence(QC_CACHE* c, volatile LONG64* field)
{
    return InterlockedCompareExchange64(field, InterlockedIncrement64(&c->LabSequence), 0) == 0;
}
static bool LabGateOverlaps(QC_CACHE* c, LONGLONG first, LONGLONG end)
{
    return c->LabGateState != QcLabGateOff && first < c->LabGateEnd && end > c->LabGateStart;
}
#endif
static ULONGLONG Tick()
{
    return KeQueryPerformanceCounter(nullptr).QuadPart;
}
static void AcquireCache(QC_CACHE* c)
{
    const auto start = c->Timing ? Tick() : 0;
    KeEnterCriticalRegion();
    ExAcquirePushLockExclusiveEx(&c->Mutex, EX_DEFAULT_PUSH_LOCK_FLAGS);
    c->LockStarted = c->Timing ? Tick() : 0;
    if (start && c->LockStarted)
    {
        const auto wait = c->LockStarted - start;
        ++c->Performance.LockAcquires;
        c->Performance.LockWaitTicks += wait;
        c->Performance.MaxLockWaitTicks = max(c->Performance.MaxLockWaitTicks, wait);
    }
}
static void ReleaseCache(QC_CACHE* c)
{
    if (c->LockStarted)
    {
        auto held = Tick() - c->LockStarted;
        c->Performance.LockHoldTicks += held;
        c->Performance.MaxLockHoldTicks = max(c->Performance.MaxLockHoldTicks, held);
    }
    ExReleasePushLockExclusiveEx(&c->Mutex, EX_DEFAULT_PUSH_LOCK_FLAGS);
    KeLeaveCriticalRegion();
}
// Mutex held on every safe-set access. Clearing does not allocate or wait.
static void AdvanceSafeMutation(QC_CACHE* c)
{
    // Saturation refuses future seeds rather than reusing an old token.
    if (c->Diagnostics.SafeMutationSequence != MAXULONGLONG) ++c->Diagnostics.SafeMutationSequence;
}
static void ClearSafePaging(QC_CACHE* c, QC_SAFE_CLEAR_REASON reason)
{
    AdvanceSafeMutation(c);
    if (c->SafePaging.Count)
    {
        ++c->Diagnostics.SafeRangeClears;
        c->Diagnostics.SafeRangeLastClearReason = reason;
        c->SafePaging.Count = 0;
        c->SafePaging.Low = c->SafePaging.High = 0;
    }
}
// A cached write, another direct write or a TRIM over safe page-file clusters means they are no longer the page
// file's. Since plan 220 only that part stops being safe: a page-file shrink TRIMs the clusters it gives up, and
// clearing the whole set made every later page-out wait for the whole backlog (#32). Counted as a clear.
static void InvalidateSafePaging(QC_CACHE* c, LONGLONG first, LONGLONG end, QC_SAFE_CLEAR_REASON reason)
{
    if (!c->FlushOrderMode && !c->SafePaging.Count) return;
    AdvanceSafeMutation(c);
    if (!QcSafePagingOverlaps(c->SafePaging, first, end)) return;
    if (!QcSafePagingRemove(c->SafePaging, first, end))
    {
        ClearSafePaging(c, reason); // A split would not fit: fail closed.
        return;
    }
    ++c->Diagnostics.SafeRangeClears;
    c->Diagnostics.SafeRangeLastClearReason = reason;
}
static void WakeDrainers(QC_CACHE* c)
{
    // NotificationEvent is level-triggered. Re-signalling an already-set event
    // adds scheduler work without waking any additional waiter.
    if (!KeReadStateEvent(&c->Wake))
    {
        ++c->Performance.WakeSignals;
        KeSetEvent(&c->Wake, IO_NO_INCREMENT, FALSE);
    }
}
// Caller holds Mutex. Dispatch can read the small coherent snapshot at DISPATCH_LEVEL.
static void Publish(QC_CACHE* c)
{
    c->State.Version = 1;
    c->State.Size = sizeof(QC_STATE);
    c->State.Flags = (c->Enabled ? 1UL : 0UL) | (!NT_SUCCESS(c->State.LastError) ? 2UL : 0UL) |
                     (c->Suspended ? 4UL : 0UL) | (c->Barrier ? 8UL : 0UL) | (c->Gone ? 16UL : 0UL) |
                     (c->UnsafeDefer ? 32UL : 0UL) | 64UL | 128UL | 256UL | 1024UL |
                     2048UL | 4096UL | // 4096: Deferred policy and one-hour age support.
                     QcStateVariant;   // R12: QcStateDistribution on a Distribution build.
    c->State.OccupiedSlots = c->Count;
    KIRQL irql;
    KeAcquireSpinLock(&c->SnapshotLock, &irql);
    c->Snapshot = c->State;
    c->ExtendedSnapshot.Base = c->State;
    c->ExtendedSnapshot.Base.Version = 2;
    c->ExtendedSnapshot.Base.Size = sizeof(QC_STATE_V2);
    c->ExtendedSnapshot.DiscardedBytes = c->DiscardedBytes;
    c->ExtendedSnapshot.LowerWrites = c->LowerWrites;
    c->ExtendedSnapshot.BatchedWrites = c->BatchedWrites;
    c->ExtendedSnapshot.TrimRequests = c->TrimRequests;
    c->ReadWriteSnapshot.Base = c->ExtendedSnapshot;
    c->ReadWriteSnapshot.Base.Base.Version = 3;
    c->ReadWriteSnapshot.Base.Base.Size = sizeof(QC_STATE_V3);
    c->ReadWriteSnapshot.Options = c->Options;
    c->ReadWriteSnapshot.CleanReadBytes = c->CleanValidBytes[1];
    c->ReadWriteSnapshot.CleanWriteBytes = c->CleanValidBytes[0];
    c->ReadWriteSnapshot.ReadHitBytes = c->ReadHitBytes;
    c->ReadWriteSnapshot.ReadMissBytes = c->ReadMissBytes;
    c->ReadWriteSnapshot.Evictions = c->Evictions;
    c->ReadWriteSnapshot.OldestDirtyMs = c->Head == NoSlot ? 0 : NowMs() - c->Slots[c->Head].DirtySince;
    c->ReadWriteSnapshot.Generation = c->Generation;
    c->ReadWriteSnapshot.Instance = c->Instance;
    c->ReadWriteSnapshot.GlobalLimitBytes = QcMemoryLimit(&SharedMemoryBudget);
    c->ReadWriteSnapshot.GlobalReservedBytes = QcReservedMemory(&SharedMemoryBudget);
    c->Diagnostics.Version = 6;
    c->Diagnostics.Size = sizeof(QC_DIAGNOSTICS);
    c->Diagnostics.StrictPieces = c->StrictPieces;
    c->Diagnostics.StrictPieceLimit = c->UnsafeDefer ? 0 : QcStrictPieceLimit(c->PiecesPerSecond);
    c->Diagnostics.FlushOrderMode = c->FlushOrderMode;
    c->Diagnostics.WriteEpoch = c->WriteEpoch;
    c->Diagnostics.DrainEpoch = c->DrainEpoch;
    c->Diagnostics.SafeRangeCount = c->SafePaging.Count;
    c->Diagnostics.OrderedTrimsPending = c->QueuedTrims;
    c->Diagnostics.OrderedFlushesPending = c->OrderedFlushes;
    c->Diagnostics.PagingLearnPending = c->PagingLearners;
    c->Diagnostics.SnapshotPreparationsPending = c->SnapshotPreparations;
    // V35 is sampled live. Publish V36 only when its V29 count changes, under the same snapshot lock.
    if (c->Diagnostics.OrderedTrimFailures != c->DiagnosticsSnapshot.OrderedTrimFailures)
        c->DiagnosticsSnapshot.LastOrderedTrimFailure = c->Diagnostics.LastOrderedTrimFailure;
    c->DiagnosticsSnapshot.PageFileOverlaps = c->Diagnostics.PageFileOverlaps; // V37
    c->DiagnosticsSnapshot.PageFileDiscardedBytes = c->Diagnostics.PageFileDiscardedBytes;
    c->DiagnosticsSnapshot.PageFileOverlapWaits = c->Diagnostics.PageFileOverlapWaits;
    RtlCopyMemory(&c->DiagnosticsSnapshot, &c->Diagnostics, QcDiagnosticsV34Size);
    c->Performance.Version = 5;
    c->Performance.Size = sizeof(QC_PERFORMANCE);
    c->Performance.TimingEnabled = c->Timing != 0;
    c->PerformanceSnapshot = c->Performance;
    KeReleaseSpinLock(&c->SnapshotLock, irql);
}
void QcCacheSnapshot(QC_CACHE* c, QC_STATE* output)
{
    KIRQL irql;
    KeAcquireSpinLock(&c->SnapshotLock, &irql);
    *output = c->Snapshot;
    KeReleaseSpinLock(&c->SnapshotLock, irql);
}
void QcCacheSnapshotV2(QC_CACHE* c, QC_STATE_V2* output)
{
    KIRQL irql;
    KeAcquireSpinLock(&c->SnapshotLock, &irql);
    *output = c->ExtendedSnapshot;
    KeReleaseSpinLock(&c->SnapshotLock, irql);
}
void QcCacheSnapshotV3(QC_CACHE* c, QC_STATE_V3* output)
{
    KIRQL irql;
    KeAcquireSpinLock(&c->SnapshotLock, &irql);
    *output = c->ReadWriteSnapshot;
    output->GlobalReservedBytes = QcReservedMemory(&SharedMemoryBudget);
    output->GlobalLimitBytes = QcMemoryLimit(&SharedMemoryBudget);
    KeReleaseSpinLock(&c->SnapshotLock, irql);
}
void QcCacheDiagnostics(QC_CACHE* c, QC_DIAGNOSTICS* output)
{
    KIRQL irql;
    KeAcquireSpinLock(&c->SnapshotLock, &irql);
    *output = c->DiagnosticsSnapshot;
    output->LowerGeneratedWrites = InterlockedCompareExchange64(&c->LowerGeneratedWrites, 0, 0);
    output->LowerAllocationRetries = InterlockedCompareExchange64(&c->LowerAllocationRetries, 0, 0);
    output->PagingFileBypasses = InterlockedCompareExchange64(&c->PagingFileBypasses, 0, 0);
    output->PagingFileWriteRequests = InterlockedCompareExchange64(&c->PagingFileWriteRequests, 0, 0);
    output->PagingWriteNoFileObject = InterlockedCompareExchange64(&c->PagingWriteNoFileObject, 0, 0);
    output->PagingWriteHighIrql = InterlockedCompareExchange64(&c->PagingWriteHighIrql, 0, 0);
    output->ReadFills = InterlockedCompareExchange64(&c->ReadFills, 0, 0);
    output->PagingReadFills = InterlockedCompareExchange64(&c->PagingReadFills, 0, 0);
    output->CallerPathReads = InterlockedCompareExchange64(&c->CallerPathReads, 0, 0);
    output->CallerPathWrites = InterlockedCompareExchange64(&c->CallerPathWrites, 0, 0);
    output->CallerPathDeclined = InterlockedCompareExchange64(&c->CallerPathDeclined, 0, 0);
    output->CopyOffloadReads = InterlockedCompareExchange64(&c->CopyOffloadReads, 0, 0);
    output->CopyOffloadWrites = InterlockedCompareExchange64(&c->CopyOffloadWrites, 0, 0);
    output->PagingReadsRepeatedPages = InterlockedCompareExchange64(&c->PagingReadsRepeatedPages, 0, 0);
    output->ReadFillsSkippedRepeatedPages = InterlockedCompareExchange64(&c->ReadFillsSkippedRepeatedPages, 0, 0);
    output->LayoutMeasurements = c->LayoutMeasurements;
    output->LayoutBlocks = c->LayoutBlocks;
    output->LayoutNeighbors = c->LayoutNeighbors;
    output->LayoutContiguous = c->LayoutContiguous;
    output->LayoutReversed = c->LayoutReversed;
    output->LayoutFreeChunks = c->LayoutFreeChunks;
    output->CopyFlags = static_cast<ULONG>(InterlockedCompareExchange(&c->CopyFlags, 0, 0));
    output->ReadRecall = static_cast<ULONG>(InterlockedCompareExchange(&c->ReadRecall, 0, 0));
    output->RecalledFills = InterlockedCompareExchange64(&c->RecalledFills, 0, 0);
    output->RecallDenied = InterlockedCompareExchange64(&c->RecallDenied, 0, 0);
    output->StagedReadRequests = InterlockedCompareExchange64(&c->StagedReadRequests, 0, 0);
    output->StagedReadBytes = InterlockedCompareExchange64(&c->StagedReadBytes, 0, 0);
    output->MixedStagedReads = InterlockedCompareExchange64(&c->MixedStagedReads, 0, 0);
    output->StagedReadCachedBytes = InterlockedCompareExchange64(&c->StagedReadCachedBytes, 0, 0);
    // V22 prefix is retained for ABI compatibility; the rejected queue has no engine.
    output->RamReadQueueMode = output->RamReadQueued = output->RamReadCompleted = output->RamReadCancelled = 0;
    output->RamReadInline = output->RamReadQueueFull = output->RamReadFallback = 0;
    output->CallerBackoff = static_cast<ULONG>(InterlockedCompareExchange(&c->CallerBackoff, 0, 0));
    output->CallerCandidates = InterlockedCompareExchange64(&c->CallerCandidates, 0, 0);
    output->CallerControls = InterlockedCompareExchange64(&c->CallerControls, 0, 0);
    output->CallerQueued = InterlockedCompareExchange64(&c->CallerQueued, 0, 0);
    output->CallerWorkerActive = InterlockedCompareExchange64(&c->CallerWorkerActive, 0, 0);
    output->CallerOwnerActive = InterlockedCompareExchange64(&c->CallerOwnerActive, 0, 0);
    output->CallerOffloaded = InterlockedCompareExchange64(&c->CallerOffloaded, 0, 0);
    output->ReadAware = static_cast<ULONG>(InterlockedCompareExchange(&c->ReadAware, 0, 0));
    output->ReadAwareWaits = InterlockedCompareExchange64(&c->ReadAwareWaits, 0, 0);
    output->TrimMode = static_cast<ULONG>(InterlockedCompareExchange(&c->TrimMode, 0, 0));
    output->TrimLookups = InterlockedCompareExchange64(&c->TrimLookups, 0, 0);
    output->TrimAsync = InterlockedCompareExchange64(&c->TrimAsync, 0, 0);
    output->TrimAsyncFallbacks = InterlockedCompareExchange64(&c->TrimAsyncFallbacks, 0, 0);
    output->CallerBackoffRequests = InterlockedCompareExchange64(&c->CallerBackoffRequests, 0, 0);
    output->CallerProbes = InterlockedCompareExchange64(&c->CallerProbes, 0, 0);
    output->LowerForwardedWrites = InterlockedCompareExchange64(&c->LowerForwardedWrites, 0, 0);
    output->LowerPagingForwardedWrites = InterlockedCompareExchange64(&c->LowerPagingForwardedWrites, 0, 0);
    output->LowerPagingForwardedReads = InterlockedCompareExchange64(&c->LowerPagingForwardedReads, 0, 0);
    output->LowerOtherReads = InterlockedCompareExchange64(&c->LowerOtherReads, 0, 0);
    output->LowerReadAttempts = InterlockedCompareExchange64(&c->LowerReadAttempts, 0, 0);
    output->LowerWriteAttempts = InterlockedCompareExchange64(&c->LowerWriteAttempts, 0, 0);
    output->LowerFlushAttempts = InterlockedCompareExchange64(&c->LowerFlushAttempts, 0, 0);
    output->PagingUsagePaths = InterlockedCompareExchange(&c->PagingUsageCount, 0, 0);
    output->HibernationUsagePaths = InterlockedCompareExchange(&c->HibernationUsageCount, 0, 0);
    output->DumpUsagePaths = InterlockedCompareExchange(&c->DumpUsageCount, 0, 0);
    for (ULONG index = 0; index < 3; ++index)
    {
        output->UsageInRequests[index] = InterlockedCompareExchange64(&c->UsageInRequests[index], 0, 0);
        output->UsageOutRequests[index] = InterlockedCompareExchange64(&c->UsageOutRequests[index], 0, 0);
        output->UsageInSuccesses[index] = InterlockedCompareExchange64(&c->UsageInSuccesses[index], 0, 0);
        output->UsageOutSuccesses[index] = InterlockedCompareExchange64(&c->UsageOutSuccesses[index], 0, 0);
        output->UsageInFailures[index] = InterlockedCompareExchange64(&c->UsageInFailures[index], 0, 0);
        output->UsageOutFailures[index] = InterlockedCompareExchange64(&c->UsageOutFailures[index], 0, 0);
        output->UsageLastProcessId[index] = InterlockedCompareExchange64(&c->UsageLastProcessId[index], 0, 0);
    }
    output->PagingReadRequests = InterlockedCompareExchange64(&c->PagingReadRequests, 0, 0);
    output->PagingReadBytes = InterlockedCompareExchange64(&c->PagingReadBytes, 0, 0);
    output->PagingWriteRequests = InterlockedCompareExchange64(&c->PagingWriteRequests, 0, 0);
    output->PagingWriteBytes = InterlockedCompareExchange64(&c->PagingWriteBytes, 0, 0);
    output->PagingLastMajor = InterlockedCompareExchange64(&c->PagingLastMajor, 0, 0);
    output->PagingLastFlags = InterlockedCompareExchange64(&c->PagingLastFlags, 0, 0);
    output->PagingLastOffset = InterlockedCompareExchange64(&c->PagingLastOffset, 0, 0);
    output->PagingLastLength = InterlockedCompareExchange64(&c->PagingLastLength, 0, 0);
    output->PagingLastProcessId = InterlockedCompareExchange64(&c->PagingLastProcessId, 0, 0);
    output->PagingMapFailures = InterlockedCompareExchange64(&c->PagingMapFailures, 0, 0);
    output->PagingCapacityWaits = InterlockedCompareExchange64(&c->PagingCapacityWaits, 0, 0);
    output->PagingServicedReadMisses = InterlockedCompareExchange64(&c->PagingServicedReadMisses, 0, 0);
    output->PagingReservedBytes = 0; // Paging data is ordered but never admitted to RAM.
    output->PagingMaxReadLength = InterlockedCompareExchange64(&c->PagingMaxReadLength, 0, 0);
    output->PagingMaxWriteLength = InterlockedCompareExchange64(&c->PagingMaxWriteLength, 0, 0);
    // Outcomes are read before requests: each request is counted before its
    // outcome, so a concurrently completing paging read cannot make a snapshot
    // report more outcomes than requests.
    output->PagingRoutedReadCompletions = InterlockedCompareExchange64(&c->PagingRoutedReadCompletions, 0, 0);
    output->PagingRoutedReadFailures = InterlockedCompareExchange64(&c->PagingRoutedReadFailures, 0, 0);
    output->PagingRoutedReadRequests = InterlockedCompareExchange64(&c->PagingRoutedReadRequests, 0, 0);
    output->PagingRoutedWriteCompletions = InterlockedCompareExchange64(&c->PagingRoutedWriteCompletions, 0, 0);
    output->PagingRoutedWriteFailures = InterlockedCompareExchange64(&c->PagingRoutedWriteFailures, 0, 0);
    output->PagingRoutedWriteRequests = InterlockedCompareExchange64(&c->PagingRoutedWriteRequests, 0, 0);
    output->PagingOverlapWaits = InterlockedCompareExchange64(&c->PagingOverlapWaits, 0, 0);
    output->PagingOffloadCompletions = InterlockedCompareExchange64(&c->PagingOffloadCompletions, 0, 0);
    output->PagingOffloadFailures = InterlockedCompareExchange64(&c->PagingOffloadFailures, 0, 0);
    output->PagingOffloadedReads = InterlockedCompareExchange64(&c->PagingOffloadedReads, 0, 0);
    output->PagingOffloadWriteWaits = InterlockedCompareExchange64(&c->PagingOffloadWriteWaits, 0, 0);
    output->PagingOffloadIdleWaits = InterlockedCompareExchange64(&c->PagingOffloadIdleWaits, 0, 0);
    output->PagingOffloadMaxQueued = InterlockedCompareExchange64(&c->PagingOffloadMaxQueued, 0, 0);
#if QCACHE_LAB_CONTROLS
    output->LabGateState = c->LabGateState;
    output->LabGateHits = InterlockedCompareExchange64(&c->LabGateHits, 0, 0);
    output->LabGateOldSubmitSeq = InterlockedCompareExchange64(&c->LabGateOldSubmitSeq, 0, 0);
    output->LabGateOldLowerDoneSeq = InterlockedCompareExchange64(&c->LabGateOldLowerDoneSeq, 0, 0);
    output->LabGateOldRetireSeq = InterlockedCompareExchange64(&c->LabGateOldRetireSeq, 0, 0);
    output->LabGateDirectWaitSeq = InterlockedCompareExchange64(&c->LabGateDirectWaitSeq, 0, 0);
    output->LabGateDirectSubmitSeq = InterlockedCompareExchange64(&c->LabGateDirectSubmitSeq, 0, 0);
    output->LabGateDirectDoneSeq = InterlockedCompareExchange64(&c->LabGateDirectDoneSeq, 0, 0);
#endif
    output->PagingAdmittedWrites = InterlockedCompareExchange64(&c->PagingAdmittedWrites, 0, 0);
    output->PagingAdmittedBytes = InterlockedCompareExchange64(&c->PagingAdmittedBytes, 0, 0);
    output->PagingDirectWrites = InterlockedCompareExchange64(&c->PagingDirectWrites, 0, 0);
    output->PagingFileRequests = InterlockedCompareExchange64(&c->PagingFileRequests, 0, 0);
    output->PagingNoFileObject = InterlockedCompareExchange64(&c->PagingNoFileObject, 0, 0);
    output->PagingHighIrql = InterlockedCompareExchange64(&c->PagingHighIrql, 0, 0);
    output->PagingReferenceMisses = InterlockedCompareExchange64(&c->PagingReferenceMisses, 0, 0);
    output->ForceDirectRanges = c->ForceDirectCount;
    output->ReferenceRanges = c->ReferenceCount;
    for (ULONG index = 0; index < QcPagingSources; ++index)
    {
        output->PagingReadSources[index] = InterlockedCompareExchange64(&c->PagingReadSources[index], 0, 0);
        output->PagingWriteSources[index] = InterlockedCompareExchange64(&c->PagingWriteSources[index], 0, 0);
        output->PagingAdmissionSources[index] = InterlockedCompareExchange64(&c->PagingAdmissionSources[index], 0, 0);
    }
    output->PagingNotFileObjects = InterlockedCompareExchange64(&c->PagingNotFileObjects, 0, 0);
    output->PagingSplitRequests = InterlockedCompareExchange64(&c->PagingSplitRequests, 0, 0);
    // Hits before splits: RecordUnflaggedSplit counts the split first, so a snapshot never shows more hits.
    output->UnflaggedSplitReferenceHits = InterlockedCompareExchange64(&c->UnflaggedSplitReferenceHits, 0, 0);
    output->UnflaggedPagingSplits = InterlockedCompareExchange64(&c->UnflaggedPagingSplits, 0, 0);
    output->PagingFileOutsideReference = InterlockedCompareExchange64(&c->PagingFileOutsideReference, 0, 0);
    KeReleaseSpinLock(&c->SnapshotLock, irql);
}
static void RecordMaximum(volatile LONG64* target, ULONG value)
{
    auto current = InterlockedCompareExchange64(target, 0, 0);
    while (static_cast<ULONGLONG>(current) < value)
    {
        auto observed = InterlockedCompareExchange64(target, value, current);
        if (observed == current)
            return;
        current = observed;
    }
}
// T085, stabilization R11. The file object a paging request belongs to, or nullptr: unknown origin, which is never
// admitted to RAM or kept and takes the ordered direct path (ApplicationPaging, DirectWrite). The first source found
// wins; *source receives its QcPagingSource, or QcPagingSourceNone / QcPagingSourceNotFile. KNOWN_ISSUES ("Paging
// recognition reads a field Windows reserves") has the per-shape table and the evidence still needed.
// 1. This filter's own stack location (IO_STACK_LOCATION.FileObject, documented). File systems leave it empty in the
//    paging requests they send to the volume (plan-42 VM evidence; the WDK FastFAT sample never sets it).
// 2. The request's Tail.Overlay.OriginalFileObject, which the IRP reference reserves for the system. A paging request
//    built by the memory or cache manager carries its file there and in the file system's stack location, and a file
//    system passes it down unsplit for a single run. No documented field gives a driver below the file system that
//    file, and no range map replaces it (a page file grows at run time): without it every buffered and mapped write
//    would take the direct path (T085: 0 of 256 MiB admitted). V34 counts dispatch lookups and V35 counts admitted writes. A
//    request a driver builds itself has it zero (IoAllocateIrp initializes the packet): unknown origin.
// 3. A request the file system split (IRP_ASSOCIATED_IRP, a documented flag, and the documented
//    AssociatedIrp.MasterIrp): the master's original file object, else the master's current stack location, which is
//    the file system's own while the master waits for its associated requests. The I/O manager, or a file system that
//    intercepts their completion, completes the master only after all its associated requests have completed
//    (IoMakeAssociatedIrp), so the master stays allocated while this request is outstanding here. Its CurrentLocation
//    is 1..StackCount once the master was sent to a driver; StackCount + 1 (never sent: the current location lies
//    past its stack) or any other value is not read.
// The object found is the file object the file system uses for the same request. The memory or cache manager that
// issued the paging request keeps it referenced until that request completes, which cannot happen while QueueCache owns
// this request (for a split request, this associated request). Reads only: no lock, allocation or wait, at any IRQL up
// to DISPATCH_LEVEL. A pointer whose object is not a file object is unknown origin.
static constexpr ULONG QcPagingSourceNone = QcPagingSources, QcPagingSourceNotFile = QcPagingSources + 1;
static PFILE_OBJECT RequestFileObject(PIRP irp, ULONG* source = nullptr)
{
    ULONG from = QcPagingSourceOwnStack;
    auto fileObject = IoGetCurrentIrpStackLocation(irp)->FileObject;
    if (!fileObject)
    {
        from = QcPagingSourceOriginal;
        fileObject = irp->Tail.Overlay.OriginalFileObject;
    }
    if (!fileObject && (irp->Flags & IRP_ASSOCIATED_IRP) && irp->AssociatedIrp.MasterIrp)
    {
        const auto master = irp->AssociatedIrp.MasterIrp;
        from = QcPagingSourceMasterOriginal;
        fileObject = master->Tail.Overlay.OriginalFileObject;
        if (!fileObject && master->CurrentLocation > 0 && master->CurrentLocation <= master->StackCount)
        {
            from = QcPagingSourceMasterStack;
            fileObject = IoGetCurrentIrpStackLocation(master)->FileObject;
        }
    }
    if (!fileObject)
        from = QcPagingSourceNone;
    else if (fileObject->Type != IO_TYPE_FILE)
    {
        from = QcPagingSourceNotFile;
        fileObject = nullptr;
    }
    if (source)
        *source = from;
    return fileObject;
}
// Stabilization R11 evidence. A file system may split a paging request into associated requests that do not carry
// IRP_PAGING_IO (the WDK FastFAT sample's FatMultipleAsync and FatPagingFileIo never set their Flags); QueueCache routes
// those as ordinary I/O and never classifies them. Counts associated reads and writes whose master request is paging
// I/O, and those inside a registered reference (paging-file) extent: split page-file I/O that an active cache would
// treat as ordinary writes. Flags and AssociatedIrp.MasterIrp are documented; the master stays allocated while this
// request is outstanding (RequestFileObject). Dispatch, up to DISPATCH_LEVEL.
static void RecordUnflaggedSplit(QC_CACHE* c, PIRP irp)
{
    if (!(irp->Flags & IRP_ASSOCIATED_IRP))
        return;
    const auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack->MajorFunction != IRP_MJ_READ && stack->MajorFunction != IRP_MJ_WRITE)
        return;
    const auto master = irp->AssociatedIrp.MasterIrp;
    if (!master || !(master->Flags & IRP_PAGING_IO))
        return;
    const bool read = stack->MajorFunction == IRP_MJ_READ;
    const LONGLONG offset = read ? stack->Parameters.Read.ByteOffset.QuadPart : stack->Parameters.Write.ByteOffset.QuadPart;
    const ULONG length = read ? stack->Parameters.Read.Length : stack->Parameters.Write.Length;
    InterlockedIncrement64(&c->UnflaggedPagingSplits);
    if (offset < 0 || !length || offset > MAXLONGLONG - length)
        return;
    KIRQL irql;
    KeAcquireSpinLock(&c->RangeLock, &irql);
    const bool inside = RangesOverlap(c->Reference, c->ReferenceCount, offset, offset + length);
    KeReleaseSpinLock(&c->RangeLock, irql);
    if (inside)
        InterlockedIncrement64(&c->UnflaggedSplitReferenceHits); // After the split (QcCacheDiagnostics reads it first).
}
// Returns true for a request recognised as paging-file I/O.
bool QcCacheRecordPagingIo(QC_CACHE* c, PIRP irp)
{
    if (!(irp->Flags & IRP_PAGING_IO))
    {
        RecordUnflaggedSplit(c, irp);
        return false;
    }
    auto stack = IoGetCurrentIrpStackLocation(irp);
    ULONG length;
    LONGLONG offset;
    if (stack->MajorFunction == IRP_MJ_READ)
    {
        length = stack->Parameters.Read.Length;
        offset = stack->Parameters.Read.ByteOffset.QuadPart;
        InterlockedIncrement64(&c->PagingReadRequests);
        InterlockedAdd64(&c->PagingReadBytes, length);
        RecordMaximum(&c->PagingMaxReadLength, length);
    }
    else if (stack->MajorFunction == IRP_MJ_WRITE)
    {
        length = stack->Parameters.Write.Length;
        offset = stack->Parameters.Write.ByteOffset.QuadPart;
        InterlockedIncrement64(&c->PagingWriteRequests);
        InterlockedAdd64(&c->PagingWriteBytes, length);
        RecordMaximum(&c->PagingMaxWriteLength, length);
    }
    else
        return false;
    const bool write = stack->MajorFunction == IRP_MJ_WRITE;
    // T085 recognition evidence, counted for every paging request (cache active or
    // not). A reference miss is a request inside a known paging-file extent that
    // per-request recognition would have treated as application traffic. V34 (R11)
    // adds which field supplied the file object.
    ULONG source = QcPagingSourceNone;
    auto fileObject = RequestFileObject(irp, &source);
    if (irp->Flags & IRP_ASSOCIATED_IRP)
        InterlockedIncrement64(&c->PagingSplitRequests);
    if (source < QcPagingSources)
        InterlockedIncrement64(write ? &c->PagingWriteSources[source] : &c->PagingReadSources[source]);
    bool pagingFile = false;
    if (!fileObject)
    {
        InterlockedIncrement64(&c->PagingNoFileObject);
        if (write) InterlockedIncrement64(&c->PagingWriteNoFileObject);
        if (source == QcPagingSourceNotFile) InterlockedIncrement64(&c->PagingNotFileObjects);
    }
    else if (KeGetCurrentIrql() > APC_LEVEL)
    {
        InterlockedIncrement64(&c->PagingHighIrql);
        if (write) InterlockedIncrement64(&c->PagingWriteHighIrql);
    }
    else
    {
        pagingFile = FsRtlIsPagingFile(fileObject) != FALSE;
        if (pagingFile)
        {
            InterlockedIncrement64(&c->PagingFileRequests);
            if (write) InterlockedIncrement64(&c->PagingFileWriteRequests);
        }
        // Dispatch precedes bounds validation. Invalid ranges contribute to neither extent observation.
        if (offset >= 0 && length && offset <= MAXLONGLONG - length)
        {
            KIRQL irql;
            KeAcquireSpinLock(&c->RangeLock, &irql);
            const bool registered = c->ReferenceCount != 0;
            const bool inside = RangesOverlap(c->Reference, c->ReferenceCount, offset, offset + length);
            KeReleaseSpinLock(&c->RangeLock, irql);
            if (!pagingFile && inside)
                InterlockedIncrement64(&c->PagingReferenceMisses);
            else if (pagingFile && registered && !inside)
                InterlockedIncrement64(&c->PagingFileOutsideReference);
        }
    }
    // These last-request fields are diagnostic breadcrumbs, not an atomic tuple.
    InterlockedExchange64(&c->PagingLastMajor, stack->MajorFunction);
    InterlockedExchange64(&c->PagingLastFlags, irp->Flags);
    InterlockedExchange64(&c->PagingLastOffset, offset);
    InterlockedExchange64(&c->PagingLastLength, length);
    InterlockedExchange64(&c->PagingLastProcessId, reinterpret_cast<LONGLONG>(PsGetCurrentProcessId()));
    return pagingFile;
}
void QcCacheLayoutMap(QC_CACHE* c, QC_LAYOUT_MAP* header, QC_LAYOUT_CHUNK* chunks, ULONG maxChunks)
{
    AcquireCache(c);
    const auto generation = c->Generation;
    const auto total = c->Slots && c->Chunks ? c->Capacity / SlotsPerSlab : 0;
    header->Version = 1;
    header->Chunks = total;
    header->ChunkBytes = SlabBytes;
    header->Generation = generation;
    ULONG j = 0;
    for (; j < min(total, maxChunks); ++j)
    {
        // Short lock holds: one batch of 256 chunks (16,384 slots) at a time.
        if (j && j % 256 == 0)
        {
            ReleaseCache(c);
            AcquireCache(c);
            if (c->Generation != generation || !c->Slots || !c->Chunks)
                break;
        }
        ULONG used = 0, dirty = 0, read = 0, ordered = 0;
        const auto free = c->Chunks[j].Free;
        for (ULONG k = 0; k < SlotsPerSlab; ++k)
        {
            if (free & (1ULL << k))
                continue;
            const auto slot = &c->Slots[j * SlotsPerSlab + k];
            ++used;
            dirty += slot->Dirty ? 1 : 0;
            read += !slot->Dirty && slot->ReadClass ? 1 : 0;
            ordered += k + 1 < SlotsPerSlab && !(free & (1ULL << (k + 1))) &&
                slot[1].Offset.QuadPart == slot->Offset.QuadPart + Chunk ? 1 : 0;
        }
        chunks[j] = { static_cast<UCHAR>(used), static_cast<UCHAR>(dirty), static_cast<UCHAR>(read), static_cast<UCHAR>(ordered) };
    }
    ReleaseCache(c);
    header->Returned = j;
    header->Size = static_cast<ULONG>(sizeof(*header) + j * sizeof(QC_LAYOUT_CHUNK));
}
void QcCachePerformance(QC_CACHE* c, QC_PERFORMANCE* output)
{
    KIRQL irql;
    KeAcquireSpinLock(&c->SnapshotLock, &irql);
    *output = c->PerformanceSnapshot;
    KeReleaseSpinLock(&c->SnapshotLock, irql);
}
static void Fault(QC_CACHE* c, NTSTATUS status)
{
    c->State.LastError = status;
    ++c->State.Errors;
    Publish(c);
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
}
#if QCACHE_LAB_CONTROLS
static NTSTATUS InjectLowerCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    // Lab-only: the real lower request has completed, but alter the result before
    // the I/O manager copies it to our IOSB/signals the event. Never mask a real error.
    if (NT_SUCCESS(irp->IoStatus.Status))
    {
        if (reinterpret_cast<ULONG_PTR>(context) == 4)
        {
            irp->IoStatus.Status = STATUS_IO_DEVICE_ERROR;
            irp->IoStatus.Information = 0;
        }
        else
            irp->IoStatus.Information /= 2;
    }
    // This driver created the IRP; do not propagate PendingReturned to a nonexistent upper stack location.
    return STATUS_CONTINUE_COMPLETION;
}
#endif
// original: the forwarded original IRP, or null for QueueCache-generated I/O
// (drainer writes and barrier flushes). Totals are incremented before the source
// counters, and diagnostics read sources first, so a snapshot never shows more
// attributed attempts than total attempts.
void QcCacheRecordLowerAttempt(QC_CACHE* cache, ULONG major, PIRP original)
{
    const bool paging = original && (original->Flags & IRP_PAGING_IO);
    if (major == IRP_MJ_READ)
    {
        InterlockedIncrement64(&cache->LowerReadAttempts);
        InterlockedIncrement64(paging ? &cache->LowerPagingForwardedReads : &cache->LowerOtherReads);
    }
    else if (major == IRP_MJ_WRITE)
    {
        InterlockedIncrement64(&cache->LowerWriteAttempts);
        InterlockedIncrement64(!original ? &cache->LowerGeneratedWrites :
            paging ? &cache->LowerPagingForwardedWrites : &cache->LowerForwardedWrites);
    }
    else if (major == IRP_MJ_FLUSH_BUFFERS)
        InterlockedIncrement64(&cache->LowerFlushAttempts);
}
static volatile LONG* QcUsageCounter(QC_CACHE* cache, DEVICE_USAGE_NOTIFICATION_TYPE type)
{
    switch (type)
    {
    case DeviceUsageTypePaging: return &cache->PagingUsageCount;
    case DeviceUsageTypeHibernation: return &cache->HibernationUsageCount;
    case DeviceUsageTypeDumpFile: return &cache->DumpUsageCount;
    default: return nullptr;
    }
}
static ULONG QcUsageIndex(DEVICE_USAGE_NOTIFICATION_TYPE type)
{
    switch (type)
    {
    case DeviceUsageTypePaging: return 0;
    case DeviceUsageTypeHibernation: return 1;
    case DeviceUsageTypeDumpFile: return 2;
    default: return MAXULONG;
    }
}
void QcCacheRecordUsageRequest(QC_CACHE* cache, DEVICE_USAGE_NOTIFICATION_TYPE type, BOOLEAN inPath,
                               ULONGLONG processId)
{
    auto index = QcUsageIndex(type);
    if (index == MAXULONG)
        return;
    InterlockedIncrement64(inPath ? &cache->UsageInRequests[index] : &cache->UsageOutRequests[index]);
    InterlockedExchange64(&cache->UsageLastProcessId[index], processId);
}
void QcCacheRecordUsageCompletion(QC_CACHE* cache, DEVICE_USAGE_NOTIFICATION_TYPE type, BOOLEAN inPath,
                                  NTSTATUS status)
{
    auto index = QcUsageIndex(type);
    if (index == MAXULONG)
        return;
    auto successes = inPath ? &cache->UsageInSuccesses[index] : &cache->UsageOutSuccesses[index];
    auto failures = inPath ? &cache->UsageInFailures[index] : &cache->UsageOutFailures[index];
    InterlockedIncrement64(NT_SUCCESS(status) ? successes : failures);
}
static void QcAdjustUsageCounter(volatile LONG* counter, BOOLEAN inPath)
{
    if (!counter)
        return;
    if (inPath)
    {
        InterlockedIncrement(counter);
        return;
    }
    auto current = InterlockedCompareExchange(counter, 0, 0);
    while (current > 0)
    {
        auto observed = InterlockedCompareExchange(counter, current - 1, current);
        if (observed == current)
            return;
        current = observed;
    }
}
void QcCacheRecordUsage(QC_CACHE* cache, DEVICE_USAGE_NOTIFICATION_TYPE type, BOOLEAN inPath)
{
    QcAdjustUsageCounter(&cache->PagingPathCount, inPath);
    QcAdjustUsageCounter(QcUsageCounter(cache, type), inPath);
}
LONG QcCachePagingPathCount(QC_CACHE* cache)
{
    return InterlockedCompareExchange(&cache->PagingPathCount, 0, 0);
}
#if QCACHE_LAB_CONTROLS
static NTSTATUS LowerIo(QC_CACHE* c, ULONG major, QC_SLOT* slot = nullptr, ULONG inject = 0, bool writeThrough = false)
#else
static NTSTATUS LowerIo(QC_CACHE* c, ULONG major, QC_SLOT* slot = nullptr)
#endif
{
    KEVENT completed;
    KeInitializeEvent(&completed, NotificationEvent, FALSE);
    IO_STATUS_BLOCK iosb = {}; // Lives until the entire lower completion is observed.
    // A failed IRP build is transient memory pressure and nothing reached the disk,
    // so retry briefly instead of faulting the cache; a lasting shortage still faults.
    PIRP irp = nullptr;
    for (ULONG attempt = 0;; ++attempt)
    {
#if QCACHE_LAB_CONTROLS
        const bool simulated = (inject == 8 && attempt < QcLabAllocationFailures) || c->InjectFault == 9;
        if (!simulated)
#endif
            irp = IoBuildSynchronousFsdRequest(major,
                                               c->Lower,
                                               slot ? slot->Buffer : nullptr,
                                               slot ? slot->Length : 0,
                                               slot ? &slot->Offset : nullptr,
                                               &completed,
                                               &iosb);
        if (irp)
            break;
        if (attempt + 1 >= QcLowerAllocationAttempts)
            return STATUS_INSUFFICIENT_RESOURCES;
        InterlockedIncrement64(&c->LowerAllocationRetries);
        LARGE_INTEGER interval;
        interval.QuadPart = -10000LL * QcLowerAllocationBackoffMs;
        KeDelayExecutionThread(KernelMode, FALSE, &interval);
    }
    if (major == IRP_MJ_WRITE)
        irp->Flags |= IRP_WRITE_OPERATION | IRP_NOCACHE;
#if QCACHE_LAB_CONTROLS
    if (major == IRP_MJ_WRITE && writeThrough)
        IoGetNextIrpStackLocation(irp)->Flags |= SL_WRITE_THROUGH; // Forced unit access (lab mode 2, #31).
    if (inject == 4 || inject == 5)
        IoSetCompletionRoutine(
            irp, InjectLowerCompletion, reinterpret_cast<PVOID>(static_cast<ULONG_PTR>(inject)), TRUE, TRUE, TRUE);
#endif
    QcCacheRecordLowerAttempt(c, major);
    auto status = IoCallDriver(c->Lower, irp);
    if (status == STATUS_PENDING)
        KeWaitForSingleObject(&completed, Executive, KernelMode, FALSE, nullptr);
    // A request that fails without ever being pending leaves iosb unset: only the returned status tells.
    if (NT_SUCCESS(status))
        status = iosb.Status;
    // A disk that does not know the flush request has no cache of its own to write out. Windows' file systems agree.
    if (major == IRP_MJ_FLUSH_BUFFERS && status == STATUS_INVALID_DEVICE_REQUEST)
        return STATUS_SUCCESS;
    if (!NT_SUCCESS(status))
        return status;
    if (slot && iosb.Information != slot->Length)
        return STATUS_DEVICE_DATA_ERROR;
    return STATUS_SUCCESS;
}
// Windows' page-file preparation (volume function 19, read and write access): NTFS sends it before it
// extends a page file, so the volume drivers below can make the new extents ready for paging I/O. It reads
// and changes no stored data. Taken for a media change, it first wrote out every unwritten byte on the
// request worker, so page-file growth, the memory commits waiting for it and every other C: request waited
// for the whole backlog (#32: up to 5 min behind a lab-slowed write-out). Plan 219.
static constexpr ULONG QcVolumePreparePagingIo = 0x0056C04C;
static_assert(DEVICE_TYPE_FROM_CTL_CODE(QcVolumePreparePagingIo) == 'V' && ((QcVolumePreparePagingIo >> 2) & 0xFFF) == 19 &&
              ((QcVolumePreparePagingIo >> 14) & 3) == (FILE_READ_ACCESS | FILE_WRITE_ACCESS) &&
              (QcVolumePreparePagingIo & 3) == METHOD_BUFFERED);
// Read-only queries versus controls that can change stored data. The access bits of a
// control code state whether its caller may modify the device; every media-modifying
// storage/disk control declares FILE_WRITE_ACCESS, except the media-swap, bus/device
// reset and data-set-attribute (TRIM) codes listed explicitly below. Page-file
// preparation declares write access but changes no data.
constexpr bool QcMayChangeMedia(ULONG code)
{
    if (code == QcVolumePreparePagingIo)
        return false;
    if (((code >> 14) & 3) & FILE_WRITE_ACCESS)
        return true;
    switch (code)
    {
    case IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES: // TRIM shapes TryTrim did not optimize.
    case IOCTL_STORAGE_EJECT_MEDIA:
    case IOCTL_STORAGE_LOAD_MEDIA:
    case IOCTL_STORAGE_LOAD_MEDIA2:
    case IOCTL_STORAGE_RESET_BUS:
    case IOCTL_STORAGE_RESET_DEVICE:
    case IOCTL_DISK_EJECT_MEDIA:
    case IOCTL_DISK_LOAD_MEDIA:
    case IOCTL_DISK_REASSIGN_BLOCKS:
        return true;
    default:
        return false;
    }
}
// Compile-time contract: the polled queries that previously wiped the cache stay read-only,
// and destructive controls keep draining and invalidating.
static_assert(!QcMayChangeMedia(IOCTL_STORAGE_FIRMWARE_GET_INFO));
static_assert(!QcMayChangeMedia(QcVolumePreparePagingIo));
// QcCacheProcess reports a transferred control only on the media-changing path, where an offloaded
// explicit flush (plan 217) returns: the worker must never complete that IRP as well.
static_assert(QcMayChangeMedia(IOCTL_QCACHE_CONTROL_V1) && !QcObservationCode(IOCTL_QCACHE_CONTROL_V1));
static_assert(!QcMayChangeMedia(IOCTL_STORAGE_QUERY_PROPERTY));
static_assert(!QcMayChangeMedia(IOCTL_STORAGE_PREDICT_FAILURE));
static_assert(!QcMayChangeMedia(IOCTL_STORAGE_CHECK_VERIFY));
static_assert(!QcMayChangeMedia(IOCTL_STORAGE_GET_DEVICE_NUMBER));
static_assert(!QcMayChangeMedia(IOCTL_DISK_GET_DRIVE_GEOMETRY_EX));
static_assert(!QcMayChangeMedia(IOCTL_DISK_GET_DRIVE_LAYOUT_EX));
// These lock/unlock the eject mechanism; they do not eject or modify media.
// Keep ordered forwarding, but do not invalidate clean cache during discovery.
// Unlocking first writes pending data out (QcReleasesMedia).
static_assert(!QcMayChangeMedia(IOCTL_DISK_MEDIA_REMOVAL));
static_assert(!QcMayChangeMedia(IOCTL_STORAGE_MEDIA_REMOVAL));
static_assert(!QcMayChangeMedia(IOCTL_STORAGE_EJECTION_CONTROL));
static_assert(QcMayChangeMedia(IOCTL_DISK_EJECT_MEDIA));
static_assert(QcMayChangeMedia(IOCTL_DISK_LOAD_MEDIA));
static_assert(QcMayChangeMedia(IOCTL_STORAGE_LOAD_MEDIA));
static_assert(QcMayChangeMedia(IOCTL_STORAGE_RESET_DEVICE));
static_assert(QcMayChangeMedia(IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES));
static_assert(QcMayChangeMedia(IOCTL_DISK_SET_DRIVE_LAYOUT_EX));
static_assert(QcMayChangeMedia(IOCTL_DISK_SET_DISK_ATTRIBUTES));
static_assert(QcMayChangeMedia(IOCTL_DISK_FORMAT_TRACKS));
static_assert(QcMayChangeMedia(IOCTL_SCSI_PASS_THROUGH));
static_assert(QcMayChangeMedia(IOCTL_STORAGE_EJECT_MEDIA));
static_assert(QcMayChangeMedia(IOCTL_STORAGE_FIRMWARE_DOWNLOAD));
// The action of a data-set request (IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES) from its buffered header,
// or 0 when the request is not one or its header is malformed.
static ULONG DataSetAction(PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->MajorFunction != IRP_MJ_DEVICE_CONTROL ||
        stack->Parameters.DeviceIoControl.IoControlCode != IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES ||
        stack->Parameters.DeviceIoControl.InputBufferLength < sizeof(DEVICE_MANAGE_DATA_SET_ATTRIBUTES) ||
        !irp->AssociatedIrp.SystemBuffer)
        return 0;
    const auto input = static_cast<const DEVICE_MANAGE_DATA_SET_ATTRIBUTES*>(irp->AssociatedIrp.SystemBuffer);
    return input->Size == sizeof(*input) ? static_cast<ULONG>(input->Action) : 0;
}
// Copy offload (ODX): an offload read asks the disk for a token of the data it holds now, and an offload write
// fills ranges from such a token below the cache. Both had to write out every unwritten byte first (and the read
// cache was dropped), so every Explorer or robocopy copy job, which tries offload once, waited for the whole
// backlog and held the volume meanwhile (#32, cost window R11; most disks then refuse it anyway). Callers must
// handle a refusal by copying normally, so an enabled cache refuses both and copies go through the cache. Plan 221.
static_assert(DeviceDsmAction_OffloadRead == 0x80000003 && DeviceDsmAction_OffloadWrite == 4); // R11 recorded 0x80000003.
static bool CopyOffload(PIRP irp, PIO_STACK_LOCATION stack)
{
    // With or without the non-destructive flag, which the header constants differ in.
    const auto action = DataSetAction(irp, stack) & ~DeviceDsmActionFlag_NonDestructive;
    return action == (DeviceDsmAction_OffloadRead & ~DeviceDsmActionFlag_NonDestructive) ||
           action == (DeviceDsmAction_OffloadWrite & ~DeviceDsmActionFlag_NonDestructive);
}
// QueueCache's explicit flush and lab gate: neither frees nor reconfigures anything a page-file learner uses.
static bool IgnoresPagingLearners(PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->MajorFunction != IRP_MJ_DEVICE_CONTROL ||
        stack->Parameters.DeviceIoControl.IoControlCode != IOCTL_QCACHE_CONTROL_V1 ||
        stack->Parameters.DeviceIoControl.InputBufferLength != sizeof(QC_COMMAND) || !irp->AssociatedIrp.SystemBuffer)
        return false;
    const auto command = static_cast<const QC_COMMAND*>(irp->AssociatedIrp.SystemBuffer);
#if QCACHE_LAB_CONTROLS
    if (command->Action == QcLabGate) return true;
#endif
    return command->Action == QcFlush;
}
// QcMayChangeMedia for one request. A data-set notification only tells the device which ranges a file type
// (page file, hibernation, dump) starts or stops using; it reads and changes no data (plan 219). Other
// non-destructive data-set actions keep the drain: an offload read reaching here (an enabled cache refuses it,
// plan 221) takes a token of the data on the disk now, and an allocation query reports the disk's current
// state, so both must follow every earlier write.
// IOCTL_STORAGE_LOAD_MEDIA2 is the one listed code that any local user may send, without access to the volume. A
// fixed disk cannot load another medium, so there it is a query: a program could otherwise empty a cache at will.
static bool MediaChangingControl(QC_CACHE* c, PIRP irp, PIO_STACK_LOCATION stack)
{
    const auto code = stack->Parameters.DeviceIoControl.IoControlCode;
    if (code == IOCTL_STORAGE_LOAD_MEDIA2 && !(c->Lower->Characteristics & FILE_REMOVABLE_MEDIA))
        return false;
    return DataSetAction(irp, stack) != DeviceDsmAction_Notification && QcMayChangeMedia(code);
}
// A file system letting go of the volume: NTFS allows media removal when it dismounts. Detaching a
// virtual disk dismounts and then removes the volume without a query-remove (traced on the VM, #21:
// IOCTL_DISK_MEDIA_REMOVAL, a storage query, device relations, then surprise removal), so this is the
// last request before the disk below is gone. Preventing removal (at mount) is not a release.
static bool QcReleasesMedia(PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->MajorFunction != IRP_MJ_DEVICE_CONTROL && stack->MajorFunction != IRP_MJ_INTERNAL_DEVICE_CONTROL)
        return false;
    const auto code = stack->Parameters.DeviceIoControl.IoControlCode;
    if (code != IOCTL_DISK_MEDIA_REMOVAL && code != IOCTL_STORAGE_MEDIA_REMOVAL)
        return false;
    const auto request = static_cast<PPREVENT_MEDIA_REMOVAL>(irp->AssociatedIrp.SystemBuffer);
    return request && stack->Parameters.DeviceIoControl.InputBufferLength >= sizeof(PREVENT_MEDIA_REMOVAL) &&
           !request->PreventMediaRemoval;
}
static_assert(IOCTL_DISK_MEDIA_REMOVAL == 0x74804); // As recorded in the removal event's dump data on the VM.
static NTSTATUS RetainCompletion(PDEVICE_OBJECT, PIRP, PVOID event)
{
    KeSetEvent(static_cast<PKEVENT>(event), IO_NO_INCREMENT, FALSE);
    return STATUS_MORE_PROCESSING_REQUIRED;
}
struct QC_LOWER_CALL
{
    PDEVICE_OBJECT Lower;
    PIRP Irp;
    KEVENT Returned;
};
static IO_WORKITEM_ROUTINE CallLower;
static void CallLower(PDEVICE_OBJECT, PVOID context)
{
    auto call = static_cast<QC_LOWER_CALL*>(context);
    IoCallDriver(call->Lower, call->Irp);
    KeSetEvent(&call->Returned, IO_NO_INCREMENT, FALSE);
}
// Sends irp (next stack location prepared, RetainCompletion signalling completed)
// and waits for its completion, servicing independent reads meanwhile.
static void CallLowerAndWait(QC_CACHE* c, PIRP irp, UCHAR major, KEVENT* completedEvent, bool allowReadService)
{
    auto& completed = *completedEvent;
    // Lower drivers can page-fault synchronously inside IoCallDriver on this thread;
    // the page-in then queues behind this worker. Call from a work item and keep
    // servicing paging reads below until the lower completion.
    QC_LOWER_CALL call{c->Lower, irp};
    const bool offWorker = allowReadService && c->LowerCallItem && QcForwardOffWorker(major);
    // Every foreground read the filter sends down passes here (OriginalIo, StagedRead);
    // QcLabReadAware holds drain batches while one is in flight.
    if (major == IRP_MJ_READ)
        InterlockedIncrement(&c->ForegroundReads);
    NTSTATUS status;
    if (offWorker)
    {
        KeInitializeEvent(&call.Returned, NotificationEvent, FALSE);
        IoQueueWorkItem(c->LowerCallItem, CallLower, DelayedWorkQueue, &call);
        status = STATUS_PENDING;
    }
    else
        status = IoCallDriver(c->Lower, irp);
    if (status == STATUS_PENDING)
    {
        while (!KeReadStateEvent(&completed))
        {
            // This IRP remains owned by the lower stack until RetainCompletion.
            // Cache.Read has pinned its hit versions before reaching this wait.
            // The service lane can complete cached hits or one independent
            // paging-marked miss. A nested lower wait cannot recurse again.
            if (allowReadService && c->ServiceReads && c->RequestAvailable &&
                QcServiceReadsDuringLowerWait(major, c->RangeDrain != FALSE))
            {
                // Null: the active request is a read or has no data range. Do not inspect
                // an IRP whose current stack location belongs to the pending lower I/O.
                if (c->ServiceReads(c->ServiceContext, nullptr))
                    continue;
                PVOID objects[] = {&completed, c->RequestAvailable};
                auto waited =
                    KeWaitForMultipleObjects(2, objects, WaitAny, Executive, KernelMode, FALSE, nullptr, nullptr);
                if (c->Timing)
                    InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(
                        waited == STATUS_WAIT_0 ? &c->Performance.WaitLowerCompleted
                                                : &c->Performance.WaitRequestAvailable));
            }
            else
                KeWaitForSingleObject(&completed, Executive, KernelMode, FALSE, nullptr);
        }
    }
    // KeReadStateEvent can see the event set while KeSetEvent still uses it. This wait returns at once, but only
    // after KeSetEvent has let go of the event, which lives on the caller's stack.
    if (status == STATUS_PENDING)
        KeWaitForSingleObject(&completed, Executive, KernelMode, FALSE, nullptr);
    // The work item (and the stack context it uses) must be idle before reuse.
    if (offWorker)
        KeWaitForSingleObject(&call.Returned, Executive, KernelMode, FALSE, nullptr);
    if (major == IRP_MJ_READ)
        QcCacheForegroundReadDone(c);
}
// A control that can change the device is forwarded after the barrier has drained
// every earlier write, but the request worker does not wait for it. The lower device
// may need this volume to finish it: preparing a shadow copy, volsnap creates its
// diff-area file on the same volume, and NTFS's log write for that file queued behind
// a worker waiting for the control (found on the VM: every process start then hung).
static NTSTATUS ForwardedControlCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    auto c = static_cast<QC_CACHE*>(context);
    if (irp->PendingReturned)
        IoMarkIrpPending(irp);
    InterlockedDecrement(&c->ControlsInFlight);
    c->ReleaseRequest(c->ServiceContext, irp);
    return STATUS_CONTINUE_COMPLETION;
}
struct QC_FORWARD
{
    PIO_WORKITEM Item;
    PDEVICE_OBJECT Lower;
    PIRP Irp;
};
static IO_WORKITEM_ROUTINE ForwardControlItem;
static void ForwardControlItem(PDEVICE_OBJECT, PVOID context)
{
    auto forward = static_cast<QC_FORWARD*>(context);
    auto item = forward->Item;
    // Lower drivers can page-fault inside IoCallDriver; never on the request worker.
    IoCallDriver(forward->Lower, forward->Irp);
    ExFreePoolWithTag(forward, Tag);
    IoFreeWorkItem(item);
}
static constexpr NTSTATUS QcControlForwarded = STATUS_PENDING;
static NTSTATUS OriginalIo(QC_CACHE* c, PIRP irp, bool allowReadService = true);
// An offload thread (plan 223; it checked ReleaseRequest and Self) never takes the worker's waiting path: if the
// work item cannot be allocated it calls the lower device itself, and the other threads serve any page-in meanwhile.
static NTSTATUS ForwardControl(QC_CACHE* c, PIRP irp, bool onWorker = true)
{
    if (!c->ReleaseRequest || !c->Self)
        return OriginalIo(c, irp);
    auto forward = static_cast<QC_FORWARD*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(QC_FORWARD), Tag));
    auto item = forward ? IoAllocateWorkItem(c->Self) : nullptr;
    if (!item)
    {
        if (forward)
            ExFreePoolWithTag(forward, Tag);
        if (onWorker)
            return OriginalIo(c, irp); // Allocation failed: the previous, waiting path.
    }
    const auto major = IoGetCurrentIrpStackLocation(irp)->MajorFunction;
    IoCopyCurrentIrpStackLocationToNext(irp);
    IoSetCompletionRoutine(irp, ForwardedControlCompletion, c, TRUE, TRUE, TRUE);
    InterlockedIncrement(&c->ControlsInFlight);
    QcCacheRecordLowerAttempt(c, major, irp);
    if (!item)
    {
        IoCallDriver(c->Lower, irp);
        return QcControlForwarded;
    }
    forward->Item = item;
    forward->Lower = c->Lower;
    forward->Irp = irp;
    IoQueueWorkItem(item, ForwardControlItem, DelayedWorkQueue, forward);
    return QcControlForwarded; // The lower device completes irp; do not touch it again.
}
static NTSTATUS OriginalIo(QC_CACHE* c, PIRP irp, bool allowReadService)
{
    const auto major = IoGetCurrentIrpStackLocation(irp)->MajorFunction;
    if (major == IRP_MJ_WRITE)
    {
        // A write sent straight to the disk must not run ahead of an outstanding
        // asynchronous lower TRIM of the same sectors, which could then erase it.
        // That TRIM completes on an offload thread that needs only Mutex.
        const auto& write = IoGetCurrentIrpStackLocation(irp)->Parameters.Write;
        const auto first = write.ByteOffset.QuadPart;
        const auto end = first + static_cast<LONGLONG>(write.Length);
        while (TrimsOverlap(c, first, end))
        {
            KeClearEvent(&c->PagingDone);
            if (!TrimsOverlap(c, first, end))
                break;
            LARGE_INTEGER interval;
            interval.QuadPart = -1000000;
            KeWaitForSingleObject(&c->PagingDone, Executive, KernelMode, FALSE, &interval);
        }
    }
    KEVENT completed;
    KeInitializeEvent(&completed, NotificationEvent, FALSE);
    IoCopyCurrentIrpStackLocationToNext(irp);
    IoSetCompletionRoutine(irp, RetainCompletion, &completed, TRUE, TRUE, TRUE);
    QcCacheRecordLowerAttempt(c, major, irp);
    CallLowerAndWait(c, irp, major, &completed, allowReadService);
    return irp->IoStatus.Status;
}
// Reads [offset, offset + length) from the disk into a new driver-owned buffer, the
// only source for keeping a read miss: an application's buffer can change while
// its read runs, or map one page twice. Returns null (read nothing) when the
// buffer or request cannot be allocated; the caller then forwards the original
// request and keeps nothing. *status: the lower read's result.
static PUCHAR StagedRead(QC_CACHE* c, LONGLONG offset, ULONG length, ULONGLONG cachedBytes, bool allowReadService, NTSTATUS* status)
{
    if (length > QcStagedReadMaxBytes)
        return nullptr;
    auto staging = static_cast<PUCHAR>(ExAllocatePool2(POOL_FLAG_NON_PAGED, length, Tag));
    if (!staging)
        return nullptr;
    LARGE_INTEGER position;
    position.QuadPart = offset;
    auto irp = IoBuildAsynchronousFsdRequest(IRP_MJ_READ, c->Lower, staging, length, &position, nullptr);
    if (!irp)
    {
        ExFreePoolWithTag(staging, Tag);
        return nullptr;
    }
    KEVENT completed;
    KeInitializeEvent(&completed, NotificationEvent, FALSE);
    IoSetCompletionRoutine(irp, RetainCompletion, &completed, TRUE, TRUE, TRUE);
    // Record attempted traffic only after both allocations succeeded. These live
    // lifetime counters are independent of opt-in timing and lower completion.
    InterlockedIncrement64(&c->StagedReadRequests);
    InterlockedAdd64(&c->StagedReadBytes, length);
    if (cachedBytes)
    {
        InterlockedIncrement64(&c->MixedStagedReads);
        InterlockedAdd64(&c->StagedReadCachedBytes, cachedBytes);
    }
    QcCacheRecordLowerAttempt(c, IRP_MJ_READ);
    CallLowerAndWait(c, irp, IRP_MJ_READ, &completed, allowReadService);
    *status = irp->IoStatus.Status;
    if (NT_SUCCESS(*status) && irp->IoStatus.Information != length)
        *status = STATUS_DEVICE_DATA_ERROR;
    if (irp->MdlAddress)
    {
        MmUnlockPages(irp->MdlAddress);
        IoFreeMdl(irp->MdlAddress);
    }
    IoFreeIrp(irp);
    return staging;
}
static bool RangeOverlaps(LONGLONG first, LONGLONG end, LONGLONG block)
{
    return block < end && block + Chunk > first;
}
// Inspect every version, including an older version already owned by a drainer.
// The caller holds Mutex. This is used only for paging-marked direct I/O.
static bool PendingRange(QC_CACHE* c, LONGLONG first, LONGLONG end)
{
    if (!c->Capacity)
        return false;
    for (auto block = first - first % Chunk; block < end; block += Chunk)
        for (auto i = c->Buckets[Bucket(c, block)]; i != NoSlot; i = c->Slots[i].HashNext)
            if (c->Slots[i].Offset.QuadPart == block &&
                (c->Slots[i].Dirty || c->Slots[i].InFlight || c->Slots[i].Filling))
                return true;
    return false;
}
static bool ResidentRange(QC_CACHE* c, LONGLONG first, LONGLONG end)
{
    if (!c->Capacity)
        return false;
    for (auto block = first - first % Chunk; block < end; block += Chunk)
        if (FindSlot(c, block) != NoSlot)
            return true;
    return false;
}
static bool RangesOverlap(const QC_SPECIAL_RANGE* ranges, ULONG count, LONGLONG first, LONGLONG end)
{
    for (ULONG i = 0; i < count; ++i)
        if (ranges[i].Start < end && ranges[i].Start + ranges[i].Length > first)
            return true;
    return false;
}
// T085. True when a paging-marked request is ordinary application traffic
// (file-cache write-back or a mapped file) and may use RAM admission. The
// request's originating file object (RequestFileObject) must be present and
// must not be a paging file; the
// check runs at PASSIVE/APC_LEVEL only (FsRtlIsPagingFile's contract). Growth
// of a paging file keeps its file object, so no layout map is needed. Unknown
// origin, high IRQL, a paging file or a forced-direct range: ordered direct path.
// Callers own irp (not yet completed or forwarded), as RequestFileObject requires.
static bool ApplicationPaging(QC_CACHE* c, PIRP irp, LONGLONG first, LONGLONG end, ULONG* source = nullptr)
{
    auto fileObject = RequestFileObject(irp, source);
    if (!fileObject || KeGetCurrentIrql() > APC_LEVEL || FsRtlIsPagingFile(fileObject))
        return false;
    KIRQL irql;
    KeAcquireSpinLock(&c->RangeLock, &irql);
    const bool forced = RangesOverlap(c->ForceDirect, c->ForceDirectCount, first, end);
    KeReleaseSpinLock(&c->RangeLock, irql);
    return !forced;
}
static NTSTATUS SetSpecialRanges(QC_CACHE* c, PIRP irp)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    const auto inputBytes = stack->Parameters.DeviceIoControl.InputBufferLength;
    if (inputBytes < sizeof(QC_SPECIAL_RANGES_HEADER) || !irp->AssociatedIrp.SystemBuffer)
        return STATUS_INVALID_PARAMETER;
    const auto header = *static_cast<QC_SPECIAL_RANGES_HEADER*>(irp->AssociatedIrp.SystemBuffer);
    if (header.Version != 1 || header.Size != sizeof(header) || header.Count > QcSpecialRangeMax ||
        (header.Flags != QcRangesForceDirect && header.Flags != QcRangesReference &&
         header.Flags != QcRangesSafePaging && header.Flags != QcRangesLabPaging) ||
        inputBytes != sizeof(header) + header.Count * sizeof(QC_SPECIAL_RANGE))
        return STATUS_INVALID_PARAMETER;
#if !QCACHE_LAB_CONTROLS
    // Refuse the synthetic page-file classification before changing any ranges.
    if (header.Flags == QcRangesLabPaging)
        return STATUS_NOT_SUPPORTED;
#endif
    auto ranges = reinterpret_cast<const QC_SPECIAL_RANGE*>(
        static_cast<PUCHAR>(irp->AssociatedIrp.SystemBuffer) + sizeof(header));
    for (ULONG i = 0; i < header.Count; ++i)
        if (ranges[i].Start < 0 || ranges[i].Length <= 0 || ranges[i].Start > MAXLONGLONG - ranges[i].Length)
            return STATUS_INVALID_PARAMETER;
    if (header.Flags == QcRangesSafePaging)
    {
        AcquireCache(c);
        const bool ordered = c->UnsafeDefer && c->FlushOrderMode != 0;
        const auto size = c->State.DeviceBytes;
        const auto sequence = c->Diagnostics.SafeMutationSequence;
        ReleaseCache(c);
        if (!ordered) return STATUS_INVALID_DEVICE_STATE;
        if (sequence == MAXULONGLONG || header.Generation != sequence) return STATUS_RETRY;
        for (ULONG i = 0; i < header.Count; ++i)
            if (static_cast<ULONGLONG>(ranges[i].Start + ranges[i].Length) > size)
                return STATUS_INVALID_PARAMETER;
        // The foreground owner holds admission behind this control. Older copies
        // and every sealed group must be durable before these extents become safe.
        const auto status = QcCacheBarrier(c, FALSE, QcOrderedBarrier, irp);
        if (!NT_SUCCESS(status)) return status;
        AcquireCache(c);
        if (c->Diagnostics.SafeMutationSequence != sequence)
        {
            ReleaseCache(c);
            return STATUS_RETRY;
        }
        ClearSafePaging(c, QcSafeSeed);
        for (ULONG i = 0; i < header.Count; ++i)
            if (!QcSafePagingAdd(c->SafePaging, ranges[i].Start, ranges[i].Start + ranges[i].Length))
                ++c->Diagnostics.SafeRangeTableFull;
        Publish(c);
        ReleaseCache(c);
        return STATUS_SUCCESS;
    }
    // A newly forced range may cover cached versions; the direct path's overlap
    // fence reconciles them before any lower write, so no drain is needed here.
    KIRQL irql;
    KeAcquireSpinLock(&c->RangeLock, &irql);
    if (header.Flags == QcRangesForceDirect || header.Flags == QcRangesLabPaging)
    {
#if QCACHE_LAB_CONTROLS
        c->ForceDirectPaging = header.Flags == QcRangesLabPaging && header.Count != 0;
#endif
        RtlCopyMemory(c->ForceDirect, ranges, header.Count * sizeof(QC_SPECIAL_RANGE));
        c->ForceDirectCount = header.Count;
    }
    else
    {
        RtlCopyMemory(c->Reference, ranges, header.Count * sizeof(QC_SPECIAL_RANGE));
        c->ReferenceCount = header.Count;
    }
    KeReleaseSpinLock(&c->RangeLock, irql);
    return STATUS_SUCCESS;
}
static bool FlushOrdering(QC_CACHE* c)
{
    return c->UnsafeDefer && c->FlushOrderMode != 0;
}
// Foreground owner, Mutex held. Repeated empty barriers share the same boundary.
// An outstanding copy still owns its dirty versions, so sealing never waits for I/O.
static bool SealEpoch(QC_CACHE* c)
{
    if (!FlushOrdering(c) || !c->EpochHasWrites)
        return true;
    if (c->WriteEpoch == MAXULONGLONG)
    {
        Fault(c, STATUS_INTEGER_OVERFLOW);
        return false;
    }
    ++c->WriteEpoch;
    c->EpochHasWrites = FALSE;
    ++c->Diagnostics.EpochSeals;
    if (QcSealWakes(c->DrainEpoch, c->WriteEpoch, c->State.InFlightBytes))
        WakeDrainers(c);
    return true;
}
// Mutex held. Turns caching on or back on. Writes made while it was off went straight to the disk and may still be in
// the disk's own volatile cache. A file-system flush promises that they are stored before anything written after it, so
// under write ordering the first flush has to end a group (and flush the disk) even when nothing was cached yet.
static void EnableCache(QC_CACHE* c)
{
    c->Enabled = TRUE;
    if (!FlushOrdering(c))
        return;
    c->EpochHasWrites = TRUE;
#if QCACHE_LAB_CONTROLS
    c->EpochNeedsFlush = TRUE; // Those writes were not forced to stable media.
#endif
}
#if QCACHE_LAB_CONTROLS
// Mutex held. Remaining bytes of the frontier group, counted up to just past limit. Its
// versions lead the dirty FIFO, so this walks at most limit / Chunk + 1 slots.
static ULONGLONG FrontierGroupBytes(QC_CACHE* c, ULONGLONG limit)
{
    ULONGLONG bytes = 0;
    for (auto index = c->Head; index != NoSlot && c->Slots[index].Epoch == c->DrainEpoch && bytes <= limit;
         index = c->Slots[index].QueueNext)
        bytes += QcValidBytes(c->Slots[index].ValidSectors);
    return bytes;
}
#endif
// Mutex held, frontier group complete: move to the next group that has work. Empty groups
// have no lower effects left to order; a pending TRIM is an effect even when the dirty FIFO is empty.
static void AdvanceFrontier(QC_CACHE* c)
{
    auto next = c->Head == NoSlot ? c->WriteEpoch : c->Slots[c->Head].Epoch;
    for (const auto& fence : c->TrimFences)
        if (fence.Ranges) next = min(next, fence.Epoch);
    c->DrainEpoch = QcNextFrontier(c->DrainEpoch, next, c->WriteEpoch);
#if QCACHE_LAB_CONTROLS
    c->EpochNeedsFlush = FALSE;
#endif
    if (c->PagingLearners) // Page-file learners start once the frontier passes them (plan 219).
        KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
}
// Mutex held. True when the fence's sorted, merged, disjoint ranges cover part of [first, end).
static bool FenceOverlaps(const QC_TRIM_FENCE& fence, LONGLONG first, LONGLONG end)
{
    if (!fence.Ranges || first >= fence.High || end <= fence.Low)
        return false;
    // First range ending after first.
    ULONG low = 0, high = fence.Count;
    while (low < high)
    {
        const auto mid = low + (high - low) / 2;
        if (fence.Ranges[mid].StartingOffset + static_cast<LONGLONG>(fence.Ranges[mid].LengthInBytes) <= first)
            low = mid + 1;
        else
            high = mid;
    }
    return low < fence.Count && fence.Ranges[low].StartingOffset < end;
}
// Mutex held. True when block lies inside a TRIM whose lower request is still
// outstanding (QcTrimAsync): written first, that TRIM could then erase the newer data.
static bool TrimFenced(QC_CACHE* c, LONGLONG block, ULONGLONG epoch = MAXULONGLONG)
{
    if (!c->TrimFenceCount)
        return false;
    for (const auto& fence : c->TrimFences)
        if (!(FlushOrdering(c) && epoch < fence.Epoch) && FenceOverlaps(fence, block, block + Chunk))
            return true;
    return false;
}
// Mutex held. True when a queued ordered TRIM, not yet completed below, covers part of [first, end).
static bool QueuedTrimOverlaps(QC_CACHE* c, LONGLONG first, LONGLONG end)
{
    if (!c->QueuedTrims)
        return false;
    for (const auto& fence : c->TrimFences)
        if (fence.Queued && FenceOverlaps(fence, first, end))
            return true;
    return false;
}
// Mutex held. Lower writes the drainers have outstanding right now.
static ULONG OutstandingBatches(QC_CACHE* c)
{
    ULONG count = 0;
    for (const auto& worker : c->Workers)
        count += worker.InFlightStart != worker.InFlightEnd;
    return count;
}
static bool ReadPressure(QC_CACHE* c, ULONGLONG now)
{
    return InterlockedCompareExchange(&c->ForegroundReads, 0, 0) > 0 ||
        now - static_cast<ULONGLONG>(InterlockedCompareExchange64(&c->LastForegroundReadMs, 0, 0)) < QcReadAwareHoldMs;
}
static bool DrainCandidate(QC_CACHE* c, ULONG index)
{
    const auto slot = &c->Slots[index];
    if (slot->InFlight || slot->Filling || !QcEpochMayDrain(FlushOrdering(c), slot->Epoch, c->DrainEpoch) ||
        FindOldestSlot(c, slot->Offset.QuadPart) != index || TrimFenced(c, slot->Offset.QuadPart, slot->Epoch))
        return false;
    return !c->RangeDrain || !c->RangeForward ||
        !RangeOverlaps(c->RangeStart, c->RangeEnd, slot->Offset.QuadPart);
}
// A batch never mixes fenced and unrelated blocks, and never includes a fenced
// block once its direct write has been forwarded. Unrelated batches keep normal
// size. Caller holds Mutex.
static bool FenceSplitsBatch(QC_CACHE* c, LONGLONG block, bool anchorOverlaps)
{
    if (!c->RangeDrain)
        return false;
    const bool overlaps = RangeOverlaps(c->RangeStart, c->RangeEnd, block);
    return overlaps != anchorOverlaps || (c->RangeForward && overlaps);
}
// A paging-write fence forces only its own overlapping versions. Unrelated dirty
// data drains only when its own policy (or a barrier/capacity waiter) says so;
// the fence must not make Deferred/Idle data drain early. Caller holds Mutex.
static ULONG SelectDrainCandidate(QC_CACHE* c, bool policyDrain)
{
    // Ordered versions join the dirty FIFO in group order, so none after the
    // first later-group version may drain before the next lower flush.
    const auto last = FlushOrdering(c) ? c->DrainEpoch : MAXULONGLONG;
    // Before forwarding the fenced write, choose its oldest eligible overlap
    // first, but keep unrelated policy-eligible work moving when that overlap is
    // already owned by another lower request. After forwarding, exclude the fence.
    if (c->RangeDrain && !c->RangeForward)
        for (auto index = c->Head; index != NoSlot && c->Slots[index].Epoch <= last; index = c->Slots[index].QueueNext)
            if (DrainCandidate(c, index) &&
                RangeOverlaps(c->RangeStart, c->RangeEnd, c->Slots[index].Offset.QuadPart))
                return index;
    if (!policyDrain)
        return NoSlot;
    for (auto index = c->Head; index != NoSlot && c->Slots[index].Epoch <= last; index = c->Slots[index].QueueNext)
        if (DrainCandidate(c, index))
            return index;
    return NoSlot;
}
// writesOnly: only offloaded write copies (whose blocks are still Filling) and page-file learners.
// Asynchronous lower TRIMs count only for trims: their cache effect is already
// applied and their fence keeps drains out; a forwarded write waits in OriginalIo.
// An offloaded ordered flush never counts: it pins nothing and waits only for the drain.
// Page-file learners (plan 219) count unless learners is false: they pin nothing either, so a whole-table
// wait that only protects pins and copies (TRIM, QueueCache's own controls) must not wait for the backlog.
static bool PagingReadsOverlap(QC_CACHE* c, LONGLONG first, LONGLONG end, bool writesOnly = false, bool trims = false,
                               bool learners = true)
{
    bool overlap = false;
    KIRQL irql;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    for (const auto& read : c->PagingReads)
        if (read.Irp && !read.Flush && (!writesOnly || read.Write) && (trims || !read.Trim) &&
            (learners || !read.Learn) && read.Start < end && read.End > first)
        {
            overlap = true;
            break;
        }
    KeReleaseSpinLock(&c->PagingLock, irql);
    return overlap;
}
// Called by the request worker with Mutex released. Offloaded reads depend only
// on Mutex and lower completion, so this wait cannot form a cycle with the worker.
// A blocked write may service/offload further independent reads; those exclude
// the blocked range, so the overlapping set only shrinks. A full wait (no range)
// never services, so it cannot be extended indefinitely by new offloads.
static void WaitForPagingReads(QC_CACHE* c, LONGLONG first, LONGLONG end, PIRP blockedWrite,
                               volatile LONG64* counter, bool writesOnly = false, bool trims = false,
                               bool learners = true)
{
    bool counted = false;
    for (;;)
    {
        KeClearEvent(&c->PagingDone);
        if (!PagingReadsOverlap(c, first, end, writesOnly, trims, learners))
            return;
        if (!counted)
        {
            if (counter)
                InterlockedIncrement64(counter);
            counted = true;
        }
        if (blockedWrite && c->ServiceReads && c->ServiceReads(c->ServiceContext, blockedWrite))
            continue;
        LARGE_INTEGER interval;
        interval.QuadPart = -1000000;
        if (blockedWrite && c->RequestAvailable)
        {
            PVOID objects[] = {&c->PagingDone, c->RequestAvailable};
            KeWaitForMultipleObjects(2, objects, WaitAny, Executive, KernelMode, FALSE, &interval, nullptr);
        }
        else
            KeWaitForSingleObject(&c->PagingDone, Executive, KernelMode, FALSE, &interval);
    }
}
// QueueLock held by the idle request worker. Check pending flushes and faults in the
// same publication: the last flush could fail and leave the table during this check.
bool QcCacheCanBypass(QC_CACHE* c)
{
    KIRQL irql;
    KeAcquireSpinLock(&c->SnapshotLock, &irql);
    const auto& state = c->Snapshot;
    const auto& work = c->DiagnosticsSnapshot;
    const bool idle = !(state.Flags & (1UL | 4UL | 16UL)) && NT_SUCCESS(state.LastError) &&
                      !state.DirtyBytes && !state.InFlightBytes && work.DrainEpoch == work.WriteEpoch &&
                      !work.OrderedTrimsPending && !work.OrderedFlushesPending &&
                      !work.PagingLearnPending && !work.SnapshotPreparationsPending;
    KeReleaseSpinLock(&c->SnapshotLock, irql);
    if (!idle)
        return false;
    // Unlike range overlap, this includes zero-length flush and preparation entries.
    // Only this worker inserts. A preparation hands off before freeing its entry.
    bool busy = false;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    for (const auto& entry : c->PagingReads)
        if (entry.Irp)
        {
            busy = true;
            break;
        }
    KeReleaseSpinLock(&c->PagingLock, irql);
    return !busy;
}
// Offloaded range owners, including asynchronous lower TRIMs (teardown, media changes).
void QcCacheWaitPagingReads(QC_CACHE* c)
{
    WaitForPagingReads(c, MINLONGLONG, MAXLONGLONG, nullptr, &c->PagingOffloadIdleWaits, false, true);
}
// Called with Mutex released. Read service may perform one independent page-in;
// waking on RequestAvailable is essential when a drainer needs that page-in.
static void WaitForCacheProgress(QC_CACHE* c, PIRP blockedRequest)
{
    if (c->ServiceReads && c->ServiceReads(c->ServiceContext, blockedRequest))
        return;
    LARGE_INTEGER interval;
    interval.QuadPart = -1000000;
    if (c->RequestAvailable)
    {
        PVOID objects[] = {&c->Changed, c->RequestAvailable};
        KeWaitForMultipleObjects(2, objects, WaitAny, Executive, KernelMode, FALSE, &interval, nullptr);
    }
    else
        KeWaitForSingleObject(&c->Changed, Executive, KernelMode, FALSE, &interval);
}
// Mutex held; released while waiting. Changed is one manual-reset event that several threads clear before they wait,
// so a waiter can miss its signal: every wait on it is timed and the caller checks its condition again. No request is
// serviced meanwhile (WaitForCacheProgress does that for the request worker).
static void WaitForChange(QC_CACHE* c)
{
    KeClearEvent(&c->Changed);
    ReleaseCache(c);
    LARGE_INTEGER interval;
    interval.QuadPart = -1000000;
    KeWaitForSingleObject(&c->Changed, Executive, KernelMode, FALSE, &interval);
    AcquireCache(c);
}
// Mutex held; released while waiting. Freeing the cache's memory restarts the group numbers. A TRIM can seal a group
// while the cache is disabled, so drainer zero may still be flushing it: let that finish first (plan 197).
static void WaitForGroupFlush(QC_CACHE* c)
{
    while (c->EpochFlushInFlight && !c->Gone)
        WaitForChange(c);
}
// Strict (#16): pieces of unwritten data the drain completes per second of time with drain writes in
// flight (idle gaps excluded), over windows of at least half a second; a window that completed fewer
// than 8 pieces (a long contiguous run) keeps the previous rate. Mutex held, after a completed batch.
static void MeasurePieceRate(QC_CACHE* c, ULONG pieces)
{
    const auto now = KeQueryInterruptTime();
    c->PieceRateDone += pieces;
    c->PieceRateTime += now - c->DrainBusySince;
    c->DrainBusySince = now;
    if (c->PieceRateTime < 5000000) // 100 ns units
        return;
    if (c->PieceRateDone >= 8)
    {
        const auto rate = c->PieceRateDone * 10000000 / c->PieceRateTime;
        c->PiecesPerSecond = c->PiecesPerSecond ? (c->PiecesPerSecond + rate) / 2 : rate;
    }
    c->PieceRateDone = c->PieceRateTime = 0;
}
static void Drainer(PVOID context)
{
    auto worker = static_cast<QC_DRAIN_WORKER*>(context);
    auto c = worker->Cache;
    for (;;)
    {
        AcquireCache(c);
        if (c->Stop)
        {
            ReleaseCache(c);
            break;
        }
        if (worker->Number >= c->Options.Parallelism)
        {
            // Unused drainer. It must not clear Wake: that re-armed the shared event
            // for every cached write, whose signal then woke this thread to contend
            // for Mutex (about one wake-up per write while the others drained).
            ReleaseCache(c);
            LARGE_INTEGER interval;
            interval.QuadPart = -1000000; // Parallelism changes only at a disabled boundary.
            KeWaitForSingleObject(&c->Stopping, Executive, KernelMode, FALSE, &interval);
            continue;
        }
        // Ordered Fast (plan 216): a queued TRIM is the lower effect of its own group. Once every
        // earlier group and its flush are on the disk, drainer zero sends it here, in order; that
        // group's flush follows below. Its caller completed when it was queued.
        ULONG queued = QcTrimFenceSlots;
        if (worker->Number == 0 && c->QueuedTrims && FlushOrdering(c) && !c->TrimPaused && !c->EpochFlushInFlight &&
            !c->State.InFlightBytes && NT_SUCCESS(c->State.LastError) && !c->Gone)
            for (ULONG i = 0; i < QcTrimFenceSlots && queued == QcTrimFenceSlots; ++i)
                if (c->TrimFences[i].Queued && !c->TrimFences[i].Sending && c->TrimFences[i].Epoch <= c->DrainEpoch)
                    queued = i;
        if (queued != QcTrimFenceSlots)
        {
            // Sending keeps the entry and its immutable ranges alive without the lock.
            auto& fence = c->TrimFences[queued];
            fence.Sending = TRUE;
            const auto ranges = fence.Ranges;
            const auto count = fence.Count;
            const auto flags = fence.Flags;
            Publish(c);
            ReleaseCache(c);
            bool sent;
            const auto status = SendQueuedTrim(c, ranges, count, flags, &sent);
            FinishAsyncTrim(c, queued, status, sent);
            continue;
        }
        // Only drainer zero advances a sealed group. No later group can submit
        // writes until this lower flush completes successfully. The foreground
        // owner may meanwhile admit later versions entirely in RAM.
        bool epochOperation = false;
        for (const auto& fence : c->TrimFences)
            epochOperation |= fence.Ranges && fence.Epoch <= c->DrainEpoch;
        if (worker->Number == 0 && FlushOrdering(c) && !c->TrimPaused &&
            !c->EpochFlushInFlight && c->DrainEpoch < c->WriteEpoch &&
            !c->State.InFlightBytes && !epochOperation &&
            (c->Head == NoSlot || c->Slots[c->Head].Epoch > c->DrainEpoch) &&
            NT_SUCCESS(c->State.LastError) && !c->Gone)
        {
#if QCACHE_LAB_CONTROLS
            if (c->FlushOrderMode == 2 && !c->EpochNeedsFlush)
            {
                // Every write of this group was forced to stable media and has completed.
                ++c->Diagnostics.EpochWriteThroughGroups;
                AdvanceFrontier(c);
                Publish(c);
                KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
                WakeDrainers(c);
                ReleaseCache(c);
                continue;
            }
#endif
            c->EpochFlushInFlight = TRUE;
            const auto resets = c->EpochResets;
#if QCACHE_LAB_CONTROLS
            const bool inject = c->InjectFault == 3;
            if (inject) c->InjectFault = 0;
#endif
            Publish(c);
            ReleaseCache(c);
            const auto flushStart = c->Timing ? Tick() : 0;
            const auto status =
#if QCACHE_LAB_CONTROLS
                inject ? STATUS_IO_DEVICE_ERROR :
#endif
                LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
            const auto flushTicks = flushStart ? Tick() - flushStart : 0;
            AcquireCache(c);
            // The group numbers restarted meanwhile (only once the volume is gone, WaitForGroupFlush): this flush
            // belongs to none of today's groups, so it neither advances nor faults them. FreeSlots cleared the flag.
            const bool current = c->EpochResets == resets;
            if (current)
                c->EpochFlushInFlight = FALSE;
            c->Diagnostics.EpochFlushTicks += flushTicks;
            if (NT_SUCCESS(status))
            {
                ++c->Diagnostics.EpochFlushes;
                if (current)
                    AdvanceFrontier(c);
            }
            else
            {
                ++c->Diagnostics.EpochFlushFailures;
                if (current)
                    Fault(c, status); // Keep the boundary for explicit Retry, like a failed drain.
            }
            Publish(c);
            KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
            WakeDrainers(c);
            ReleaseCache(c);
            continue;
        }
        if (c->State.DirtyBytes == 0 || c->TrimPaused ||
            !NT_SUCCESS(c->State.LastError) || c->Gone)
        {
            KeClearEvent(&c->Wake);
            ReleaseCache(c);
            LARGE_INTEGER interval;
            interval.QuadPart = -1000000;
            KeWaitForSingleObject(&c->Wake, Executive, KernelMode, FALSE, &interval);
            continue;
        }
        bool pressure = c->Pressure != FALSE;
        auto now = NowMs();
        const bool drain = QcShouldDrain(c->Options,
                                         c->State.DirtyBytes,
                                         static_cast<ULONGLONG>(WriteLimit(c)) * Chunk,
                                         now - c->Slots[c->Head].DirtySince,
                                         now - c->LastWriteTime,
                                         c->Barrier || c->WriterWaiting || c->EpochWaiters || c->OrderedFlushes ||
                                             c->PagingLearners || c->SnapshotPreparations,
                                         pressure);
        c->Pressure = pressure;
        const bool fenceDrain = c->RangeDrain && !c->RangeForward;
        if (!drain && !fenceDrain)
        {
            Publish(c);
            KeClearEvent(&c->Wake);
            ReleaseCache(c);
            LARGE_INTEGER interval;
            interval.QuadPart = -1000000; // age/idle deadlines checked every 100 ms
            KeWaitForSingleObject(&c->Wake, Executive, KernelMode, FALSE, &interval);
            continue;
        }
        // QcLabReadAware: while foreground reads wait on the disk, keep at most that many
        // drain batches outstanding. Each outstanding byte delays a waiting read (plan 161).
        // Explicit barriers and paging-write fences keep full speed.
        const auto readAware = static_cast<ULONG>(InterlockedCompareExchange(&c->ReadAware, 0, 0));
        if (readAware && !c->Barrier && !fenceDrain && ReadPressure(c, now) && OutstandingBatches(c) >= readAware)
        {
            InterlockedIncrement64(&c->ReadAwareWaits);
            ReleaseCache(c);
            LARGE_INTEGER interval;
            interval.QuadPart = -10000; // 1 ms; the timer resolution may round it up
            KeWaitForSingleObject(&c->Stopping, Executive, KernelMode, FALSE, &interval);
            continue;
        }
        // Gather disk-adjacent blocks into a preallocated staging buffer. Their RAM
        // addresses need not be adjacent. Always choose the oldest version of each
        // address so a later completion can never overwrite newer data on disk.
        // The oldest eligible block remains the fairness anchor. Gather forward
        // by address below; never scan the whole cache under the mutex.
        const auto selectionStart = c->Timing ? Tick() : 0;
        // Distinct disk ranges can drain concurrently. Never issue a newer version
        // while an older write to that address is still outstanding. A range fence
        // prioritizes its overlap without freezing unrelated eligible work.
        auto index = SelectDrainCandidate(c, drain);
        if (index == NoSlot)
        {
            if (selectionStart)
                c->Performance.DrainSelectionTicks += Tick() - selectionStart;
            KeClearEvent(&c->Wake);
            ReleaseCache(c);
            LARGE_INTEGER interval;
            interval.QuadPart = -1000000;
            KeWaitForSingleObject(&c->Wake, Executive, KernelMode, FALSE, &interval);
            continue;
        }
        // Arrival order can be random even when neighboring disk blocks are dirty.
        // Walk backwards by at most one batch before gathering forwards, keeping
        // the oldest eligible anchor in the batch and preserving version order.
        auto batchBlocks = c->Slots[index].ValidSectors == 255
                               ? min(c->Options.BatchKiB * 1024, c->DrainCapacity) / Chunk : 1UL;
        const bool batchOverlapsFence = c->RangeDrain &&
            RangeOverlaps(c->RangeStart, c->RangeEnd, c->Slots[index].Offset.QuadPart);
        auto backReason = &c->Performance.DrainBackLimit;
        if (c->Slots[index].ValidSectors != 255) backReason = &c->Performance.DrainBackPartial;
        for (ULONG back = 1; back < batchBlocks && c->Slots[index].Offset.QuadPart >= Chunk; ++back)
        {
            auto previous = FindOldestSlot(c, c->Slots[index].Offset.QuadPart - Chunk);
            if (previous == NoSlot) { backReason = &c->Performance.DrainBackGap; break; }
            if (c->Slots[previous].InFlight) { backReason = &c->Performance.DrainBackInFlight; break; }
            if (c->Slots[previous].Filling) { backReason = &c->Performance.DrainBackFilling; break; }
            if (c->Slots[previous].ValidSectors != 255) { backReason = &c->Performance.DrainBackPartial; break; }
            if (!QcEpochMayDrain(FlushOrdering(c), c->Slots[previous].Epoch, c->DrainEpoch))
            { backReason = &c->Performance.DrainBackFence; break; }
            if (FenceSplitsBatch(c, c->Slots[previous].Offset.QuadPart, batchOverlapsFence) ||
                TrimFenced(c, c->Slots[previous].Offset.QuadPart, c->Slots[previous].Epoch))
            { backReason = &c->Performance.DrainBackFence; break; }
            index = previous;
        }
        if (batchBlocks > 1 && c->Slots[index].Offset.QuadPart < Chunk)
            backReason = &c->Performance.DrainBackBoundary;
        ++*backReason;
        auto first = &c->Slots[index];
        QC_SLOT io = *first;
        ULONG selected[MaxBatchBytes / Chunk];
        ULONG merged = 0;
        io.Buffer = c->DrainBuffer + worker->Number * c->DrainCapacity;
        io.Length = 0;
        // Exactly one terminal reason per submitted batch; counters do not change selection.
        auto endReason = &c->Performance.DrainEndLimit;
        while (index != NoSlot && merged < batchBlocks)
        {
            auto slot = &c->Slots[index];
            if (slot->InFlight) { endReason = &c->Performance.DrainEndInFlight; break; }
            if (slot->Filling) { endReason = &c->Performance.DrainEndFilling; break; }
            if (!QcEpochMayDrain(FlushOrdering(c), slot->Epoch, c->DrainEpoch))
            { endReason = &c->Performance.DrainEndFence; break; }
            if (merged && slot->ValidSectors != 255)
            { endReason = &c->Performance.DrainEndPartial; break; }
            if (FenceSplitsBatch(c, slot->Offset.QuadPart, batchOverlapsFence) || TrimFenced(c, slot->Offset.QuadPart, slot->Epoch))
            { endReason = &c->Performance.DrainEndFence; break; }
            selected[merged++] = index;
            slot->InFlight = TRUE;
            ++slot->Pins;
            io.Length += Chunk;
            index = FindOldestSlot(c, io.Offset.QuadPart + io.Length);
        }
        if (io.ValidSectors != 255) endReason = &c->Performance.DrainPartialAnchor;
        else if (merged < batchBlocks && index == NoSlot)
        {
            endReason = &c->Performance.DrainEndGap;
            const auto neighbor = FindSlot(c, io.Offset.QuadPart + io.Length);
            if (neighbor == NoSlot) ++c->Performance.DrainGapAbsent;
            else if (c->Slots[neighbor].Filling) ++c->Performance.DrainGapFilling;
            else if (c->Slots[neighbor].ValidSectors == 255) ++c->Performance.DrainGapCleanFull;
            else ++c->Performance.DrainGapCleanPartial;
        }
        ++*endReason;
        const auto transferBytes = io.ValidSectors == 255 ? io.Length : QcValidBytes(io.ValidSectors);
        if (transferBytes <= 65536) ++c->Performance.DrainSizeSmall;
        else if (transferBytes <= 1048576) ++c->Performance.DrainSizeMedium;
        else ++c->Performance.DrainSizeLarge;
        if (!c->State.InFlightBytes)
            c->DrainBusySince = KeQueryInterruptTime(); // The disk starts writing (MeasurePieceRate).
#if QCACHE_LAB_CONTROLS
        bool writeThrough = false;
#endif
        if (FlushOrdering(c))
        {
            c->Diagnostics.EpochMaxSubmitted = max(c->Diagnostics.EpochMaxSubmitted, c->Slots[selected[0]].Epoch);
#if QCACHE_LAB_CONTROLS
            const bool sealed = c->DrainEpoch < c->WriteEpoch;
            writeThrough = QcWriteThroughGroup(c->FlushOrderMode, c->LowerWriteThrough != FALSE, sealed, c->EpochNeedsFlush != FALSE,
                                               sealed ? FrontierGroupBytes(c, QcWriteThroughGroupBytes) : MAXULONGLONG);
            if (writeThrough)
                ++c->Diagnostics.EpochWriteThroughWrites;
            else
                c->EpochNeedsFlush = TRUE;
#endif
        }
        c->State.InFlightBytes += transferBytes;
        worker->InFlightStart = io.Offset.QuadPart;
        worker->InFlightEnd = io.Offset.QuadPart + io.Length;
#if QCACHE_LAB_CONTROLS
        // Lab gate (one shot): keep this overlapping batch in flight, after its
        // lower write completed, for a bounded hold. Newer overlapping direct
        // writes must wait for its retirement, not merely for its submission.
        ULONG gateHoldMs = 0, gateInject = 0;
        if (c->LabGateState == QcLabGateArmed &&
            LabGateOverlaps(c, io.Offset.QuadPart, io.Offset.QuadPart + io.Length))
        {
            c->LabGateState = QcLabGateHolding;
            gateHoldMs = c->LabGateHoldMs;
            // Report failure (4) or a short transfer (5) for the real lower write:
            // for a sparse version, on its LAST run, after earlier runs landed.
            gateInject = c->LabGateMode == 1 ? 4UL : c->LabGateMode == 2 ? 5UL : 0UL;
            InterlockedIncrement64(&c->LabGateHits);
        }
        auto delay = c->DelayMs;
        auto inject = c->InjectFault == 1 || c->InjectFault == 2 || c->InjectFault == 4 || c->InjectFault == 5 ||
                              c->InjectFault == 8
                          ? c->InjectFault
                          : 0;
        if (inject)
            c->InjectFault = 0;
#endif
        ++c->Performance.DrainBatches;
        c->Performance.DrainBytes += transferBytes;
        if (selectionStart)
            c->Performance.DrainSelectionTicks += Tick() - selectionStart;
        Publish(c);
        ReleaseCache(c);
        // InFlight + Pins keep these exact payload versions immutable and alive.
        const auto copyStart = c->Timing ? Tick() : 0;
        for (ULONG i = 0; i < merged; ++i)
            RtlCopyMemory(io.Buffer + i * Chunk, c->Slots[selected[i]].Buffer, Chunk);
        const auto copyTicks = copyStart ? Tick() - copyStart : 0;
        const auto lowerStart = c->Timing ? Tick() : 0;
#if QCACHE_LAB_CONTROLS
        if (delay)
        {
            LARGE_INTEGER interval;
            interval.QuadPart = -10000LL * delay;
            KeDelayExecutionThread(KernelMode, FALSE, &interval);
        }
        // Lab-only synthetic failure/short-completion path, deliberately identified in controls.
        auto status = inject == 1   ? STATUS_IO_DEVICE_ERROR
                      : inject == 2 ? STATUS_DEVICE_DATA_ERROR
                                    : STATUS_SUCCESS;
        if (gateHoldMs)
            RecordLabSequence(c, &c->LabGateOldSubmitSeq);
        if (NT_SUCCESS(status))
#else
        NTSTATUS status = STATUS_SUCCESS;
#endif
        {
            if (io.ValidSectors == 255)
#if QCACHE_LAB_CONTROLS
                status = LowerIo(c, IRP_MJ_WRITE, &io, inject ? inject : gateInject, writeThrough);
#else
                status = LowerIo(c, IRP_MJ_WRITE, &io);
#endif
            else
            {
                // Sparse writes own only these sectors. Issue contiguous valid runs;
                // never read-modify-write unknown neighbours. The version stays pinned
                // and InFlight until EVERY run succeeds; failure retains the whole
                // version for ordered retry (already written runs are idempotent).
                NT_ASSERT(merged == 1 && io.ValidSectors != 0);
                for (ULONG sector = 0; sector < 8 && NT_SUCCESS(status);)
                {
                    if (!(io.ValidSectors & (1UL << sector))) { ++sector; continue; }
                    const auto firstSector = sector;
                    while (sector < 8 && (io.ValidSectors & (1UL << sector))) ++sector;
                    auto part = io;
                    part.Offset.QuadPart += firstSector * 512;
                    part.Buffer += firstSector * 512;
                    part.Length = (sector - firstSector) * 512;
#if QCACHE_LAB_CONTROLS
                    const bool lastRun = sector == 8 || !(io.ValidSectors >> sector);
                    status = LowerIo(c, IRP_MJ_WRITE, &part, inject ? inject : lastRun ? gateInject : 0, writeThrough);
                    inject = 0;
#else
                    status = LowerIo(c, IRP_MJ_WRITE, &part);
#endif
                }
            }
        }
        const auto lowerTicks = lowerStart ? Tick() - lowerStart : 0;
#if QCACHE_LAB_CONTROLS
        if (gateHoldMs)
        {
            RecordLabSequence(c, &c->LabGateOldLowerDoneSeq);
            LARGE_INTEGER interval;
            interval.QuadPart = -10000LL * gateHoldMs;
            KeDelayExecutionThread(KernelMode, FALSE, &interval);
        }
#endif
        const auto retirementStart = c->Timing ? Tick() : 0;
        AcquireCache(c);
        c->Performance.LowerIoTicks += lowerTicks;
        c->Performance.DrainCopyTicks += copyTicks;
        c->State.InFlightBytes -= transferBytes;
        worker->InFlightStart = worker->InFlightEnd = 0;
        for (ULONG i = 0; i < merged; ++i)
        {
            c->Slots[selected[i]].InFlight = FALSE;
            --c->Slots[selected[i]].Pins;
        }
        if (NT_SUCCESS(status))
        {
            ++c->LowerWrites;
            if (merged > 1)
                ++c->BatchedWrites;
            c->State.DirtyBytes -= transferBytes;
            c->DirtySlots -= merged;
            c->State.DrainedBytes += transferBytes;
            ULONG pieces = 0;
            for (ULONG i = 0; i < merged; ++i)
            {
                auto completedIndex = selected[i];
                auto slot = &c->Slots[completedIndex];
                if (slot->PieceStart)
                {
                    slot->PieceStart = FALSE;
                    --c->StrictPieces;
                    ++pieces;
                }
                const bool retain = c->Enabled && (c->Options.Retention & QcRetainWrites) &&
                                    FindSlot(c, slot->Offset.QuadPart) == completedIndex;
                if (retain || slot->Pins)
                {
                    Unlink(c, completedIndex);
                    slot->Dirty = FALSE;
                    slot->ReadClass = FALSE;
                    Link(c, completedIndex);
                    if (!retain)
                        RetireClean(c, completedIndex); // A read still copies it: out of the index until it unpins.
                }
                else
                    RetireSlot(c, completedIndex);
            }
            MeasurePieceRate(c, pieces);
            if (retirementStart)
                c->Performance.DrainRetirementTicks += Tick() - retirementStart;
            Publish(c);
            KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
        }
        else
        {
            if (retirementStart)
                c->Performance.DrainRetirementTicks += Tick() - retirementStart;
            Fault(c, status); // Keep the dirty slot and stop retries until explicit recovery.
        }
#if QCACHE_LAB_CONTROLS
        if (gateHoldMs)
        {
            RecordLabSequence(c, &c->LabGateOldRetireSeq);
            if (c->LabGateState == QcLabGateHolding)
                c->LabGateState = QcLabGateReleased;
            KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
        }
#endif
        WakeDrainers(c);
        ReleaseCache(c);
    }
    PsTerminateSystemThread(STATUS_SUCCESS);
}
// Stabilization R5: the offloaded-request threads and the drainers exist only while the cache needs them
// (QcCacheNeedsWorkers); an inactive volume has only its request worker. The request worker has them started
// (EnsureWorkers, before Configure or an ordering selection) and stopped (SettleWorkers, after a release, a
// failed Configure or ordering turned off), each time on a work item it waits for (ChangeWorkers); removal
// stops them in QcCacheDestroy after it exited. Only the request worker offloads, so offload decisions read this
// without the lock. A change runs inside a QueueCache control, which blocks offloads (OffloadBlocked), so reads
// the worker serves meanwhile are never offloaded to a half-started or stopping set.
static bool WorkersRunning(QC_CACHE* c)
{
    return ReadNoFence(&c->WorkerState) == QcWorkersRunning;
}
// Not on the request worker (see ChangeWorkers), Mutex not held: asks every optional thread to exit and joins it.
// A drainer leaves at its next loop, after any batch it is writing; an offloaded-request thread first finishes
// every entry still queued. reuse: then restore the never-started state, so StartWorkers can begin again;
// QcCacheDestroy leaves the cache stopped.
static void StopWorkers(QC_CACHE* c, bool reuse)
{
    AcquireCache(c);
    InterlockedExchange(&c->WorkerState, QcWorkersStopping);
    c->Stop = TRUE;
    WakeDrainers(c);
    KeSetEvent(&c->Stopping, IO_NO_INCREMENT, FALSE);
    ReleaseCache(c);
    // Remove-lock drain (or the control's wait for every offloaded entry but an ordered flush or snapshot
    // preparation) already completed every other offloaded IRP; a thread still finishes any queued entry before it
    // observes PagingStop (a flush whose wait is met still flushes: WaitForFlushEpoch).
    KIRQL irql;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    c->PagingStop = TRUE;
    KeReleaseSpinLock(&c->PagingLock, irql);
    // PagingWork wakes one thread; each stopping thread passes it on.
    KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
    for (auto& reader : c->ReadThreads)
        if (reader.Thread)
        {
            ZwWaitForSingleObject(reader.Thread, FALSE, nullptr);
            ZwClose(reader.Thread);
            reader.Thread = nullptr;
        }
    for (auto& worker : c->Workers)
        if (worker.Thread)
        {
            ZwWaitForSingleObject(worker.Thread, FALSE, nullptr);
            ZwClose(worker.Thread);
            worker.Thread = nullptr;
        }
    if (!reuse)
        return;
    // Every thread has exited, so nothing waits on these now. Left set, Stopping would spin the next set's unused
    // drainers, and PagingWork would wake an offloaded-request thread for nothing.
    KeClearEvent(&c->Stopping);
    KeClearEvent(&c->PagingWork);
    KeAcquireSpinLock(&c->PagingLock, &irql);
    c->PagingStop = FALSE;
    KeReleaseSpinLock(&c->PagingLock, irql);
    AcquireCache(c);
    c->Stop = FALSE;
    InterlockedExchange(&c->WorkerState, QcWorkersNone);
    ReleaseCache(c);
}
// Not on the request worker (see ChangeWorkers), Mutex not held: creates every offloaded-request thread and
// drainer of a cache that has none. They are Running only once all exist. A failed creation (or lab faults
// 12-14, once) joins those already created and restores the never-started state, so the cache stays as it was
// and the caller fails with this status.
static NTSTATUS StartWorkers(QC_CACHE* c)
{
    const auto drainers = static_cast<ULONG>(RTL_NUMBER_OF(c->Workers));
    AcquireCache(c);
    if (c->WorkerState != QcWorkersNone)
    {
        NT_ASSERT(c->WorkerState == QcWorkersRunning);
        ReleaseCache(c);
        return STATUS_SUCCESS;
    }
#if QCACHE_LAB_CONTROLS
    // Lab: the creation (counted over both sets) that fails as if PsCreateSystemThread had; MAXULONG: none.
    const auto fault = c->InjectFault;
    const auto failAt = fault == QcLabWorkerStartFirst ? 0UL
                        : fault == QcLabWorkerStartMiddle ? QcReadThreads / 2
                        : fault == QcLabWorkerStartLast ? QcReadThreads + drainers - 1 : MAXULONG;
    if (failAt != MAXULONG)
        c->InjectFault = 0;
    ULONG created = 0;
#endif
    InterlockedExchange(&c->WorkerState, QcWorkersStarting);
    ReleaseCache(c);
    OBJECT_ATTRIBUTES attrs;
    InitializeObjectAttributes(&attrs, nullptr, OBJ_KERNEL_HANDLE, nullptr, nullptr);
    NTSTATUS status = STATUS_SUCCESS;

    for (auto& reader : c->ReadThreads)
    {
        reader.Cache = c;
        status =
#if QCACHE_LAB_CONTROLS
            created++ == failAt ? STATUS_INSUFFICIENT_RESOURCES :
#endif
            PsCreateSystemThread(&reader.Thread, THREAD_ALL_ACCESS, &attrs, nullptr, nullptr, PagingReader, &reader);
        if (!NT_SUCCESS(status))
        {
            reader.Thread = nullptr;
            break;
        }
    }
    // InFlightStart/End stay equal: a drainer clears them before it releases Mutex after each batch.
    for (ULONG i = 0; NT_SUCCESS(status) && i < drainers; ++i)
    {
        auto worker = &c->Workers[i];
        worker->Cache = c;
        worker->Number = i;
        status =
#if QCACHE_LAB_CONTROLS
            created++ == failAt ? STATUS_INSUFFICIENT_RESOURCES :
#endif
            PsCreateSystemThread(&worker->Thread, THREAD_ALL_ACCESS, &attrs, nullptr, nullptr, Drainer, worker);
        if (!NT_SUCCESS(status))
            worker->Thread = nullptr;
    }
    if (!NT_SUCCESS(status))
    {
        StopWorkers(c, true);
        return status;
    }
    AcquireCache(c);
    InterlockedExchange(&c->WorkerState, QcWorkersRunning);
    ReleaseCache(c);
    return STATUS_SUCCESS;
}
struct QC_WORKER_CHANGE
{
    QC_CACHE* Cache;
    bool Start;
    NTSTATUS Status;
    KEVENT Returned;
};
static IO_WORKITEM_ROUTINE ChangeWorkersItem;
static void ChangeWorkersItem(PDEVICE_OBJECT, PVOID context)
{
    auto change = static_cast<QC_WORKER_CHANGE*>(context);
    if (change->Start)
        change->Status = StartWorkers(change->Cache);
    else
        StopWorkers(change->Cache, true);
    KeSetEvent(&change->Returned, IO_NO_INCREMENT, FALSE); // change lives on the waiting worker's stack: last use.
}
// Request worker, Mutex not held. Creating, joining and closing threads runs pageable kernel code. A page fault on
// this worker would queue its own page-in behind itself (a kernel or driver image is not the page file, so
// dispatch does not forward it), so a system work item makes the change while this worker serves page-ins and
// RAM hits, as for lower calls (CallLowerAndWait). Without the work item (its allocation failed at attach) the
// change never runs here, where a routed page-in would wait behind it: a start fails, so Configure or the ordering
// selection fails with the cache unchanged; a stop is skipped, leaving threads without memory or ordering (as
// before R5) until QcCacheDestroy joins them.
static NTSTATUS ChangeWorkers(QC_CACHE* c, bool start)
{
    if (!c->LowerCallItem)
    {
        if (start)
        {
            DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                       "QueueCache: no cache threads on this volume: its work item was not allocated at attach\n");
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: cache threads kept until removal: no work item to stop them on\n");
        return STATUS_SUCCESS;
    }
    QC_WORKER_CHANGE change{c, start, STATUS_SUCCESS};
    KeInitializeEvent(&change.Returned, NotificationEvent, FALSE);
    IoQueueWorkItem(c->LowerCallItem, ChangeWorkersItem, DelayedWorkQueue, &change);
    while (!KeReadStateEvent(&change.Returned))
    {
        if (c->ServiceReads && c->RequestAvailable)
        {
            if (c->ServiceReads(c->ServiceContext, nullptr))
                continue;
            PVOID objects[] = {&change.Returned, c->RequestAvailable};
            KeWaitForMultipleObjects(2, objects, WaitAny, Executive, KernelMode, FALSE, nullptr, nullptr);
        }
        else
            KeWaitForSingleObject(&change.Returned, Executive, KernelMode, FALSE, nullptr);
    }
    KeWaitForSingleObject(&change.Returned, Executive, KernelMode, FALSE, nullptr); // As at the end of CallLowerAndWait.
    return change.Status;
}
// Request worker, Mutex not held: before a change that makes the cache need its optional threads.
static NTSTATUS EnsureWorkers(QC_CACHE* c)
{
    return WorkersRunning(c) ? STATUS_SUCCESS : ChangeWorkers(c, true);
}
// Request worker, Mutex not held: after a release, a Configure (a failed one leaves no memory) or an ordering
// selection, stops the optional threads once the cache no longer needs them. Every offloaded entry but an ordered
// flush or snapshot preparation has finished (the control waited for them); those finish before their thread exits,
// their wait met with ordering off. Nothing is dirty without memory. A removed volume keeps them until
// QcCacheDestroy.
static void SettleWorkers(QC_CACHE* c)
{
    AcquireCache(c);
    const bool idle = WorkersRunning(c) && !QcCacheNeedsWorkers(c->Capacity != 0, c->FlushOrderMode) && !c->Gone;
    ReleaseCache(c);
    if (idle)
        ChangeWorkers(c, false);
}
void QcCacheInitialize(QC_CACHE* c, PDEVICE_OBJECT self, PDEVICE_OBJECT lower)
{
    RtlZeroMemory(c, sizeof(*c));
    c->Lower = lower;
    c->Self = self;
    // Failing attach on the boot disk would stop Windows; forward inline instead.
    c->LowerCallItem = IoAllocateWorkItem(self);
    c->Head = c->Tail = c->OpenChunk = NoSlot;
    c->ChunkHead[0] = c->ChunkHead[1] = NoSlot;
    c->CleanHead[0] = c->CleanHead[1] = c->CleanTail[0] = c->CleanTail[1] = NoSlot;
    // Measured (plan 96, 1 MiB sequential RAM hits): prefetch +19-21% Q1; coalescing within a chunk
    // +33% Q1 and up to +11% Q8; together no loss. Bookkeeping (plan 120): 1M Q8T1 +7.9%, Q1T1 +4.5%,
    // four readers +3.5% in a same-build comparison. QcLabCopyFlags can still turn them off for A/B.
    c->CopyFlags = QcCopyPrefetch | QcCopyCoalesce | QcCopyBookkeeping | QcCopyOffloadMisses;
    // Read recall (readrecall.h) replaces bimodal insertion; QcLabReadRecall 0 restores it for A/B.
    c->ReadRecall = 1;
    c->ReadAware = QcDefaultReadAware;
    c->TrimMode = QcDefaultTrimMode;
    c->FlushOrderMode = QcDefaultFlushOrder;
    c->WriteEpoch = c->DrainEpoch = 1;
    LARGE_INTEGER frequency;
    KeQueryPerformanceCounter(&frequency);
    c->Performance.Frequency = frequency.QuadPart;
    c->Options = QcDefaultOptions();
    c->CallerPath = QcDefaultCallerPath;
    c->CallerBackoff = QcCallerPathWorkerWindow;
    c->Instance = InterlockedIncrement64(&NextInstance);
    InterlockedExchange64(&SharedMemoryBudget.LimitBytes, static_cast<LONG64>(MemoryLimit()));
    // A disk-class upper filter can accidentally be installed ABOVE partmgr.
    // Its generated background writes have no filesystem FileObject, so partmgr
    // rejects writes into mounted partitions. Stay usable as pass-through, but
    // refuse write-cache enablement before acknowledging any volatile data.
    UNICODE_STRING partitionManager = RTL_CONSTANT_STRING(L"\\Driver\\partmgr");
    auto current = lower;
    ObReferenceObject(current);
    while (current)
    {
        if (RtlEqualUnicodeString(&current->DriverObject->DriverName, &partitionManager, TRUE))
            c->BlockedPlacement = TRUE;
        auto next = IoGetLowerDeviceObject(current);
        ObDereferenceObject(current);
        current = next;
    }
    ExInitializePushLock(&c->Mutex);
    KeInitializeSpinLock(&c->SnapshotLock);
    KeInitializeEvent(&c->Wake, NotificationEvent, FALSE);
    KeInitializeEvent(&c->Changed, NotificationEvent, FALSE);
    KeInitializeEvent(&c->Stopping, NotificationEvent, FALSE);
    KeInitializeSpinLock(&c->PagingLock);
    KeInitializeSpinLock(&c->RangeLock);
    KeInitializeEvent(&c->PagingWork, SynchronizationEvent, FALSE);
    KeInitializeEvent(&c->PagingDone, NotificationEvent, FALSE);
    // WorkerState is QcWorkersNone (zero): no optional thread until the cache needs one (R5).
    Publish(c);
}
// Shared across disk instances, not a separate 4 GiB reservation per disk.
static void FreeSlots(QC_CACHE* c)
{
    ClearSafePaging(c, QcSafeAllocation);
    const auto reservation = c->State.BudgetBytes;
    if (c->Slots)
    {
        for (ULONG i = 0; i < c->Capacity; i += SlotsPerSlab)
            if (c->SlabMdls && c->SlabMdls[i / SlotsPerSlab] && c->Slots[i].Buffer)
                QcFreeLockedPages(c->SlabMdls[i / SlotsPerSlab], c->Slots[i].Buffer);
        ExFreePoolWithTag(c->Slots, Tag);
    }
    if (c->SlabMdls)
        ExFreePoolWithTag(c->SlabMdls, Tag);
    c->SlabMdls = nullptr;
    c->Count = c->CleanCount[0] = c->CleanCount[1] = 0;
    c->DirtySlots = c->StrictPieces = 0;
    c->WriteEpoch = c->DrainEpoch = 1;
    ++c->EpochResets;
    c->Diagnostics.EpochMaxSubmitted = 0;
    c->EpochHasWrites = c->EpochFlushInFlight = FALSE;
#if QCACHE_LAB_CONTROLS
    c->EpochNeedsFlush = FALSE;
#endif
    c->EpochWaiters = 0;
    c->CleanValidBytes[0] = c->CleanValidBytes[1] = 0;
    c->CleanHead[0] = c->CleanHead[1] = c->CleanTail[0] = c->CleanTail[1] = NoSlot;
    c->Slots = nullptr;
    c->Capacity = 0;
    if (c->Chunks)
        ExFreePoolWithTag(c->Chunks, Tag);
    c->Chunks = nullptr;
    c->Head = c->Tail = c->OpenChunk = NoSlot;
    c->ChunkHead[0] = c->ChunkHead[1] = NoSlot;
    if (c->Buckets)
        ExFreePoolWithTag(c->Buckets, Tag);
    c->Buckets = nullptr;
    if (c->Recall)
        ExFreePoolWithTag(c->Recall, Tag);
    c->Recall = nullptr;
    c->RecallSets = 0;
    if (c->DrainBuffer)
        ExFreePoolWithTag(c->DrainBuffer, Tag);
    c->DrainBuffer = nullptr;
    c->State.ReservedBytes = c->State.PayloadCapacity = c->State.BudgetBytes = 0;
    QcReleaseMemory(&SharedMemoryBudget, reservation); // Account pages until they are actually freed.
}
NTSTATUS QcCacheBarrier(QC_CACHE* c, BOOLEAN disable, QC_BARRIER_REASON reason, PIRP request, ULONG code)
{
    AcquireCache(c);
    ++c->Diagnostics.BarrierReasons[static_cast<ULONG>(reason) - 1];
    c->Diagnostics.LastReason = reason;
    c->Diagnostics.LastMajor = 0;
    c->Diagnostics.LastCode = code;
    c->Diagnostics.LastOffset = 0;
    c->Diagnostics.LastLength = 0;
    if (request)
    {
        auto stack = IoGetCurrentIrpStackLocation(request);
        c->Diagnostics.LastMajor = stack->MajorFunction;
        if (stack->MajorFunction == IRP_MJ_READ || stack->MajorFunction == IRP_MJ_WRITE)
        {
            c->Diagnostics.LastOffset = stack->Parameters.Read.ByteOffset.QuadPart;
            c->Diagnostics.LastLength = stack->Parameters.Read.Length;
        }
        else if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL)
            c->Diagnostics.LastCode = code ? code : stack->Parameters.DeviceIoControl.IoControlCode;
    }
    if (disable)
    {
        ClearSafePaging(c, QcSafeDisable);
        c->Enabled = FALSE;
    }
    c->Barrier = TRUE;
    c->Performance.Phase = QcDrainPhase;
    Publish(c);
    // For power-down QcCacheProcess has blocked new offloads and waited out
    // the range owners. Under Mutex, check ownership and clear Changed before
    // retirement can publish a failure and signal it. Wait without locks.
    const bool powerDown = reason == QcPowerBarrier;
    for (;;)
    {
        const bool pending = QcBarrierHasPending(FlushOrdering(c), c->State.DirtyBytes != 0,
            c->EpochFlushInFlight != FALSE, c->Head != NoSlot, c->TrimFenceCount != 0, c->DrainEpoch, c->WriteEpoch);
        if (!QcBarrierMustWait(*c, pending, NT_SUCCESS(c->State.LastError) && !c->Gone, powerDown))
            break;
        KeClearEvent(&c->Changed);
        WakeDrainers(c);
        ReleaseCache(c);
        WaitForCacheProgress(c, nullptr);
        AcquireCache(c);
    }
    // A flush already past its epoch wait may have been the first operation to fail.
    auto status = c->Gone ? STATUS_DEVICE_NOT_CONNECTED : c->State.LastError;
    c->Performance.Phase = QcLowerFlushPhase;
    Publish(c);
#if QCACHE_LAB_CONTROLS
    bool inject = c->InjectFault == 3;
    if (inject)
        c->InjectFault = 0;
#endif
    ReleaseCache(c);
    if (NT_SUCCESS(status))
        status =
#if QCACHE_LAB_CONTROLS
            inject ? STATUS_IO_DEVICE_ERROR :
#endif
            LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
    AcquireCache(c);
    if (NT_SUCCESS(status))
    {
        ++c->State.Flushes;
        if (FlushOrdering(c))
        {
            if (c->WriteEpoch == MAXULONGLONG)
            {
                status = STATUS_INTEGER_OVERFLOW;
                Fault(c, status);
            }
            else
            {
                c->DrainEpoch = ++c->WriteEpoch;
                c->EpochHasWrites = FALSE;
#if QCACHE_LAB_CONTROLS
                c->EpochNeedsFlush = FALSE;
#endif
            }
        }
    }
    else if (NT_SUCCESS(c->State.LastError))
        Fault(c, status);
    if (disable && NT_SUCCESS(status))
    {
        ClearClean(c);
        ++c->Generation;
    }
    c->Barrier = FALSE;
    c->Performance.Phase = QcRequestPhase;
    Publish(c);
    ReleaseCache(c);
    return status;
}
bool QcCacheDisconnect(QC_CACHE* c, QC_STATE* snapshot)
{
    // Read/Write admission checks Gone while holding Mutex. Taking the same
    // lock makes this the cutoff: previously pinned/copied requests retain
    // their ownership, but later requests cannot start from RAM.
    AcquireCache(c);
    ClearSafePaging(c, QcSafeRemoval);
    const bool first = !InterlockedExchange(&c->Gone, TRUE);
    Publish(c);
    if (snapshot)
        *snapshot = c->State;
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    WakeDrainers(c);
    ReleaseCache(c);
    KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
    return first;
}
void QcCacheDestroy(QC_CACHE* c)
{
    // The request worker has exited (or never started), so this thread may join: none, all, or none again.
    StopWorkers(c, false);
    if (c->State.DirtyBytes)
        DbgPrintEx(DPFLTR_IHVDRIVER_ID,
                   DPFLTR_ERROR_LEVEL,
                   "QueueCache removed with %llu dirty bytes; status 0x%08X\n",
                   c->State.DirtyBytes,
                   c->State.LastError);
    // Offload threads finished every asynchronous TRIM before exiting. A queued ordered TRIM that
    // never reached its turn is dropped with the volatile data before it; sending none is safe.
    for (auto& fence : c->TrimFences)
        if (fence.Ranges)
        {
            ExFreePoolWithTag(fence.Ranges, Tag);
            fence.Ranges = nullptr;
            fence.Queued = fence.Sending = FALSE;
        }
    c->TrimFenceCount = c->QueuedTrims = 0;
    FreeSlots(c); // Surprise removal cannot promise volatile data survival.
    if (c->LowerCallItem)
    {
        IoFreeWorkItem(c->LowerCallItem);
        c->LowerCallItem = nullptr;
    }
}
static NTSTATUS Configure(QC_CACHE* c, ULONGLONG budget)
{
    if (c->OwnedRamDevice) return STATUS_NOT_SUPPORTED;
    // R9: this volume would not get the shutdown request that writes a cache's data to the disk, so it keeps passing
    // I/O through. Before any memory or thread: without memory nothing can be enabled, dirty or reported active.
    if (!c->ShutdownRegistered)
    {
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: no cache on this volume: its shutdown notification was not registered at attach\n");
        return QcCachingUnavailable;
    }
    if (budget < (1ULL << 20) || budget > MaxCacheBytes)
        return STATUS_INVALID_PARAMETER;
    // R5: the drainers and offloaded-request threads exist before the cache has memory; if this fails, nothing
    // changed. Control stops them again when the configuration fails (SettleWorkers).
    const auto started = EnsureWorkers(c);
    if (!NT_SUCCESS(started))
        return started;
    AcquireCache(c);
    WaitForGroupFlush(c); // As QcRelease: FreeSlots restarts the group numbers.
    if (c->Gone)
    {
        ReleaseCache(c);
        return STATUS_DEVICE_NOT_CONNECTED;
    }
    if (c->Enabled || c->State.DirtyBytes || c->State.InFlightBytes || !NT_SUCCESS(c->State.LastError))
    {
        ReleaseCache(c);
        return STATUS_DEVICE_BUSY;
    }
#if QCACHE_LAB_CONTROLS
    const auto allocationFault = c->InjectFault == 6 || c->InjectFault == 7 ? c->InjectFault : 0;
    if (allocationFault)
        c->InjectFault = 0;
#endif
    FreeSlots(c);
    if (!QcReserveMemory(&SharedMemoryBudget, budget))
    {
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    c->State.BudgetBytes = budget;
    // Include both page-rounded descriptor and hash-index allocations in the hard budget.
    c->DrainCapacity = QcDrainCapacityForBudget(budget, RTL_NUMBER_OF(c->Workers), MaxBatchBytes);
    auto stagingBytes = c->DrainCapacity * RTL_NUMBER_OF(c->Workers);
    // Reserve the page-rounded slab-handle table first (one PMDL per slab).
    const auto slabTableReserve = ((budget / SlabBytes + 1) * sizeof(PMDL) + PAGE_SIZE - 1) & ~(static_cast<ULONGLONG>(PAGE_SIZE) - 1);
    // Per slot: descriptor, hash bucket and read-recall entry (readrecall.h).
    const auto slabCost = SlabBytes + SlotsPerSlab * (sizeof(QC_SLOT) + 2 * sizeof(ULONG)) + sizeof(QC_CHUNK) +
        QcLockedPageMetadataBytes(SlabBytes, 1);
    // Four page-rounded tables (descriptors, index, chunks, recall) each round up by less than a page.
    const auto slabs = QcCacheSlabCount(budget, stagingBytes, 4 * PAGE_SIZE + slabTableReserve, slabCost);
    if (!slabs || slabs > MAXULONG / SlotsPerSlab)
    {
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    auto n = static_cast<ULONG>(slabs) * SlotsPerSlab;
    auto descriptors =
        (static_cast<SIZE_T>(n) * sizeof(QC_SLOT) + PAGE_SIZE - 1) & ~(static_cast<SIZE_T>(PAGE_SIZE) - 1);
    c->Slots =
#if QCACHE_LAB_CONTROLS
        allocationFault == 6 ? nullptr :
#endif
        static_cast<QC_SLOT*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, descriptors, Tag));
    if (!c->Slots)
    {
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    c->Capacity = n;
    const auto slabTableBytes =
        (static_cast<SIZE_T>(n / SlotsPerSlab) * sizeof(PMDL) + PAGE_SIZE - 1) & ~(static_cast<SIZE_T>(PAGE_SIZE) - 1);
    c->SlabMdls = static_cast<PMDL*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, slabTableBytes, Tag));
    if (!c->SlabMdls)
    {
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    auto indexBytes = (static_cast<SIZE_T>(n) * sizeof(ULONG) + PAGE_SIZE - 1) & ~(static_cast<SIZE_T>(PAGE_SIZE) - 1);
    c->Buckets = static_cast<ULONG*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, indexBytes, Tag));
    if (!c->Buckets)
    {
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    RtlFillMemory(c->Buckets, indexBytes, 0xFF);
    const auto chunkBytes =
        (static_cast<SIZE_T>(n / SlotsPerSlab) * sizeof(QC_CHUNK) + PAGE_SIZE - 1) & ~(static_cast<SIZE_T>(PAGE_SIZE) - 1);
    c->Chunks = static_cast<QC_CHUNK*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, chunkBytes, Tag));
    if (!c->Chunks)
    {
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    // Capacity is whole 64-slot chunks, so the history divides into 4-way sets exactly.
    const auto recallBytes = (static_cast<SIZE_T>(n) * sizeof(ULONG) + PAGE_SIZE - 1) & ~(static_cast<SIZE_T>(PAGE_SIZE) - 1);
    c->Recall = static_cast<ULONG*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, recallBytes, Tag)); // Zeroed: empty.
    if (!c->Recall)
    {
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    c->RecallSets = n / QcRecallWays;
    c->DrainBuffer = static_cast<PUCHAR>(ExAllocatePool2(POOL_FLAG_NON_PAGED, stagingBytes, Tag));
    if (!c->DrainBuffer)
    {
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    for (ULONG i = 0; i < n; ++i)
    {
        c->Slots[i].Buffer =
#if QCACHE_LAB_CONTROLS
            allocationFault == 7 && i == 2 * SlotsPerSlab ? nullptr :
#endif
            i % SlotsPerSlab == 0 ? QcAllocateLockedPages(SlabBytes, &c->SlabMdls[i / SlotsPerSlab])
                                  : c->Slots[i - 1].Buffer + Chunk;
        if (!c->Slots[i].Buffer)
        {
            FreeSlots(c);
            Publish(c);
            ReleaseCache(c);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
    }
    ResetChunks(c);
    c->State.BudgetBytes = budget;
    c->State.ReservedBytes = stagingBytes + descriptors + slabTableBytes + indexBytes + chunkBytes + recallBytes +
        static_cast<ULONGLONG>(n) * Chunk +
        QcLockedPageMetadataBytes(static_cast<ULONGLONG>(n) * Chunk, n / SlotsPerSlab);
    NT_ASSERT(c->State.ReservedBytes <= budget);
    c->State.PayloadCapacity = static_cast<ULONGLONG>(n) * Chunk;
    ++c->Generation;
    Publish(c);
    ReleaseCache(c);
    return STATUS_SUCCESS;
}
#if QCACHE_LAB_CONTROLS
// PASSIVE_LEVEL, cache lock not held. Lab mode 2 (#31): whether the lower device honours
// forced unit access, from its write-cache property.
static bool LowerSupportsWriteThrough(QC_CACHE* c)
{
    STORAGE_PROPERTY_QUERY query = {};
    query.PropertyId = StorageDeviceWriteCacheProperty;
    query.QueryType = PropertyStandardQuery;
    STORAGE_WRITE_CACHE_PROPERTY property = {};
    KEVENT completed;
    KeInitializeEvent(&completed, NotificationEvent, FALSE);
    IO_STATUS_BLOCK iosb = {};
    auto irp = IoBuildDeviceIoControlRequest(IOCTL_STORAGE_QUERY_PROPERTY, c->Lower, &query, sizeof(query),
                                             &property, sizeof(property), FALSE, &completed, &iosb);
    if (!irp)
        return false;
    auto status = IoCallDriver(c->Lower, irp);
    if (status == STATUS_PENDING)
    {
        KeWaitForSingleObject(&completed, Executive, KernelMode, FALSE, nullptr);
        status = iosb.Status;
    }
    return NT_SUCCESS(status) &&
           iosb.Information >= RTL_SIZEOF_THROUGH_FIELD(STORAGE_WRITE_CACHE_PROPERTY, WriteThroughSupported) &&
           property.WriteThroughSupported == WriteThroughSupported;
}
#endif
// Ordered Fast (plan 217): an explicit flush needs only the groups sealed before it, and the drain
// retires those in order without the request worker. The barrier instead held the worker, and with it
// every later request, for the whole backlog: C: stopped for 386 s after a flush-heavy burst (cost
// window R9). As the foreground owner, seal the open group, then let an offload thread wait for the
// frontier. Ordering off, a paused or faulted cache, or no free entry: the barrier, as before.
// A shadow-copy preparation (plan 223) waits the same way, then continues to volsnap; refused, it is
// forwarded at once.
static bool OffloadOrderedFlush(QC_CACHE* c, PIRP irp, bool preparation = false)
{
    if (!WorkersRunning(c) || !c->CompleteRequest || (preparation && (!c->ReleaseRequest || !c->Self)))
        return false;
    AcquireCache(c);
    if (!FlushOrdering(c) || !c->Enabled || !NT_SUCCESS(c->State.LastError) || c->Gone || c->Stop ||
        !SealEpoch(c)) // An overflow faults the cache; the barrier then reports it.
    {
        ReleaseCache(c);
        return false;
    }
    if (!preparation)
        irp->IoStatus.Information = 0;
    QC_PAGING_READ* entry = nullptr;
    KIRQL irql;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    if (!c->PagingStop && (preparation ? c->SnapshotPreparations : c->OrderedFlushes) < QcOrderedFlushMax)
        for (auto& read : c->PagingReads)
            if (!read.Irp)
            {
                entry = &read;
                break;
            }
    if (entry)
    {
        entry->Irp = irp;
        entry->Start = entry->End = 0;
        entry->Sequence = ++c->PagingSequence;
        entry->Started = FALSE;
        entry->Write = entry->WriteThrough = entry->Trim = entry->Learn = FALSE;
        entry->Flush = TRUE;
        entry->Forward = preparation;
        entry->Fence = 0;
        entry->Source = nullptr;
        entry->FlushEpoch = c->WriteEpoch;
        entry->FlushResets = c->EpochResets;
        // Not counted in PagingQueued, like an asynchronous TRIM: the caller path must not back off.
    }
    KeReleaseSpinLock(&c->PagingLock, irql);
    if (entry && preparation)
    {
        ++c->SnapshotPreparations; // Before the thread can take Mutex to finish it.
        ++c->Diagnostics.SnapshotPreparationsOffloaded;
        WakeDrainers(c);
    }
    else if (entry)
    {
        ++c->OrderedFlushes; // Before the thread can take Mutex to finish it.
        ++c->Diagnostics.OrderedFlushesOffloaded;
        WakeDrainers(c);
    }
    else
        ++(preparation ? c->Diagnostics.SnapshotPreparationFallbacks : c->Diagnostics.OrderedFlushFallbacks);
    Publish(c);
    ReleaseCache(c);
    if (entry)
        KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
    return entry != nullptr;
}
// Offload thread. Drainer zero advances the frontier only after a group's lower flush, so every group
// sealed before this flush is on the disk once the frontier reaches its epoch. Group numbers restart,
// and ordering turns off, only at a disabled boundary whose barrier first drained and flushed
// everything (or at teardown). The final lower flush also covers writes that bypassed the cache, as
// the barrier's does.
// Mutex held on entry and return: waits until the frontier reaches entry's group.
static NTSTATUS WaitForFlushEpoch(QC_CACHE* c, const QC_PAGING_READ* entry)
{
    while (FlushOrdering(c) && c->EpochResets == entry->FlushResets && c->DrainEpoch < entry->FlushEpoch &&
           NT_SUCCESS(c->State.LastError) && !c->Gone && !c->Stop)
    {
        KeClearEvent(&c->Changed);
        WakeDrainers(c);
        ReleaseCache(c);
        LARGE_INTEGER interval;
        interval.QuadPart = -1000000;
        KeWaitForSingleObject(&c->Changed, Executive, KernelMode, FALSE, &interval);
        AcquireCache(c);
    }
    // Stop fails only a wait it cut short (teardown). The optional threads stop (R5) only with ordering off, which
    // meets the wait (see above), so an ordered flush offloaded before that stop still sends its lower flush.
    const bool unmet = FlushOrdering(c) && c->EpochResets == entry->FlushResets && c->DrainEpoch < entry->FlushEpoch;
    return c->Gone ? STATUS_DEVICE_NOT_CONNECTED : (c->Stop && unmet) ? STATUS_DEVICE_NOT_READY : c->State.LastError;
}
static NTSTATUS RunOrderedFlush(QC_CACHE* c, const QC_PAGING_READ* entry)
{
    AcquireCache(c);
    auto status = WaitForFlushEpoch(c, entry);
    ReleaseCache(c);
    if (NT_SUCCESS(status))
        status = LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
    AcquireCache(c);
    --c->OrderedFlushes;
    if (NT_SUCCESS(status))
        ++c->State.Flushes;
    else if (NT_SUCCESS(c->State.LastError) && !c->Gone && !c->Stop)
        Fault(c, status);
    Publish(c);
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    ReleaseCache(c);
    return status;
}
// Offload thread (plan 223). After a flush-heavy burst, a shadow copy (restore point, backup, chkdsk /scan) froze C:
// for about six minutes and then failed: the file system holds the volume while flush-and-hold's barrier writes out
// the whole backlog, and Windows gave up. Its preparation comes first, with nothing held, so it waits here for the
// groups before it and continues to volsnap whatever the outcome; flush-and-hold then finds only later writes, which
// its barrier still drains. The worker keeps serving reads and writes meanwhile.
static void RunSnapshotPreparation(QC_CACHE* c, const QC_PAGING_READ* entry)
{
    AcquireCache(c);
    WaitForFlushEpoch(c, entry);
    // The cache work ends here. Power must not wait for ForwardControl, even
    // for IoCallDriver to return: volsnap may synchronously need an NTFS log
    // write queued behind power. Only the original control remains to forward.
    --c->SnapshotPreparations;
    Publish(c);
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    ReleaseCache(c);
    ForwardControl(c, entry->Irp, false); // The lower device completes it.
}
static NTSTATUS Control(QC_CACHE* c, PIRP irp, LONGLONG size)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack->Parameters.DeviceIoControl.InputBufferLength != sizeof(QC_COMMAND))
        return STATUS_INVALID_PARAMETER;
    const auto command = *static_cast<QC_COMMAND*>(irp->AssociatedIrp.SystemBuffer);
    if (command.Version != 1 || command.Size != sizeof(command) || command.Reserved || size <= 0)
        return STATUS_INVALID_PARAMETER;
#if !QCACHE_LAB_CONTROLS
    // Refuse reserved Lab actions before the cache is read or changed.
    if (QcLabOnlyControl(command.Action, command.Value))
        return STATUS_NOT_SUPPORTED;
#endif
    // A successful QUERY_REMOVE holds admission closed until removal or cancel.
    // An operator command queued behind that query must not reopen the cache.
    AcquireCache(c);
    const BOOLEAN removePending = c->QueryRemovePending;
    ReleaseCache(c);
    if (removePending)
        return STATUS_DEVICE_BUSY;
    if (command.Action == QcConfigure)
    {
        const auto status = Configure(c, command.BudgetBytes);
        SettleWorkers(c); // A failed Configure leaves no memory; the threads stop unless ordering is selected.
        return status;
    }
    if (command.Action == QcRelease)
    {
        auto status = QcCacheBarrier(c, TRUE, QcControlBarrier, irp, command.Action);
        if (!NT_SUCCESS(status))
            return status;
        AcquireCache(c);
        WaitForGroupFlush(c);
        FreeSlots(c);
        Publish(c);
        ReleaseCache(c);
        SettleWorkers(c); // R5: released, the volume keeps only its request worker (unless ordering is selected).
        return STATUS_SUCCESS;
    }
    if (command.Action == QcFlush || command.Action == QcDisable)
    {
        AcquireCache(c);
        ++c->Diagnostics.ControlBarriers;
        Publish(c);
        ReleaseCache(c);
        if (command.Action == QcFlush && OffloadOrderedFlush(c, irp))
            return QcControlForwarded; // An offload thread completes irp; do not touch it again.
        return QcCacheBarrier(c, command.Action == QcDisable, QcControlBarrier, irp, command.Action);
    }
#if QCACHE_LAB_CONTROLS
    // Lab mode 2 needs the lower device's write-through support: asked without the cache lock,
    // and only on a volume without paging/hibernation/dump paths (mode 2 refuses those anyway).
    const bool lowerWriteThrough = command.Action == QcLabFlushOrder && command.Value == 2 &&
                                   QcCachePagingPathCount(c) == 0 && LowerSupportsWriteThrough(c);
#endif
    // R5: with ordering selected, drainer zero flushes every sealed group, also on a cache without memory (a TRIM
    // seals one), so the threads start first; SettleWorkers below stops them when ordering ends without memory.
    if (command.Action == QcLabFlushOrder && (command.Value == 1 || command.Value == 2) && !command.BudgetBytes)
    {
        const auto started = EnsureWorkers(c);
        if (!NT_SUCCESS(started))
            return started;
    }
    AcquireCache(c);
    BOOLEAN finishDisable = FALSE;
    NTSTATUS status = STATUS_SUCCESS;
    switch (command.Action)
    {
    case QcLabFlushOrder:
        if (command.Value > 2 || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else if (c->Enabled || c->Count || c->TrimFenceCount || c->EpochFlushInFlight ||
                 !NT_SUCCESS(c->State.LastError))
            status = STATUS_DEVICE_BUSY;
#if QCACHE_LAB_CONTROLS
        else if (command.Value == 2 && !lowerWriteThrough)
            status = STATUS_NOT_SUPPORTED;
#endif
        else
        {
            KIRQL irql;
            KeAcquireSpinLock(c->RoutingLock, &irql);
            if (!QcMaySelectFlushOrder(command.Value, QcCachePagingPathCount(c)))
                status = STATUS_NOT_SUPPORTED;
            else
            {
                ClearSafePaging(c, QcSafeMode);
                c->FlushOrderMode = static_cast<LONG>(command.Value);
                c->WriteEpoch = c->DrainEpoch = 1;
                ++c->EpochResets;
                c->Diagnostics.EpochMaxSubmitted = 0;
                c->EpochHasWrites = FALSE;
#if QCACHE_LAB_CONTROLS
                c->EpochNeedsFlush = FALSE;
                c->LowerWriteThrough = lowerWriteThrough;
                c->Diagnostics.EpochWriteThroughAvailable = lowerWriteThrough;
#endif
                ++c->Generation;
            }
            KeReleaseSpinLock(c->RoutingLock, irql);
        }
        break;
    case QcFlushPolicy:
        // Explicit operator choice, only at a clean disabled boundary. Never persists across boot.
        // Queued ordered TRIMs are sent only while ordering applies, so they must be finished first.
        if (command.Value > 1 || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else if (c->Enabled || c->Count || c->TrimFenceCount || !NT_SUCCESS(c->State.LastError))
            status = STATUS_DEVICE_BUSY;
        else
        {
            c->UnsafeDefer = command.Value == 1;
            ++c->Generation;
        }
        break;
    case QcEnable:
    case QcEnablePaging:
    {
        if (command.Value || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else if (c->BlockedPlacement || c->OwnedRamDevice)
            status = STATUS_INVALID_DEVICE_STATE;
        else if (!c->Capacity || c->Suspended || c->Gone || (c->SectorBytes != 512 && c->SectorBytes != 4096))
            status = STATUS_DEVICE_NOT_READY;
        else if (!NT_SUCCESS(c->State.LastError))
            status = c->State.LastError;
        else
        {
            // Dispatch holds this same lock while it reserves an incoming
            // paging/hibernation/dump path. Keep it through Enabled transition.
            KIRQL irql;
            KeAcquireSpinLock(c->RoutingLock, &irql);
            // Keep activation and prior usage reservations under the same lock.
            if (!QcMaySelectFlushOrder(static_cast<ULONGLONG>(c->FlushOrderMode), QcCachePagingPathCount(c)))
                status = STATUS_NOT_SUPPORTED;
            else
            {
                ClearSafePaging(c, QcSafeEnable);
                EnableCache(c);
                ++c->Generation;
            }
            KeReleaseSpinLock(c->RoutingLock, irql);
        }
        break;
    }
    case QcRetry:
        if (c->Gone || c->Suspended)
        {
            status = STATUS_DEVICE_NOT_READY;
            break;
        }
        // A failed Disable left clean copies indexed. Finish that barrier before paused
        // writes can bypass the cache, or plain Enable could expose the old bytes again.
        // The request worker owns routing and has waited out offloaded pins/copies.
        // Only a successful drain and flush clear the clean lists. Active Retry keeps them.
        finishDisable = !c->Enabled;
        ++c->Diagnostics.ControlBarriers;
        c->State.LastError = STATUS_SUCCESS;
        WakeDrainers(c);
        break;
    case QcPerformanceTiming:
        if (command.Value > 1 || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
            c->Timing = static_cast<LONG>(command.Value);
        break;
    case QcCallerPath:
        if (command.Value > 1 || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
            InterlockedExchange(&c->CallerPath, static_cast<LONG>(command.Value));
        break;
    case QcDropClean:
        // Release clean read/retained-write blocks on request. Dirty and in-flight payload
        // is untouched: this is not a flush and never discards data the disk has not taken.
        if (command.Value || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
            ClearClean(c);
        break;
#if QCACHE_LAB_CONTROLS
    case QcLabResetFreeOrder:
        status = command.Value || command.BudgetBytes ? STATUS_INVALID_PARAMETER : ResetFreeOrder(c);
        break;
#endif
    case QcLabMeasureLayout:
        status = command.Value || command.BudgetBytes ? STATUS_INVALID_PARAMETER : MeasureLayout(c);
        break;
    case QcLabCopyFlags:
        if (command.Value > (QcCopyPrefetch | QcCopyCoalesce | QcCopyBookkeeping | QcCopyOffloadMisses) || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
            InterlockedExchange(&c->CopyFlags, static_cast<LONG>(command.Value));
        break;
    case QcLabReadRecall:
        if (command.Value > 1 || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
        {
            // Under the cache mutex, like every history access: each mode starts with no history.
            InterlockedExchange(&c->ReadRecall, static_cast<LONG>(command.Value));
            ClearRecall(c);
        }
        break;
    case QcLabRamReadQueue:
        // ABI reservation for the rejected 0.4.503.1 scheduling experiment.
        // Mode 0 remains a harmless reset; activating either removed strategy is unsupported.
        if (command.BudgetBytes || command.Value > 2) status = STATUS_INVALID_PARAMETER;
        else if (command.Value) status = STATUS_NOT_SUPPORTED;
        break;
    case QcLabCallerBackoff:
        if (command.Value > QcCallerPathWorkerWindow || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
            InterlockedExchange(&c->CallerBackoff, static_cast<LONG>(command.Value));
        break;
    case QcLabDrainGather:
        // ABI reservation for the rejected aligned-gather experiment. Reset is
        // harmless; current selection is the retained pre-experiment algorithm.
        if (command.Value > 1 || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else if (command.Value)
            status = STATUS_NOT_SUPPORTED;
        break;
    case QcLabReadAware:
        if (command.Value > RTL_NUMBER_OF(c->Workers) || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
        {
            InterlockedExchange(&c->ReadAware, static_cast<LONG>(command.Value));
            WakeDrainers(c);
        }
        break;
    case QcLabTrimMode:
        if (command.Value > (QcTrimLookup | QcTrimAsync | QcTrimLabHold) || command.BudgetBytes)
            status = STATUS_INVALID_PARAMETER;
        else
            InterlockedExchange(&c->TrimMode, static_cast<LONG>(command.Value));
        break;
#if QCACHE_LAB_CONTROLS // Lab builds only (R12); a Distribution build refused these above.
    case QcLabDelay:
        if (command.Value > 2000)
            status = STATUS_INVALID_PARAMETER;
        else
            c->DelayMs = static_cast<ULONG>(command.Value);
        break;
    case QcLabFault:
        if (command.Value > QcLabWorkerStartLast)
            status = STATUS_INVALID_PARAMETER;
        else
            c->InjectFault = static_cast<ULONG>(command.Value);
        break;
    case QcLabGate:
    {
        const auto bytes = static_cast<ULONG>(command.Value);
        const auto holdMs = static_cast<ULONG>((command.Value >> 32) & 0xFFFF);
        const auto mode = static_cast<ULONG>(command.Value >> 48);
        if (!command.Value)
        {
            // Disarm; recorded sequences remain readable as evidence.
            c->LabGateState = QcLabGateOff;
            break;
        }
        // Never on a disk that hosts paging/hibernation/dump backing, never
        // while a previous hold is active, and only for a bounded range/time.
        if (QcCachePagingPathCount(c) > 0 || c->LabGateState == QcLabGateHolding)
            status = STATUS_INVALID_DEVICE_STATE;
        else if (!bytes || bytes > QcLabGateMaxBytes || !holdMs || holdMs > QcLabGateMaxHoldMs || mode > 2 ||
                 command.BudgetBytes > static_cast<ULONGLONG>(MAXLONGLONG - bytes))
            status = STATUS_INVALID_PARAMETER;
        else
        {
            c->LabGateStart = static_cast<LONGLONG>(command.BudgetBytes);
            c->LabGateEnd = c->LabGateStart + bytes;
            c->LabGateHoldMs = holdMs;
            c->LabGateMode = mode;
            volatile LONG64* evidence[] = {&c->LabGateHits, &c->LabGateOldSubmitSeq, &c->LabGateOldLowerDoneSeq,
                                           &c->LabGateOldRetireSeq, &c->LabGateDirectWaitSeq,
                                           &c->LabGateDirectSubmitSeq, &c->LabGateDirectDoneSeq};
            for (auto field : evidence)
                InterlockedExchange64(field, 0);
            c->LabGateState = QcLabGateArmed;
        }
        break;
    }
#endif
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
    }
    Publish(c);
    ReleaseCache(c);
    if (command.Action == QcLabFlushOrder)
        SettleWorkers(c);
    if (NT_SUCCESS(status) && command.Action == QcRetry)
        status = QcCacheBarrier(c, finishDisable, QcControlBarrier, irp, command.Action);
    return status;
}
static NTSTATUS PrepareUsagePath(QC_CACHE* c, PIRP irp)
{
    AcquireCache(c);
    ClearSafePaging(c, QcSafeUsage);
    // A disabled cache can still have learned direct paging ranges. Publish
    // their invalidation even when no active-cache boundary runs below.
    Publish(c);
    const bool active = c->Enabled != FALSE;
    auto status = irp->Cancel ? STATUS_CANCELLED : c->Gone ? STATUS_DEVICE_NOT_CONNECTED : c->State.LastError;
    ReleaseCache(c);
    if (NT_SUCCESS(status) && active)
    {
        // Windows may turn a normal file into paging/hibernation/dump backing at
        // runtime. Establish a lower-media boundary once at registration, without
        // disabling routing. The subsequent data IRPs bypass RAM caching: caching
        // swapped-out memory in nonpaged RAM is circular and can starve the very
        // memory needed to complete a page-in. Clean raw blocks are also discarded
        // so no pre-registration view can satisfy a system-file read.
        status = QcCacheBarrier(c, FALSE, QcOrderedBarrier, irp);
        if (NT_SUCCESS(status))
        {
            AcquireCache(c);
            ClearClean(c);
            Publish(c);
            ReleaseCache(c);
        }
    }
    return status;
}
static PUCHAR Map(PIRP irp)
{
    if (irp->MdlAddress)
        return static_cast<PUCHAR>(
            MmGetSystemAddressForMdlSafe(irp->MdlAddress,
                ((irp->Flags & IRP_PAGING_IO) ? HighPagePriority : NormalPagePriority) | MdlMappingNoExecute));
    return static_cast<PUCHAR>(irp->AssociatedIrp.SystemBuffer); // Neither-I/O is not supported for cached data.
}
// Returned by Write when an offloaded-request thread now owns the IRP (payload copy, page-file learner).
static constexpr NTSTATUS QcWriteTransferred = STATUS_PENDING;
// Plan 219, request worker, Mutex held. The first write into a page-file range not yet known safe needs every
// group sealed before it on the disk: the range may hold a deleted file's clusters whose deletion is still in RAM.
// The barrier waited for that on the request worker, so every later C: request waited for the whole backlog;
// after page-file growth that was minutes (#32). Seal the open group and leave the write in the offload table,
// without a thread, until the frontier passes it (PagingReader); its range keeps overlapping reads and writes out
// meanwhile. True: irp transferred, Mutex released. False (ordering off, paused or faulted cache, teardown, no
// free entry): Mutex still held, and the caller uses the barrier.
static bool OffloadPagingLearn(QC_CACHE* c, PIRP irp, LONGLONG first, LONGLONG end)
{
    if (!WorkersRunning(c) || !c->CompleteRequest || !FlushOrdering(c) || !c->Enabled ||
        !NT_SUCCESS(c->State.LastError) || c->Gone || c->Stop || c->PagingLearners >= QcPagingLearnMax ||
        !SealEpoch(c)) // An overflow faults the cache; the barrier then reports it.
        return false;
    QC_PAGING_READ* entry = nullptr;
    KIRQL irql;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    if (!c->PagingStop)
        for (auto& read : c->PagingReads)
            if (!read.Irp)
            {
                entry = &read;
                break;
            }
    if (entry)
    {
        entry->Irp = irp;
        entry->Start = first;
        entry->End = end;
        entry->Sequence = ++c->PagingSequence;
        entry->Started = FALSE;
        entry->Write = TRUE; // Overlapping reads wait for it, as for a write copy.
        entry->WriteThrough = entry->Trim = entry->Flush = entry->Forward = FALSE;
        entry->Learn = TRUE;
        entry->Fence = 0;
        entry->Source = nullptr;
        entry->FlushEpoch = c->WriteEpoch;
        entry->FlushResets = c->EpochResets;
        entry->LearnClears = c->Diagnostics.SafeRangeClears;
        // Not counted in PagingQueued, like an ordered flush: the caller path must not back off while it waits.
    }
    KeReleaseSpinLock(&c->PagingLock, irql);
    if (!entry)
        return false;
    ++c->PagingLearners; // Before a thread can take Mutex to finish it.
    ++c->Diagnostics.PagingLearnOffloaded;
    WakeDrainers(c);
    Publish(c);
    ReleaseCache(c);
    KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
    return true;
}
#if QCACHE_LAB_CONTROLS
// Fault 10 is consumed under Mutex only for a forced-direct range. Both the
// foreground and offloaded paths report failure after the real write succeeds.
static bool TakeDirectFault(QC_CACHE* c, LONGLONG first, LONGLONG end)
{
    if (c->InjectFault != 10) return false;
    KIRQL irql;
    KeAcquireSpinLock(&c->RangeLock, &irql);
    const bool overlaps = RangesOverlap(c->ForceDirect, c->ForceDirectCount, first, end);
    KeReleaseSpinLock(&c->RangeLock, irql);
    if (overlaps) c->InjectFault = 0;
    return overlaps;
}
static NTSTATUS LabDirectWrite(QC_CACHE* c, PIRP irp, bool allowReadService, bool gateRecord, bool injectFailure)
{
    const bool gateSubmit = gateRecord && RecordLabSequence(c, &c->LabGateDirectSubmitSeq);
    auto status = OriginalIo(c, irp, allowReadService);
    if (injectFailure && NT_SUCCESS(status))
    {
        status = STATUS_IO_DEVICE_ERROR;
        irp->IoStatus.Information = 0;
    }
    if (gateSubmit)
        RecordLabSequence(c, &c->LabGateDirectDoneSeq);
    return status;
}
#endif
// Ordered direct path for paging-marked writes that are not admitted to RAM
// (special-file ranges, no current special map, or an unmappable buffer).
// Caller holds Mutex; it is released on return. A page-file learner may instead
// return QcWriteTransferred (OffloadPagingLearn).
// Writes one request straight to the disk: a paging write that is not cached, or a Strict
// write-through write (#16).
static NTSTATUS DirectWrite(QC_CACHE* c, PIRP irp, LONGLONG first, ULONG length)
{
    const bool ordered = FlushOrdering(c);
    const auto end = first + length;
    bool pagingFile = false;
    if (ordered && KeGetCurrentIrql() <= APC_LEVEL)
    {
        auto fileObject = RequestFileObject(irp);
        pagingFile = fileObject && FsRtlIsPagingFile(fileObject);
#if QCACHE_LAB_CONTROLS
        // Verification on W: uses real forced-direct paging writes to an owned
        // file. Only this explicit lab override substitutes for a page-file FO.
        KIRQL irql;
        KeAcquireSpinLock(&c->RangeLock, &irql);
        if (!pagingFile && c->ForceDirectPaging)
            for (ULONG i = 0; i < c->ForceDirectCount; ++i)
                if (c->ForceDirect[i].Start <= first &&
                    c->ForceDirect[i].Start + c->ForceDirect[i].Length >= end) pagingFile = true;
        KeReleaseSpinLock(&c->RangeLock, irql);
#endif
        pagingFile = pagingFile && Map(irp) != nullptr;
    }
    bool safe = ordered && pagingFile && QcSafePagingContains(c->SafePaging, first, end);
    if (safe && (PendingRange(c, first, end) || QueuedTrimOverlaps(c, first, end)))
    {
        // Never silently wait on an impossible safe overlap: a TRIM clears the safe ranges it
        // covers, so a queued one cannot overlap either. Fail closed (the barrier sends it first)
        // and retain the witness even in Release builds.
        ++c->Diagnostics.SafeRangeOverlapFound;
        ClearSafePaging(c, QcSafeDirectWrite);
        safe = false;
    }
    if (!pagingFile) InvalidateSafePaging(c, first, end, QcSafeDirectWrite);
    if (ordered && !safe)
    {
        if (pagingFile) ++c->Diagnostics.PagingOrderLearnBarriers;
        else ++c->Diagnostics.UnidentifiedDirectBarriers;
        if (pagingFile && OffloadPagingLearn(c, irp, first, end))
            return QcWriteTransferred; // An offload thread completes irp (RunPagingLearn).
        if (pagingFile) ++c->Diagnostics.PagingLearnFallbacks;
        ReleaseCache(c);
        const auto status = QcCacheBarrier(c, FALSE, QcOrderedBarrier, irp);
        if (!NT_SUCCESS(status)) return status;
        AcquireCache(c);
    }
    if (safe)
    {
        ++c->Diagnostics.PagingOrderBypasses;
        c->Diagnostics.PagingOrderBypassBytes += length;
    }
    // A paging-marked write can also be ordinary mapped-file data. Drain
    // only its overlapping versions, including writes already issued by a
    // drainer. Keep the range fenced until the direct lower write completes.
    // The foreground worker owns the only range fence; unrelated blocks may
    // continue draining and fitting ordinary writes retain RAM admission.
    c->RangeStart = first;
    c->RangeEnd = end;
    c->RangeDrain = TRUE;
    c->RangeForward = FALSE;
    WakeDrainers(c);
#if QCACHE_LAB_CONTROLS
    const bool gateRecord = LabGateOverlaps(c, first, end);
#endif
    if (PendingRange(c, first, end))
    {
        if (irp->Flags & IRP_PAGING_IO)
            InterlockedIncrement64(&c->PagingOverlapWaits);
#if QCACHE_LAB_CONTROLS
        if (gateRecord)
            RecordLabSequence(c, &c->LabGateDirectWaitSeq);
#endif
    }
    while (PendingRange(c, first, end) && NT_SUCCESS(c->State.LastError) &&
           !c->Gone && !irp->Cancel)
    {
        KeClearEvent(&c->Changed);
        ReleaseCache(c);
        WaitForCacheProgress(c, irp);
        AcquireCache(c);
    }
    if (PendingRange(c, first, end) || c->Gone || irp->Cancel)
    {
        auto error = c->Gone ? STATUS_DEVICE_NOT_CONNECTED :
            irp->Cancel ? STATUS_CANCELLED : c->State.LastError;
        c->RangeDrain = c->RangeForward = FALSE;
        WakeDrainers(c);
        ReleaseCache(c);
        return error;
    }
    // Do not use stale clean data while the direct request owns this range.
    InvalidateCleanRange(c, first, length);
    c->RangeForward = TRUE;
#if QCACHE_LAB_CONTROLS
    const bool injectFailure = TakeDirectFault(c, first, end);
#endif
    ReleaseCache(c);
#if QCACHE_LAB_CONTROLS
    auto status = LabDirectWrite(c, irp, true, gateRecord, injectFailure);
#else
    auto status = OriginalIo(c, irp);
#endif
    if (NT_SUCCESS(status) && irp->IoStatus.Information != length)
        status = STATUS_DEVICE_DATA_ERROR;
    NTSTATUS orderedFlush = STATUS_SUCCESS;
    if (ordered && !safe)
    {
        orderedFlush = LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
        if (NT_SUCCESS(status)) status = orderedFlush;
    }
    AcquireCache(c);
    if (!NT_SUCCESS(orderedFlush) && NT_SUCCESS(c->State.LastError)) Fault(c, orderedFlush);
    if (ordered && pagingFile && !safe && NT_SUCCESS(status))
        if (!QcSafePagingAdd(c->SafePaging, first, end)) ++c->Diagnostics.SafeRangeTableFull;
    // A failed or short lower write may still have changed some sectors.
    // The request reports that failure; no old clean view may survive it.
    InvalidateCleanRange(c, first, length);
    c->RangeDrain = c->RangeForward = FALSE;
    Publish(c);
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    WakeDrainers(c);
    ReleaseCache(c);
    return status;
}
// PagingLock held, Mutex not: a waiting page-file learner may start once every group sealed before it is on the
// disk, or once that can no longer happen (ordering off or restarted, fault, stop, removal, teardown). These reads
// without Mutex only schedule the entry; RunPagingLearn checks again under Mutex.
static bool LearnReady(QC_CACHE* c, const QC_PAGING_READ& entry)
{
    return c->PagingStop || c->Gone || c->Stop || !NT_SUCCESS(c->State.LastError) || !FlushOrdering(c) ||
           c->EpochResets != entry.FlushResets || c->DrainEpoch >= entry.FlushEpoch;
}
// Offload thread, plan 219: a page-file write that waited in the table until every group sealed before it was on
// the disk. The rest is DirectWrite's unsafe path without the request worker's range fence: flush the disk (as the
// barrier ended), write, flush again, learn the range. No overlapping version or queued TRIM can appear meanwhile
// (its range keeps writes out; a later TRIM queues behind it); if one is found anyway, fail closed rather than write
// ahead of it. Group numbers restart, and ordering turns off, only at a disabled boundary whose barrier first drained
// and flushed everything, so then the write may go; it is not learned.
static NTSTATUS RunPagingLearn(QC_CACHE* c, const QC_PAGING_READ* entry)
{
    const auto irp = entry->Irp;
    const auto first = entry->Start;
    const auto end = entry->End;
    const auto length = static_cast<ULONG>(end - first);
    AcquireCache(c);
    while (FlushOrdering(c) && c->EpochResets == entry->FlushResets && c->DrainEpoch < entry->FlushEpoch &&
           NT_SUCCESS(c->State.LastError) && !c->Gone && !c->Stop && !c->PagingStop)
    {
        KeClearEvent(&c->Changed);
        WakeDrainers(c);
        ReleaseCache(c);
        LARGE_INTEGER interval;
        interval.QuadPart = -1000000;
        KeWaitForSingleObject(&c->Changed, Executive, KernelMode, FALSE, &interval);
        AcquireCache(c);
    }
    auto status = c->Gone ? STATUS_DEVICE_NOT_CONNECTED : c->Stop ? STATUS_DEVICE_NOT_READY : c->State.LastError;
    const bool sameGroups = FlushOrdering(c) && c->EpochResets == entry->FlushResets;
    if (NT_SUCCESS(status) && sameGroups && c->DrainEpoch < entry->FlushEpoch)
        status = STATUS_DEVICE_NOT_READY; // Teardown before its groups reached the disk: never write ahead of them.
    if (NT_SUCCESS(status) && (PendingRange(c, first, end) || QueuedTrimOverlaps(c, first, end)))
    {
        ++c->Diagnostics.SafeRangeOverlapFound; // The witness DirectWrite keeps for an impossible overlap.
        status = STATUS_DEVICE_BUSY;
    }
    if (!NT_SUCCESS(status))
    {
        --c->PagingLearners;
        Publish(c);
        KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
        ReleaseCache(c);
        return status;
    }
    InvalidateCleanRange(c, first, length);
#if QCACHE_LAB_CONTROLS
    const bool gateRecord = LabGateOverlaps(c, first, end);
    const bool injectFailure = TakeDirectFault(c, first, end);
#endif
    ReleaseCache(c);
    auto flushed = LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
    status = flushed;
    if (NT_SUCCESS(status))
    {
#if QCACHE_LAB_CONTROLS
        status = LabDirectWrite(c, irp, false, gateRecord, injectFailure);
#else
        status = OriginalIo(c, irp, false);
#endif
        if (NT_SUCCESS(status) && irp->IoStatus.Information != length)
            status = STATUS_DEVICE_DATA_ERROR;
        flushed = LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
        if (NT_SUCCESS(status)) status = flushed;
    }
    AcquireCache(c);
    if (!NT_SUCCESS(flushed) && NT_SUCCESS(c->State.LastError) && !c->Gone && !c->Stop) Fault(c, flushed);
    // Any clear of the safe set since the seal (a TRIM, a cached or other direct write, a new seed) may concern this
    // range, so it is learned only when none happened; its next write then learns again.
    if (NT_SUCCESS(status) && sameGroups && FlushOrdering(c) && c->EpochResets == entry->FlushResets &&
        c->Diagnostics.SafeRangeClears == entry->LearnClears && !QcSafePagingAdd(c->SafePaging, first, end))
        ++c->Diagnostics.SafeRangeTableFull;
    // A failed or short lower write may still have changed some sectors; no old clean view may survive it.
    InvalidateCleanRange(c, first, length);
    --c->PagingLearners;
    Publish(c);
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    WakeDrainers(c);
    ReleaseCache(c);
    return status;
}
// Returned by a caller-thread attempt before it changes anything.
static constexpr NTSTATUS QcCallerPathDeclined = STATUS_RETRY;
static NTSTATUS FinishWrite(QC_CACHE* c, PIRP irp, LONGLONG offset, ULONG length, const ULONG* slots,
                            bool writeThrough, bool pagingIo, ULONG pagingSource);
// callerPath: QcCacheTryCallerPath. Anything that would wait, forward to the
// disk or take a barrier returns QcCallerPathDeclined before any change.
// Strict (#16): a version that just became dirty begins a separate piece of unwritten data, unless the
// block before it is dirty and waiting too (the drain then writes both with one disk write). Mutex held.
static void MarkPiece(QC_CACHE* c, ULONG index)
{
    auto slot = &c->Slots[index];
    if (c->UnsafeDefer || slot->PieceStart)
        return;
    const auto block = slot->Offset.QuadPart;
    const auto previous = block >= Chunk ? FindSlot(c, block - Chunk) : NoSlot;
    if (previous != NoSlot && c->Slots[previous].Dirty && !c->Slots[previous].InFlight)
        return;
    slot->PieceStart = TRUE;
    ++c->StrictPieces;
}
static NTSTATUS Write(QC_CACHE* c, PIRP irp, bool callerPath = false)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    auto length = stack->Parameters.Write.Length;
    auto offset = stack->Parameters.Write.ByteOffset;
    const bool pagingIo = (irp->Flags & IRP_PAGING_IO) != 0;
    AcquireCache(c);
    if (c->Gone || irp->Cancel)
    {
        auto error = c->Gone ? STATUS_DEVICE_NOT_CONNECTED : STATUS_CANCELLED;
        ReleaseCache(c);
        return error;
    }
    // A valid zero-byte write owns no data and imposes no durability boundary.
    // Do not flush unrelated pending writes merely to complete this no-op.
    if (length == 0)
    {
        ReleaseCache(c);
        irp->IoStatus.Information = 0;
        return STATUS_SUCCESS;
    }
    ULONG pagingSource = QcPagingSourceNone;
    if (!QcShouldCacheDataIo(pagingIo, pagingIo &&
            ApplicationPaging(c, irp, offset.QuadPart, offset.QuadPart + length, &pagingSource)))
    {
        InterlockedIncrement64(&c->PagingDirectWrites);
        return DirectWrite(c, irp, offset.QuadPart, length);
    }
    if (!NT_SUCCESS(c->State.LastError))
    {
        auto error = c->State.LastError;
        ReleaseCache(c);
        return error;
    }
    const auto firstBlock = offset.QuadPart / Chunk * Chunk;
    const auto end = offset.QuadPart + length;
    const auto blocks = static_cast<ULONG>((end - firstBlock + Chunk - 1) / Chunk);
    auto needed = blocks;
    const bool writeThrough = (stack->Flags & SL_WRITE_THROUGH) != 0;
    // No offload can start while a caller-thread request runs (only the worker
    // offloads), so an in-flight offloaded read is the only overlap to exclude.
    if (callerPath && (!c->Enabled || (writeThrough && !c->UnsafeDefer) || needed > WriteLimit(c) ||
                       PagingReadsOverlap(c, offset.QuadPart, end)))
    {
        ReleaseCache(c);
        return QcCallerPathDeclined;
    }
    if (writeThrough)
    {
        ++c->Diagnostics.WriteThroughWrites;
        Publish(c);
    }
    // A queued ordered TRIM is pending lower work too: the barrier below sends it first.
    if (!c->Enabled && !c->State.DirtyBytes && !c->QueuedTrims)
    {
        InvalidateSafePaging(c, offset.QuadPart, end, QcSafeDirectWrite);
        if (c->FlushOrderMode) Publish(c);
        ReleaseCache(c);
        return OriginalIo(c, irp);
    }
    // Strict write-through (NTFS's journal writes it this way): it must be on the disk when it completes,
    // nothing more. It goes straight to the disk after only the older versions of its own blocks, not
    // after all dirty data (#16: that barrier stopped writes for minutes after a burst). A flush still
    // writes out everything before it. NTFS writes its log record before the metadata it covers.
    if (c->Enabled && writeThrough && !c->UnsafeDefer && needed <= WriteLimit(c))
        return DirectWrite(c, irp, offset.QuadPart, length);
    // Nothing waits to be written, so a write over the write share needs neither a drain nor a flush of the disk. It goes
    // to the disk as it would without a cache. Not under write ordering, which promises an order between this write and
    // earlier ones that the disk may still hold in its own cache.
    if (c->Enabled && needed > WriteLimit(c) && !FlushOrdering(c) && !c->State.DirtyBytes && !c->State.InFlightBytes &&
        !c->QueuedTrims)
    {
        ++c->Diagnostics.BarrierReasons[QcQuotaWriteBarrier - 1]; // Counted as the same fallback.
        return DirectWrite(c, irp, offset.QuadPart, length);
    }
    // Sector-valid partial writes use the same RAM admission path as full blocks.
    // Only explicit durability/disabled/over-budget fallbacks remain here.
    if (!c->Enabled || (writeThrough && !c->UnsafeDefer) || needed > WriteLimit(c))
    {
        const bool ordered = FlushOrdering(c);
        InvalidateSafePaging(c, offset.QuadPart, end, QcSafeDirectWrite);
        auto reason = !c->Enabled ? QcDisabledWriteBarrier :
            (writeThrough && !c->UnsafeDefer) ? QcStrictWriteBarrier : QcQuotaWriteBarrier;
        ReleaseCache(c);
        auto status = QcCacheBarrier(c, FALSE, reason, irp);
        AcquireCache(c);
        InvalidateCleanRange(c, offset.QuadPart, length);
        Publish(c);
        ReleaseCache(c);
        if (!NT_SUCCESS(status)) return status;
        status = OriginalIo(c, irp);
        if (ordered)
        {
            const auto flushed = LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
            if (!NT_SUCCESS(flushed))
            {
                AcquireCache(c);
                if (NT_SUCCESS(c->State.LastError)) Fault(c, flushed);
                ReleaseCache(c);
                if (NT_SUCCESS(status)) status = flushed;
            }
        }
        return status;
    }
#if QCACHE_LAB_CONTROLS
    // Lab fault 11: the next paging write's buffer cannot be mapped (fallback proof only).
    const bool mapFault = pagingIo && c->InjectFault == 11;
    if (mapFault)
        c->InjectFault = 0;
    auto source = mapFault ? nullptr : Map(irp);
#else
    auto source = Map(irp);
#endif
    if (!source)
    {
        if (callerPath)
        {
            ReleaseCache(c);
            return QcCallerPathDeclined;
        }
        if (pagingIo)
        {
            // Under memory pressure an application paging write must still make
            // progress: use the ordered direct path, which needs no mapping.
            InterlockedIncrement64(&c->PagingMapFailures);
            return DirectWrite(c, irp, offset.QuadPart, length);
        }
        ReleaseCache(c);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    ULONGLONG writeEpoch = c->WriteEpoch;
    for (;;)
    {
        // Preflight the WHOLE request before modifying any payload. Recompute after
        // every wait because the drainer may have removed or pinned indexed slots.
        writeEpoch = c->WriteEpoch;
        if (FlushOrdering(c))
        {
            if (writeEpoch >= MAXULONGLONG - 2)
            {
                Fault(c, STATUS_INTEGER_OVERFLOW);
                ReleaseCache(c);
                return STATUS_INTEGER_OVERFLOW;
            }
        }
        needed = 0;
        ULONG newDirty = 0, newWriteOccupancy = 0;
        for (auto block = firstBlock; block < end; block += Chunk)
        {
            auto index = FindSlot(c, block);
            const bool immutable = index != NoSlot && QcEpochNeedsVersion(FlushOrdering(c),
                c->Slots[index].Dirty, c->Slots[index].Epoch, writeEpoch);
            if (index == NoSlot || c->Slots[index].InFlight || c->Slots[index].Pins || immutable)
                ++needed;
            if (index == NoSlot || !c->Slots[index].Dirty || c->Slots[index].InFlight || c->Slots[index].Pins || immutable)
                ++newDirty;
            if (index == NoSlot || c->Slots[index].InFlight || c->Slots[index].Pins || immutable ||
                (!c->Slots[index].Dirty && c->Slots[index].ReadClass))
                ++newWriteOccupancy;
        }
        // Evictions may remove clean blocks referenced by this request; recalculate
        // the preflight after every eviction before touching any payload.
        auto writeUsed = c->DirtySlots + c->CleanCount[0];
        const auto admissionLimit = QcAdmissionWriteLimit(
            WriteLimit(c), QcCachePagingPathCount(c) > 0, pagingIo);
        // Free the whole shortfall in one pass, then recount. Recounting every block of the request after each evicted
        // one took most of the time to admit a large write into a full cache. Each eviction frees one slot and checks
        // the protected reads itself; evicting a block of this request only adds to the recount.
        const auto shortfall = QcWriteShortfall(c->Options, needed, c->Capacity - c->Count,
                                                writeUsed + newWriteOccupancy, admissionLimit);
        ULONG evicted = 0;
        while (evicted < shortfall &&
               (c->Options.Allocation == QcAutomatic ? EvictForWrite(c, blocks) : Evict(c, 0)))
            ++evicted;
        if (evicted)
            continue;
        // Strict (#16): a write that adds dirty data waits while the backlog holds as many separate pieces as
        // the drain completes in about two seconds, so a later flush finishes in seconds. Overwrites of dirty
        // blocks and a write into an empty backlog never wait.
        const bool piecesFit = c->UnsafeDefer || !newDirty || !c->StrictPieces ||
                               c->StrictPieces < QcStrictPieceLimit(c->PiecesPerSecond);
        const bool roomFits = needed <= c->Capacity - c->Count && c->DirtySlots + newDirty <= admissionLimit;
        if ((roomFits && piecesFit) || !NT_SUCCESS(c->State.LastError) || c->Gone || irp->Cancel)
            break;
        if (callerPath)
        {
            // Only clean blocks were evicted; the worker waits for capacity.
            ReleaseCache(c);
            return QcCallerPathDeclined;
        }
        c->WriterWaiting = TRUE;
        ++c->State.ThrottleWaits;
        if (roomFits)
            ++c->Diagnostics.StrictPieceWaits;
        else
        {
            ++c->Performance.CapacityWaits;
            if (pagingIo)
                InterlockedIncrement64(&c->PagingCapacityWaits);
        }
        c->Performance.Phase = QcCapacityPhase;
        Publish(c);
        KeClearEvent(&c->Changed);
        WakeDrainers(c);
        LARGE_INTEGER interval;
        interval.QuadPart = -1000000; // Check cancellation at least every 100 ms.
        const auto waitStart = c->Timing ? Tick() : 0;
        ReleaseCache(c);
        // Preserve ownership/order of the blocked write, but service bounded,
        // independent RAM reads rather than occupying the worker with a sleep.
        if (!c->ServiceReads || !c->ServiceReads(c->ServiceContext, irp))
        {
            if (c->RequestAvailable)
            {
                PVOID objects[] = {&c->Changed, c->RequestAvailable};
                auto waited =
                    KeWaitForMultipleObjects(2, objects, WaitAny, Executive, KernelMode, FALSE, &interval, nullptr);
                if (c->Timing)
                    InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(
                        waited == STATUS_WAIT_0       ? &c->Performance.WaitChanged
                        : waited == STATUS_WAIT_0 + 1 ? &c->Performance.WaitRequestAvailable
                                                      : &c->Performance.WaitTimeout));
            }
            else
            {
                auto waited = KeWaitForSingleObject(&c->Changed, Executive, KernelMode, FALSE, &interval);
                if (c->Timing)
                    InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(
                        waited == STATUS_WAIT_0 ? &c->Performance.WaitChanged : &c->Performance.WaitTimeout));
            }
        }
        AcquireCache(c);
        if (waitStart)
            c->Performance.CapacityWaitTicks += Tick() - waitStart;
    }
    c->WriterWaiting = FALSE;
    c->Performance.Phase = QcRequestPhase;
    if (irp->Cancel)
    {
        ReleaseCache(c);
        return STATUS_CANCELLED;
    }
    if (!NT_SUCCESS(c->State.LastError) || c->Gone)
    {
        auto error = c->Gone ? STATUS_DEVICE_NOT_CONNECTED : c->State.LastError;
        ReleaseCache(c);
        return error;
    }
    // A write-through joins the open group with its unrelated predecessors: the seal
    // below makes the entire group durable before any later group submits.
    NT_ASSERT(!FlushOrdering(c) || writeEpoch == c->WriteEpoch);
    InvalidateSafePaging(c, firstBlock, firstBlock + static_cast<LONGLONG>(blocks) * Chunk, QcSafeCachedWrite);
    ULONG admittedSlot = NoSlot;
    for (auto block = firstBlock; block < end; block += Chunk)
    {
        auto index = FindSlot(c, block);
        // R2: admission never meets another request's Filling block. The foreground owner finishes
        // its own copy before it admits anything else, and an offloaded copy owns whole blocks
        // (QcWholeBlocks), so any write touching them overlaps its bytes and waits (QcCacheProcess)
        // or declines (caller path). A new version here would hide that copy's sectors.
        NT_ASSERT(index == NoSlot || !c->Slots[index].Filling);
        if (index == NoSlot || c->Slots[index].InFlight || c->Slots[index].Pins ||
            QcEpochNeedsVersion(FlushOrdering(c), c->Slots[index].Dirty, c->Slots[index].Epoch, writeEpoch))
        {
            const auto previous = index;
            index = AllocateSlot(c);
            auto slot = &c->Slots[index];
            slot->Length = Chunk;
            slot->Offset.QuadPart = block;
            slot->InFlight = FALSE;
            // A newest version must contain every still-valid sector of the older
            // version, since the index returns newest first. Copy only known bytes.
            // Mutex keeps the previous slot alive; its pins/in-flight payload is immutable.
            if (previous != NoSlot)
            {
                auto old = &c->Slots[previous];
                if (QcEpochNeedsVersion(FlushOrdering(c), old->Dirty, old->Epoch, writeEpoch))
                    ++c->Diagnostics.EpochVersionCopies;
                slot->ValidSectors = old->ValidSectors;
                for (ULONG sector = 0; sector < 8; ++sector)
                    if (old->ValidSectors & (1UL << sector))
                        RtlCopyMemory(slot->Buffer + sector * 512, old->Buffer + sector * 512, 512);
                if (old->Dirty) slot->DirtySince = old->DirtySince;
                else RetireClean(c, previous); // Pinned by a read: no later lookup may find it once this version retires.
            }
            IndexSlot(c, index);
            c->State.DirtyBytes += QcValidBytes(slot->ValidSectors);
            ++c->DirtySlots;
            MarkPiece(c, index);
        }
        auto slot = &c->Slots[index];
        if (!slot->Dirty)
        {
            Unlink(c, index);
            slot->Dirty = TRUE;
            slot->ReadClass = FALSE;
            slot->DirtySince = NowMs();
            slot->Epoch = writeEpoch;
            Link(c, index);
            c->State.DirtyBytes += QcValidBytes(slot->ValidSectors);
            ++c->DirtySlots;
            MarkPiece(c, index);
        }
        slot->Filling = TRUE;
        if (blocks == 1)
            admittedSlot = index;
    }
    if (FlushOrdering(c))
    {
        c->EpochHasWrites = TRUE;
        // Seal at admission, before an offloaded copy lets the foreground owner
        // accept another non-overlapping write. Filling keeps this version alive.
        if (writeThrough) SealEpoch(c); // Overflow was excluded before reservation.
    }
    // A large write's copy can run on an offloaded-request thread, in parallel with
    // other copies. Its entry keeps the range owned until FinishWrite: overlapping
    // writes and reads wait for it (their Filling blocks are not readable) and
    // controls wait for every entry, exactly as for offloaded reads. Those waits
    // compare bytes, so only a write of whole blocks is offloaded (R2): a partly
    // covered edge block could otherwise take a byte-disjoint neighbour's write,
    // whose FinishWrite clears the block's Filling mid-copy and lets a drainer
    // write and retire it before this copy publishes its sectors. Such a write
    // copies here, as every write below QcCopyOffloadMinBytes does.
    if (!callerPath && !pagingIo && length >= QcCopyOffloadMinBytes && blocks <= QcPagingPinBlocks &&
        QcWholeBlocks(offset.QuadPart, length) && WorkersRunning(c) && c->CompleteRequest)
    {
        KIRQL irql;
        KeAcquireSpinLock(&c->PagingLock, &irql);
        QC_PAGING_READ* entry = nullptr;
        if (!c->PagingStop)
            for (auto& candidate : c->PagingReads)
                if (!candidate.Irp)
                {
                    entry = &candidate;
                    break;
                }
        if (entry)
        {
            entry->Irp = irp;
            entry->Start = offset.QuadPart;
            entry->End = end;
            entry->Sequence = ++c->PagingSequence;
            entry->Started = FALSE;
            entry->Write = TRUE;
            entry->WriteThrough = writeThrough;
            entry->Trim = entry->Flush = entry->Forward = entry->Learn = FALSE;
            entry->Source = source;
            RecordMaximum(&c->PagingOffloadMaxQueued, ++c->PagingQueued);
        }
        KeReleaseSpinLock(&c->PagingLock, irql);
        if (entry)
        {
            ReleaseCache(c);
            InterlockedIncrement64(&c->CopyOffloadWrites);
            KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
            return QcWriteTransferred; // The thread owns irp; do not touch it again.
        }
    }
    // No other foreground request runs during publication. Filling prevents
    // drain selection; bounded pointer batches allow payload copies unlocked.
    for (auto block = firstBlock; block < end;)
    {
        PUCHAR buffers[64];
        ULONG count = static_cast<ULONG>(min(64LL, (end - block + Chunk - 1) / Chunk));
        for (ULONG i = 0; i < count; ++i)
            buffers[i] = c->Slots[admittedSlot != NoSlot ? admittedSlot : FindSlot(c, block + i * Chunk)].Buffer;
        ReleaseCache(c);
        for (ULONG i = 0; i < count; ++i)
        {
            const auto current = block + i * Chunk;
            const auto from = max(current, offset.QuadPart);
            const auto to = min(current + Chunk, end);
            RtlCopyMemory(buffers[i] + (from - current), source + (from - offset.QuadPart),
                          static_cast<SIZE_T>(to - from));
        }
        AcquireCache(c);
        block += count * Chunk;
    }
    return FinishWrite(c, irp, offset.QuadPart, length, admittedSlot != NoSlot ? &admittedSlot : nullptr,
                       writeThrough, pagingIo, pagingSource);
}
// Publishes a copied write: its sectors become valid and its blocks stop Filling.
// slots: one index per block, or null to look up the (newest, Filling) versions.
// Caller holds Mutex; it is released on return.
static NTSTATUS FinishWrite(QC_CACHE* c, PIRP irp, LONGLONG offset, ULONG length, const ULONG* slots,
                            bool writeThrough, bool pagingIo, ULONG pagingSource)
{
    const auto firstBlock = offset / Chunk * Chunk;
    const auto end = offset + length;
    ULONGLONG epoch = 0; // Admission gave every version of this request the same group.
    for (auto block = firstBlock; block < end; block += Chunk)
    {
        auto slot = &c->Slots[slots ? slots[(block - firstBlock) / Chunk] : FindSlot(c, block)];
        const auto from = max(block, offset);
        const auto to = min(block + Chunk, end);
        const auto added = QcSectorMask(static_cast<ULONG>(from - block), static_cast<ULONG>(to - from));
        c->State.DirtyBytes += QcValidBytes(added & ~slot->ValidSectors);
        slot->ValidSectors |= added;
        slot->Filling = FALSE;
        epoch = slot->Epoch;
    }
    c->State.AcceptedBytes += length;
    c->LastWriteTime = NowMs();
    if (writeThrough)
        ++c->Diagnostics.DeferredWriteThroughWrites;
    c->State.PeakDirtyBytes = max(c->State.PeakDirtyBytes, c->State.DirtyBytes);
    Publish(c);
    bool pressure = c->Pressure != FALSE;
    const auto ordinaryLimit = QcAdmissionWriteLimit(
        WriteLimit(c), QcCachePagingPathCount(c) > 0, false);
    const bool pagingReservePressure = pagingIo && c->DirtySlots > ordinaryLimit;
    const bool forced = c->Barrier || c->WriterWaiting || c->EpochWaiters || c->OrderedFlushes || c->PagingLearners ||
                        c->SnapshotPreparations || pagingReservePressure;
    if (QcShouldWakeAfterWrite(c->Options, c->State.DirtyBytes, static_cast<ULONGLONG>(WriteLimit(c)) * Chunk,
                              c->LastWriteTime - c->Slots[c->Head].DirtySince, c->State.InFlightBytes,
                              forced, pressure) &&
        QcWriteWakes(FlushOrdering(c), forced, epoch, c->DrainEpoch))
        WakeDrainers(c);
    c->Pressure = pressure;
    ReleaseCache(c);
    if (pagingIo)
    {
        InterlockedIncrement64(&c->PagingAdmittedWrites);
        if (pagingSource < QcPagingSources)
            InterlockedIncrement64(&c->PagingAdmissionSources[pagingSource]);
        InterlockedAdd64(&c->PagingAdmittedBytes, length);
    }
    irp->IoStatus.Information = length;
    return STATUS_SUCCESS;
}
// Foreground admission remains single-owner. Pins protect exact cached versions
// from retirement and reuse while lower reads and payload copies run without Mutex.
// pinned: an offloaded-read thread's scratch (QcPagingPinBlocks entries, range already
// bounded). An offloaded read runs concurrently with the request worker, which
// may add a clean read-fill or a newer version for these blocks. It therefore
// overlays and unpins exactly the versions it pinned; FindSlot could name a slot
// this read never pinned. Writes overlapping it wait (WaitForPagingReads).
// True when no physical page occurs twice in the request's buffer. Only then is
// every block of a completed read a copy of that block's disk data. A page can
// occur twice when a user buffer maps it at two addresses, and in the memory
// manager's clustered page-ins, which point every already-resident page of the
// cluster at one shared dummy page that concurrent reads overwrite. Copying such
// a position into the cache kept another block's data (0.4.148.1-0.4.162.1:
// corrupted executable pages on C:). Called for misses only (after a disk read):
// a direct scan for small buffers, a sorted pool copy for larger ones.
static bool DistinctPages(PIRP irp)
{
    auto mdl = irp->MdlAddress;
    if (!mdl || mdl->Next)
        return false;
    const auto pages = MmGetMdlPfnArray(mdl);
    // One MDL describes at most a ULONG byte count, so its page span fits a ULONG.
    const auto count = static_cast<ULONG>(ADDRESS_AND_SIZE_TO_SPAN_PAGES(MmGetMdlVirtualAddress(mdl), MmGetMdlByteCount(mdl)));
    if (count <= 64)
    {
        for (ULONG i = 1; i < count; ++i)
            for (ULONG j = 0; j < i; ++j)
                if (pages[i] == pages[j])
                    return false;
        return true;
    }
    auto sorted = static_cast<PFN_NUMBER*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, count * sizeof(PFN_NUMBER), Tag));
    if (!sorted)
        return false; // Not provable: do not keep this miss.
    RtlCopyMemory(sorted, pages, count * sizeof(PFN_NUMBER));
    // Heap sort: bounded work, no recursion.
    auto sift = [sorted](ULONG root, ULONG size) {
        for (;;)
        {
            auto child = root * 2 + 1;
            if (child >= size)
                return;
            if (child + 1 < size && sorted[child + 1] > sorted[child])
                ++child;
            if (sorted[root] >= sorted[child])
                return;
            const auto swap = sorted[root];
            sorted[root] = sorted[child];
            sorted[child] = swap;
            root = child;
        }
    };
    for (ULONG i = count / 2; i-- > 0;)
        sift(i, count);
    for (ULONG end = count; end-- > 1;)
    {
        const auto swap = sorted[0];
        sorted[0] = sorted[end];
        sorted[end] = swap;
        sift(0, end);
    }
    bool distinct = true;
    for (ULONG i = 1; i < count && distinct; ++i)
        distinct = sorted[i] != sorted[i - 1];
    ExFreePoolWithTag(sorted, Tag);
    return distinct;
}
// callerPath (with hitOnly): QcCacheTryCallerPath; the read-service counters
// stay the worker's, and a mapping failure declines instead of failing.
// Returned by Read with offloadMiss for an ordinary miss, before any pin or disk I/O:
// QcCacheProcess hands it to an offloaded-read thread (QcCopyOffloadMisses).
static constexpr NTSTATUS QcReadMissOffload = static_cast<NTSTATUS>(0x6000A002L);
static NTSTATUS Read(QC_CACHE* c, PIRP irp, bool hitOnly = false, bool allowReadService = true,
                     ULONG* pinned = nullptr, bool callerPath = false, bool offloadMiss = false)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    auto length = stack->Parameters.Read.Length;
    auto start = stack->Parameters.Read.ByteOffset.QuadPart;
    auto end = start + length;
    const bool pagingIo = (irp->Flags & IRP_PAGING_IO) != 0;
    AcquireCache(c);
    if (c->Gone || irp->Cancel)
    {
        auto error = c->Gone ? STATUS_DEVICE_NOT_CONNECTED : STATUS_CANCELLED;
        ReleaseCache(c);
        return error;
    }
    if (length == 0)
    {
        ReleaseCache(c);
        irp->IoStatus.Information = 0;
        return STATUS_SUCCESS;
    }
    // After a failed disk write only data that the disk does not have yet still counts: the page-in of clean cached data
    // goes to the disk below, instead of failing with the old write error. On C: Windows must still load programs,
    // Retry's included, and those are the most likely to be cached.
    const bool resident = !pagingIo ||
        (NT_SUCCESS(c->State.LastError) ? ResidentRange(c, start, end) : PendingRange(c, start, end));
    // A page-in of ordinary file data (Windows' file cache or a mapped file) is kept like
    // any other miss (#19), always from a driver-owned copy of the disk data (StagedRead):
    // a clustered page-in's own buffer can repeat the memory manager's shared dummy page
    // (DistinctPages), so it is never the source. Paging-file reads, forced-direct ranges
    // and requests of unknown origin are not kept (ApplicationPaging).
    // Nor is anything after a failed disk write.
    const bool keepPaging = pagingIo && !hitOnly && length <= QcStagedReadMaxBytes && c->Enabled &&
        NT_SUCCESS(c->State.LastError) && ApplicationPaging(c, irp, start, end);
    if (pagingIo && !resident && !keepPaging)
    {
        // No cached version exists to overlay, and this page-in is not kept. The request
        // worker may service independent reads during this wait; offloaded-read threads
        // and nested service never do.
        ReleaseCache(c);
        if (hitOnly)
            return STATUS_NOT_FOUND;
        if (!DistinctPages(irp))
            InterlockedIncrement64(&c->PagingReadsRepeatedPages); // Evidence only.
        return OriginalIo(c, irp, allowReadService);
    }
    if (!NT_SUCCESS(c->State.LastError))
    {
        auto error = c->State.LastError;
        ReleaseCache(c);
        return error;
    }
    if (!c->Enabled && !c->State.DirtyBytes)
    {
        ReleaseCache(c);
        return hitOnly ? STATUS_NOT_FOUND : OriginalIo(c, irp, allowReadService);
    }
    auto target = Map(irp);
    if (!target)
    {
        if (callerPath)
        {
            ReleaseCache(c);
            return STATUS_NOT_FOUND;
        }
        if (irp->Flags & IRP_PAGING_IO)
            InterlockedIncrement64(&c->PagingMapFailures);
        ReleaseCache(c);
        // Nothing cached to overlay: the uncached read is correct, just not retained.
        if (pagingIo && !resident)
            return OriginalIo(c, irp, allowReadService);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    bool full = true;
    const auto copyFlags = InterlockedCompareExchange(&c->CopyFlags, 0, 0);
    // QcCopyBookkeeping: record every block's slot while checking, so pinning needs no second lookup.
    const bool batched = pinned && (copyFlags & QcCopyBookkeeping);
    for (auto block = start / Chunk * Chunk; block < end; block += Chunk)
    {
        auto index = FindSlot(c, block);
        if (batched)
            pinned[(block - start / Chunk * Chunk) / Chunk] = index;
        const auto from = max(start, block);
        const auto to = min(end, block + Chunk);
        if (full && (index == NoSlot || c->Slots[index].Filling ||
            !QcCovers(c->Slots[index].ValidSectors, static_cast<ULONG>(from - block), static_cast<ULONG>(to - from))))
        {
            full = false;
            if (!batched || hitOnly)
                break; // Unbatched pinning looks the blocks up again; a hit-only read declines.
        }
    }
    if (hitOnly && !full)
    {
        if (!callerPath)
            ++c->Performance.BypassMisses;
        Publish(c);
        ReleaseCache(c);
        return STATUS_NOT_FOUND;
    }
    // The worker would wait here for the disk, one miss at a time (issue #14).
    if (offloadMiss && !full && !pagingIo && length <= QcPagingPinBlocks * Chunk &&
        (copyFlags & QcCopyOffloadMisses))
    {
        ReleaseCache(c);
        return QcReadMissOffload;
    }
    const auto firstBlock = start / Chunk * Chunk;
    // Every reader keeps the identities it pinned, including missing entries.
    // Another miss can fill a previously absent block while lower I/O is pending;
    // looking that block up again would overlay/unpin a version we never pinned.
    // Keep the common <=1 MiB path on bounded stack/thread scratch. Larger worker
    // reads use pool scratch and fail before pinning if it cannot be allocated.
    ULONG localPins[QcPagingPinBlocks];
    ULONG* allocatedPins = nullptr;
    if (!pinned)
    {
        const auto blocks = static_cast<SIZE_T>((end - firstBlock + Chunk - 1) / Chunk);
        if (blocks <= RTL_NUMBER_OF(localPins))
            pinned = localPins;
        else
        {
            allocatedPins = static_cast<ULONG*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, blocks * sizeof(ULONG), Tag));
            if (!allocatedPins)
            {
                ReleaseCache(c);
                return STATUS_INSUFFICIENT_RESOURCES;
            }
            pinned = allocatedPins;
        }
    }
    for (auto block = firstBlock; block < end; block += Chunk)
    {
        const auto k = static_cast<ULONG>((block - firstBlock) / Chunk);
        auto index = batched ? pinned[k] : FindSlot(c, block);
        pinned[k] = index;
        if (index != NoSlot)
            ++c->Slots[index].Pins;
    }
    NTSTATUS status = STATUS_SUCCESS;
    // A miss is kept only from a driver-owned copy of the disk data (StagedRead).
    // Both worker and offloaded reads retain staged misses, including page-ins of
    // ordinary file data (keepPaging). Pin scratch controls version ownership, not admission.
    PUCHAR staging = nullptr;
    const bool keepMiss = !full && (!pagingIo || keepPaging) && !hitOnly && c->Enabled && ReadLimit(c) &&
        !InterlockedCompareExchange(&c->ControlsInFlight, 0, 0);
    ULONGLONG stagedCachedBytes = 0;
    if (keepMiss && length <= QcStagedReadMaxBytes)
    {
        // Only staging candidates scan for accounting. Fully resident reads and
        // writes keep their existing hot paths. Mutex and the pins above protect
        // this pre-submission snapshot; Filling bytes are not known yet.
        for (auto block = firstBlock; block < end; block += Chunk)
        {
            const auto index = FindSlot(c, block);
            if (index == NoSlot || c->Slots[index].Filling) continue;
            const auto from = max(start, block), to = min(end, block + Chunk);
            stagedCachedBytes += QcValidBytes(c->Slots[index].ValidSectors &
                QcSectorMask(static_cast<ULONG>(from - block), static_cast<ULONG>(to - from)));
        }
    }
    if (!full)
    {
        c->Performance.Phase = QcLowerReadPhase;
        Publish(c);
        ReleaseCache(c);
        if (keepMiss)
            staging = StagedRead(c, start, length, stagedCachedBytes, allowReadService, &status);
        if (staging)
        {
            if (NT_SUCCESS(status))
            {
                RtlCopyMemory(target, staging, length);
                irp->IoStatus.Information = length;
            }
        }
        else
        {
            if (keepMiss)
                InterlockedIncrement64(&c->ReadFillsSkippedRepeatedPages); // V17: now "not staged".
            status = OriginalIo(c, irp, allowReadService);
        }
        AcquireCache(c);
        c->Performance.Phase = QcRequestPhase;
    }
    else
        irp->IoStatus.Information = length;
    if (NT_SUCCESS(status) && irp->IoStatus.Information != length)
        status = STATUS_DEVICE_DATA_ERROR;
    if (NT_SUCCESS(status))
    {
        // A pinned version is immutable and stays allocated (writers create a new
        // version; eviction and retirement skip it; a drain, direct write or TRIM that
        // drops it only takes it out of the index, RetireClean), so its buffer and valid
        // mask are stable: copy the whole range with one Mutex release instead of
        // one per 64 blocks, which convoyed parallel offloaded reads on Mutex.
        ULONGLONG hitBytes = 0, missBytes = 0;
        ReleaseCache(c);
        for (auto block = firstBlock; block < end; block += Chunk)
        {
            const auto index = pinned[(block - firstBlock) / Chunk];
            const auto from = max(start, block);
            const auto to = min(end, block + Chunk);
            const auto bytes = static_cast<ULONG>(to - from);
            if (index == NoSlot)
            {
                missBytes += bytes;
                continue;
            }
            const auto buffer = c->Slots[index].Buffer;
            const auto valid = c->Slots[index].ValidSectors;
            const auto hits = valid == 255 ? bytes :
                QcValidBytes(valid & QcSectorMask(static_cast<ULONG>(from - block), bytes));
            hitBytes += hits;
            missBytes += bytes - hits;
            if (valid == 255)
            {
                const auto source = buffer + (from - block);
                SIZE_T run = bytes;
                // QcCopyCoalesce: extend over following whole, valid blocks in the next slot of the same
                // 256 KiB chunk (always the next 4 KiB of memory). Runs never cross a chunk: uncapped
                // runs measured 22 instead of 36 GB/s at Q8 on a fresh cache (plan 96).
                // Pinned versions are immutable, so their slots and masks are stable here.
                for (auto current = index; (copyFlags & QcCopyCoalesce) && from + static_cast<LONGLONG>(run) == block + Chunk &&
                                           block + Chunk < end;)
                {
                    const auto next = pinned[(block + Chunk - firstBlock) / Chunk];
                    if (next != current + 1 || next % SlotsPerSlab == 0 || c->Slots[next].ValidSectors != 255)
                        break;
                    current = next;
                    block += Chunk;
                    const auto more = static_cast<ULONG>(min(end, block + Chunk) - block);
                    run += more;
                    hitBytes += more;
                }
                // QcCopyPrefetch: start loading the next block while this one is copied.
                if ((copyFlags & QcCopyPrefetch) && block + Chunk < end)
                    if (const auto next = pinned[(block + Chunk - firstBlock) / Chunk]; next != NoSlot)
                        for (ULONG line = 0; line < Chunk; line += 64)
                            PreFetchCacheLine(PF_TEMPORAL_LEVEL_1, c->Slots[next].Buffer + line);
                RtlCopyMemory(target + (from - start), source, run);
            }
            else
                for (auto sector = from; sector < to; sector += 512)
                    if (valid & (1UL << ((sector - block) / 512)))
                        RtlCopyMemory(target + (sector - start), buffer + (sector - block), 512);
        }
        AcquireCache(c);
        c->ReadHitBytes += hitBytes;
        c->State.CacheReadBytes += hitBytes;
        c->ReadMissBytes += missBytes;
    }
    // Release every pin before admission can evict anything. Deferred retirement
    // allows a read to finish even if retention is disabled and draining completed.
    for (auto block = firstBlock; block < end; block += Chunk)
    {
        auto index = pinned[(block - firstBlock) / Chunk];
        if (index != NoSlot)
            UnpinSlot(c, index);
    }
    if (NT_SUCCESS(status))
    {
        const bool fillable = staging != nullptr;
        if (!full && pagingIo && !DistinctPages(irp))
            InterlockedIncrement64(&c->PagingReadsRepeatedPages); // Evidence only.
        ULONG runFirst = NoSlot, runLast = NoSlot; // QcCopyBookkeeping: neighbours in one clean list.
        for (auto block = firstBlock; block < end; block += Chunk)
        {
            auto index = FindSlot(c, block);
            // An unpinned version may have retired; touch only the version this
            // read used when it is still the current one.
            const auto original = pinned[(block - firstBlock) / Chunk];
            if (original != NoSlot && index != original)
                continue; // Its cached bytes may have been newer than the lower read.
            if (index != NoSlot && batched && TouchCleanMovesOnly(c, index))
            {
                if (runLast != NoSlot && c->Slots[runLast].QueueNext == index)
                {
                    runLast = index;
                    continue;
                }
                if (runFirst != NoSlot)
                    TouchCleanRun(c, runFirst, runLast);
                runFirst = runLast = index;
                continue;
            }
            if (runFirst != NoSlot)
            {
                TouchCleanRun(c, runFirst, runLast);
                runFirst = runLast = NoSlot;
            }
            if (index != NoSlot)
            {
                TouchClean(c, index);
                continue;
            }
            if (!fillable || block < start || block + Chunk > end)
                continue;
            const bool recalled = RecallReadFill(c, block); // Before ReadRoom evicts its victim.
            if (ReadRoom(c))
            {
                index = AllocateSlot(c, false, true);
                auto fill = &c->Slots[index];
                fill->Offset.QuadPart = block;
                fill->Length = Chunk;
                fill->ValidSectors = 255;
                c->CleanValidBytes[1] += Chunk; // AllocateSlot linked it with an empty mask.
                RtlCopyMemory(fill->Buffer, staging + (block - start), Chunk);
                IndexSlot(c, index);
                PlaceReadFill(c, index, recalled);
                InterlockedIncrement64(&c->ReadFills);
                if (pagingIo)
                    InterlockedIncrement64(&c->PagingReadFills);
            }
        }
        if (runFirst != NoSlot)
            TouchCleanRun(c, runFirst, runLast);
        if (hitOnly && !callerPath)
            ++c->Performance.BypassReads;
    }
    Publish(c);
    ReleaseCache(c);
    if (staging)
        ExFreePoolWithTag(staging, Tag);
    if (allocatedPins)
        ExFreePoolWithTag(allocatedPins, Tag);
    return status;
}
bool QcCacheTryReadHit(QC_CACHE* c, PIRP irp, LONGLONG deviceBytes, NTSTATUS* status)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack->MajorFunction != IRP_MJ_READ)
        return false;
    auto offset = stack->Parameters.Read.ByteOffset.QuadPart;
    auto length = stack->Parameters.Read.Length;
    if (offset < 0 || offset > deviceBytes || !length || length > static_cast<ULONGLONG>(deviceBytes - offset))
        return false;
    if (c->SectorBytes && (offset % c->SectorBytes || length % c->SectorBytes))
        return false;
    *status = Read(c, irp, true);
    if (*status != STATUS_NOT_FOUND && (irp->Flags & IRP_PAGING_IO))
    {
        InterlockedIncrement64(&c->PagingRoutedReadRequests);
        InterlockedIncrement64(NT_SUCCESS(*status)
            ? &c->PagingRoutedReadCompletions : &c->PagingRoutedReadFailures);
    }
    return *status != STATUS_NOT_FOUND;
}
// Serves a RAM read hit or a write that fits on the dispatching thread, saving
// the queue hand-off, the worker wake-up and the cross-thread completion. Only
// dispatch calls it, and only when nothing else is queued or active: the worker
// waits for DirectIdle, so this is the sole foreground owner, exactly like the
// worker (drainers and in-flight offloaded paging reads continue as usual).
// Paging I/O, write-through in Strict mode, misses, mapping failures and capacity
// waits decline unchanged so the worker applies its normal ordered path. A
// faulted, removed or cancelled cache returns the status the worker would.
bool QcCacheTryCallerPath(QC_CACHE* c, PIRP irp, LONGLONG deviceBytes, NTSTATUS* status)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    const bool read = stack->MajorFunction == IRP_MJ_READ;
    const auto offset = stack->Parameters.Read.ByteOffset.QuadPart;
    const auto length = stack->Parameters.Read.Length;
    if ((!read && stack->MajorFunction != IRP_MJ_WRITE) || (irp->Flags & IRP_PAGING_IO) || !c->Enabled ||
        !length || deviceBytes <= 0 || offset < 0 || offset > deviceBytes ||
        length > static_cast<ULONGLONG>(deviceBytes - offset) ||
        !c->SectorBytes || offset % c->SectorBytes || length % c->SectorBytes)
        return false;
    irp->IoStatus.Information = 0;
    // Pin scratch lets a read hit copy without retaking Mutex (dispatch checked the stack).
    ULONG pins[QcPagingPinBlocks];
    const bool pinScratch = (offset + length - offset / Chunk * Chunk + Chunk - 1) / Chunk <= QcPagingPinBlocks;
    *status = read ? Read(c, irp, true, false, pinScratch ? pins : nullptr, true) : Write(c, irp, true);
    if (*status == (read ? STATUS_NOT_FOUND : QcCallerPathDeclined))
    {
        InterlockedIncrement64(&c->CallerPathDeclined);
        return false;
    }
    InterlockedIncrement64(read ? &c->CallerPathReads : &c->CallerPathWrites);
    return true;
}
bool QcCacheTryPagingReadProgress(QC_CACHE* c, PIRP irp, LONGLONG deviceBytes, NTSTATUS* status)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack->MajorFunction != IRP_MJ_READ || !(irp->Flags & IRP_PAGING_IO))
        return false;
    auto offset = stack->Parameters.Read.ByteOffset.QuadPart;
    auto length = stack->Parameters.Read.Length;
    if (offset < 0 || offset > deviceBytes || !length ||
        length > static_cast<ULONGLONG>(deviceBytes - offset) ||
        (c->SectorBytes && (offset % c->SectorBytes || length % c->SectorBytes)))
        return false;
    AcquireCache(c);
    const bool overlapsActiveWrite = (c->RangeDrain &&
        offset < c->RangeEnd && offset + length > c->RangeStart) ||
        PagingReadsOverlap(c, offset, offset + length, true); // Filling blocks of a write copy.
    ReleaseCache(c);
    if (overlapsActiveWrite)
        return false;
    // One bounded, independent page-in can unblock the lower operation on the
    // foreground worker. No recursive read service is allowed from its lower wait.
    InterlockedIncrement64(&c->PagingRoutedReadRequests);
    *status = Read(c, irp, false, false);
    InterlockedIncrement64(NT_SUCCESS(*status) ? &c->PagingRoutedReadCompletions : &c->PagingRoutedReadFailures);
    if (NT_SUCCESS(*status))
        InterlockedIncrement64(&c->PagingServicedReadMisses);
    return true;
}
// Caller holds Mutex. Like ResidentRange/PendingRange, a released cache has no
// index: Bucket() divides by Capacity, so it must never be reached with zero.
// (0.4.99.1-0.4.104.1 lacked this check: a paging read arriving just after a
// Release bugchecked with 0x7E/divide-by-zero in FindSlot.)
static bool FullyResident(QC_CACHE* c, LONGLONG start, LONGLONG end)
{
    if (!c->Capacity)
        return false;
    for (auto block = start / Chunk * Chunk; block < end; block += Chunk)
    {
        auto index = FindSlot(c, block);
        const auto from = max(start, block);
        const auto to = min(end, block + Chunk);
        if (index == NoSlot || c->Slots[index].Filling ||
            !QcCovers(c->Slots[index].ValidSectors, static_cast<ULONG>(from - block), static_cast<ULONG>(to - from)))
            return false;
    }
    return true;
}
bool QcCacheOffloadPagingRead(QC_CACHE* c, PIRP irp, LONGLONG deviceBytes, bool miss)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    const bool pagingIo = (irp->Flags & IRP_PAGING_IO) != 0;
    if (miss && (pagingIo || !(InterlockedCompareExchange(&c->CopyFlags, 0, 0) & QcCopyOffloadMisses)))
        return false;
    if (stack->MajorFunction != IRP_MJ_READ || !WorkersRunning(c) || !c->CompleteRequest ||
        (!pagingIo && !miss && stack->Parameters.Read.Length < QcCopyOffloadMinBytes))
        return false;
    const auto start = stack->Parameters.Read.ByteOffset.QuadPart;
    const auto length = stack->Parameters.Read.Length;
    if (start < 0 || start > deviceBytes || !length ||
        length > static_cast<ULONGLONG>(deviceBytes - start) ||
        (c->SectorBytes && (start % c->SectorBytes || length % c->SectorBytes)))
        return false;
    const auto end = start + length;
    // Larger reads keep the ordered worker path (bounded pin scratch).
    if ((end - start / Chunk * Chunk + Chunk - 1) / Chunk > QcPagingPinBlocks)
        return false;
    // Only the request worker sets these fields and offloads, so the decision
    // cannot race a new fence, active write or blocking request.
    // A paging read is offloaded for its disk wait: a RAM hit completes faster on
    // the worker. A large ordinary read is offloaded as a RAM hit, so several copies
    // run at once. An ordinary miss (miss: Read found it on the worker, with
    // QcCopyOffloadMisses) is offloaded for its disk wait and keeps its read fill:
    // the thread runs the worker's Read, and writes wait for overlapping offloaded
    // reads, so its blocks cannot change meanwhile. If the range filled up in the
    // meantime, that Read simply serves it from RAM.
    AcquireCache(c);
    const bool refused = c->OffloadBlocked || c->Stop || c->Gone || !c->Enabled ||
        (c->RangeDrain && start < c->RangeEnd && end > c->RangeStart) ||
        (c->ActiveWrite && start < c->ActiveWriteEnd && end > c->ActiveWriteStart) ||
        (!miss && FullyResident(c, start, end) == pagingIo) || PagingReadsOverlap(c, start, end, true);
    ReleaseCache(c);
    if (refused)
        return false;
    KIRQL irql;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    QC_PAGING_READ* entry = nullptr;
    if (!c->PagingStop)
        for (auto& read : c->PagingReads)
            if (!read.Irp)
            {
                entry = &read;
                break;
            }
    if (entry)
    {
        entry->Irp = irp;
        entry->Start = start;
        entry->End = end;
        entry->Sequence = ++c->PagingSequence;
        entry->Started = FALSE;
        entry->Write = entry->WriteThrough = FALSE;
        entry->Trim = entry->Flush = entry->Forward = entry->Learn = FALSE;
        entry->Source = nullptr;
        RecordMaximum(&c->PagingOffloadMaxQueued, ++c->PagingQueued);
    }
    KeReleaseSpinLock(&c->PagingLock, irql);
    if (!entry)
        return false; // Table full: the caller keeps its existing ordered path.
    // An offloaded-read thread owns irp from here; do not touch it again.
    if (pagingIo)
    {
        InterlockedIncrement64(&c->PagingOffloadedReads);
        InterlockedIncrement64(&c->PagingRoutedReadRequests);
    }
    else
        InterlockedIncrement64(&c->CopyOffloadReads);
    KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
    return true;
}
// Payload copy of a write admitted by the request worker (Write). Its blocks are
// the newest, Filling versions: nothing can replace them while the entry exists.
// The write covers whole blocks (QcWholeBlocks), so every request touching one of
// them overlaps the entry's bytes and waits; no other request shares a block.
static NTSTATUS CopyOffloadedWrite(QC_CACHE* c, const QC_PAGING_READ* entry, ULONG* slots)
{
    const auto offset = entry->Start;
    const auto end = entry->End;
    const auto firstBlock = offset / Chunk * Chunk;
    AcquireCache(c);
    for (auto block = firstBlock; block < end; block += Chunk)
        slots[(block - firstBlock) / Chunk] = FindSlot(c, block);
    ReleaseCache(c);
    for (auto block = firstBlock; block < end; block += Chunk)
    {
        const auto from = max(block, offset);
        const auto to = min(block + Chunk, end);
        RtlCopyMemory(c->Slots[slots[(block - firstBlock) / Chunk]].Buffer + (from - block),
                      entry->Source + (from - offset), static_cast<SIZE_T>(to - from));
    }
    AcquireCache(c);
    auto status = FinishWrite(c, entry->Irp, offset, static_cast<ULONG>(end - offset), slots,
                              entry->WriteThrough != FALSE, false, QcPagingSourceNone);
    // Barriers and direct paging writes wait on Changed for Filling blocks.
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    return status;
}
// QcReadThreads per disk. Each executes the oldest waiting offloaded read; reads
// never order against each other, only against the writes and controls that wait
// for them. It depends only on Mutex (never held across waits) and lower
// completion. It never runs the read service, never waits for the request worker
// and never admits cached writes.
static void PagingReader(PVOID context)
{
    auto reader = static_cast<QC_READ_THREAD*>(context);
    auto c = reader->Cache;
    for (;;)
    {
        QC_PAGING_READ* next = nullptr;
        ULONG waiting = 0;
        bool learners = false;
        KIRQL irql;
        KeAcquireSpinLock(&c->PagingLock, &irql);
        for (auto& read : c->PagingReads)
            if (read.Irp && !read.Started)
            {
                // A page-file learner stays in the table, without a thread, until its earlier groups are on the disk.
                if (read.Learn && !LearnReady(c, read))
                {
                    learners = true;
                    continue;
                }
                ++waiting;
                if (!next || read.Sequence < next->Sequence)
                    next = &read;
            }
        if (next)
            next->Started = TRUE;
        const bool stop = c->PagingStop && !next;
        KeReleaseSpinLock(&c->PagingLock, irql);
        // PagingWork wakes one thread (and repeated signals coalesce): pass it on
        // while other reads wait, and when stopping so every thread exits.
        if (stop || waiting > 1)
            KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
        if (stop)
            break;
        if (!next)
        {
            // The frontier's advance wakes a thread for due learners; look again at least every 100 ms meanwhile.
            LARGE_INTEGER interval;
            interval.QuadPart = -1000000;
            KeWaitForSingleObject(&c->PagingWork, Executive, KernelMode, FALSE, learners ? &interval : nullptr);
            continue;
        }
        if (next->Forward)
        {
            RunSnapshotPreparation(c, next); // Forwards the IRP: the lower device completes it.
            KeAcquireSpinLock(&c->PagingLock, &irql);
            next->Irp = nullptr;
            KeReleaseSpinLock(&c->PagingLock, irql);
            KeSetEvent(&c->PagingDone, IO_NO_INCREMENT, FALSE);
            continue;
        }
        auto irp = next->Irp;
        const bool pagingIo = (irp->Flags & IRP_PAGING_IO) != 0;
        // Each read owns a stable pin snapshot, even when other misses fill the
        // same blocks during its lower wait. Ordinary staged misses are retained.
        auto status = next->Flush ? RunOrderedFlush(c, next)
                      : next->Trim ? RunAsyncTrim(c, next)
                      : next->Learn ? RunPagingLearn(c, next)
                      : next->Write ? CopyOffloadedWrite(c, next, reader->Pins)
                                    : Read(c, irp, false, false, reader->Pins);
        // Process counted the learner's request when it was handed over; its completion is counted here.
        if (next->Learn)
            InterlockedIncrement64(NT_SUCCESS(status) ? &c->PagingRoutedWriteCompletions : &c->PagingRoutedWriteFailures);
        else if (pagingIo)
        {
            InterlockedIncrement64(NT_SUCCESS(status) ? &c->PagingOffloadCompletions : &c->PagingOffloadFailures);
            InterlockedIncrement64(NT_SUCCESS(status) ? &c->PagingRoutedReadCompletions : &c->PagingRoutedReadFailures);
        }
        c->CompleteRequest(c->ServiceContext, irp, status);
        KeAcquireSpinLock(&c->PagingLock, &irql);
        if (!next->Trim && !next->Flush && !next->Learn)
            --c->PagingQueued;
        next->Irp = nullptr;
        KeReleaseSpinLock(&c->PagingLock, irql);
        KeSetEvent(&c->PagingDone, IO_NO_INCREMENT, FALSE);
    }
    PsTerminateSystemThread(STATUS_SUCCESS);
}
static void SortTrimRanges(DEVICE_DATA_SET_RANGE* ranges, ULONG count)
{
    // Heap sort by start offset: bounded work for any range count, no allocation.
    auto sift = [ranges](ULONG root, ULONG size) {
        for (;;)
        {
            auto child = root * 2 + 1;
            if (child >= size)
                return;
            if (child + 1 < size && ranges[child + 1].StartingOffset > ranges[child].StartingOffset)
                ++child;
            if (ranges[root].StartingOffset >= ranges[child].StartingOffset)
                return;
            auto swap = ranges[root];
            ranges[root] = ranges[child];
            ranges[child] = swap;
            root = child;
        }
    };
    for (auto i = count / 2; i-- > 0;)
        sift(i, count);
    for (auto end = count; end-- > 1;)
    {
        auto swap = ranges[0];
        ranges[0] = ranges[end];
        ranges[end] = swap;
        sift(0, end);
    }
}
// Mutex held. One cached version whose block overlaps a TRIM: a clean copy is
// released; a dirty version loses the trimmed sectors and is retired when none remain.
// The request worker trims only after every offloaded read finished, with no caller-thread
// read possible, so nothing pins its versions. An ordered TRIM's completion (cleanOnly) runs
// on an offload thread beside reads that may pin a clean copy: RetireClean keeps it for them.
static void TrimSlot(QC_CACHE* c, ULONG i, unsigned mask, bool cleanOnly = false)
{
    auto slot = &c->Slots[i];
    NT_ASSERT(!slot->InFlight); // overlapping writes were awaited and no batch started since
    if (!slot->Dirty)
    {
        RetireClean(c, i);
        return;
    }
    // A later discard cannot erase a journal predecessor retained by an earlier
    // volatile flush. It drains before the lower TRIM; newer versions stay fenced.
    if (cleanOnly || (FlushOrdering(c) && slot->Epoch < c->WriteEpoch))
        return;
    const auto trimmed = slot->ValidSectors & mask;
    if (!trimmed)
        return;
    c->DiscardedBytes += QcValidBytes(trimmed);
    c->State.DirtyBytes -= QcValidBytes(trimmed);
    slot->ValidSectors &= ~mask;
    if (!slot->ValidSectors)
    {
        --c->DirtySlots;
        if (slot->PieceStart)
            --c->StrictPieces;
        RetireSlot(c, i);
    }
}
// Mutex held. Drops cached data inside the sorted, merged TRIM ranges. With lookup, a
// TRIM of at most a quarter of the slots visits only its blocks through the index:
// scanning every slot under Mutex cost milliseconds per small TRIM (plan 159).
static void TrimCached(QC_CACHE* c, const DEVICE_DATA_SET_RANGE* ranges, ULONG merged, bool lookup, bool cleanOnly = false)
{
    ULONGLONG blocks = 0;
    for (ULONG j = 0; j < merged && blocks <= c->Capacity / 4; ++j)
    {
        const auto first = ranges[j].StartingOffset / Chunk * Chunk;
        const auto end = ranges[j].StartingOffset + static_cast<LONGLONG>(ranges[j].LengthInBytes);
        blocks += static_cast<ULONGLONG>((end - first + Chunk - 1) / Chunk);
    }
    if (lookup && blocks <= c->Capacity / 4)
    {
        InterlockedIncrement64(&c->TrimLookups);
        // Visiting a block once per covering range equals one visit with their combined mask.
        for (ULONG j = 0; j < merged; ++j)
        {
            const auto start = ranges[j].StartingOffset;
            const auto length = ranges[j].LengthInBytes;
            for (auto block = start / Chunk * Chunk; block < start + static_cast<LONGLONG>(length); block += Chunk)
            {
                const auto mask = QcTrimMask(block, start, length);
                if (!mask)
                    continue;
                for (auto i = c->Buckets[Bucket(c, block)]; i != NoSlot;)
                {
                    const auto next = c->Slots[i].HashNext;
                    if (c->Slots[i].Offset.QuadPart == block)
                        TrimSlot(c, i, mask, cleanOnly);
                    i = next;
                }
            }
        }
        return;
    }
    for (ULONG i = 0; i < c->Capacity; ++i)
    {
        auto slot = &c->Slots[i];
        if (!slot->Length)
            continue;
        const auto block = slot->Offset.QuadPart;
        // First range starting at or beyond this block's end; earlier ones may cover it.
        ULONG low = 0, high = merged;
        while (low < high)
        {
            auto mid = low + (high - low) / 2;
            if (ranges[mid].StartingOffset < block + Chunk)
                low = mid + 1;
            else
                high = mid;
        }
        unsigned mask = 0;
        for (auto j = low; j-- > 0;)
        {
            if (ranges[j].StartingOffset + static_cast<LONGLONG>(ranges[j].LengthInBytes) <= block)
                break;
            mask |= QcTrimMask(block, ranges[j].StartingOffset, ranges[j].LengthInBytes);
        }
        if (mask)
            TrimSlot(c, i, mask, cleanOnly);
    }
}
#if QCACHE_LAB_CONTROLS
// Dispatch. A paging write inside an owned QcRangesLabPaging range stands in for a page-file write, so the checks can
// drive the forwarded path below without a page file on the test volume. DirectWrite applies the same override.
bool QcCacheLabPageFileWrite(QC_CACHE* c, PIRP irp)
{
    const auto stack = IoGetCurrentIrpStackLocation(irp);
    if (!ReadNoFence(&c->ForceDirectPaging) || stack->MajorFunction != IRP_MJ_WRITE || !(irp->Flags & IRP_PAGING_IO) ||
        KeGetCurrentIrql() > APC_LEVEL)
        return false;
    const auto first = stack->Parameters.Write.ByteOffset.QuadPart;
    const auto end = first + stack->Parameters.Write.Length;
    bool inside = false;
    KIRQL irql;
    KeAcquireSpinLock(&c->RangeLock, &irql);
    if (c->ForceDirectPaging)
        for (ULONG i = 0; i < c->ForceDirectCount; ++i)
            if (c->ForceDirect[i].Start <= first && c->ForceDirect[i].Start + c->ForceDirect[i].Length >= end)
                inside = true;
    KeReleaseSpinLock(&c->RangeLock, irql);
    return inside;
}
#endif
// Dispatch, PASSIVE_LEVEL or APC_LEVEL, no lock held: before a page-file write is forwarded past the cache. The file
// system may just have given the page file clusters of a deleted file whose cached writes are still in RAM (TRIM off,
// refused by the disk, or not sent yet), and page-file growth does not drain. Written out later, they would overwrite
// this newer page. So drop them, as TRIM does, and wait only for overlapping lower writes already issued and for reads
// or copies still using a block. Neither needs another page-out, and nothing unrelated is waited for.
// False: ordering was switched on meanwhile, so the request takes the ordered path.
// Nothing dirty or in flight: forward without Mutex, which Configure holds while it allocates (it runs only then).
// With clusters smaller than a block the page file can share a block with another file, whose later partial write would
// complete a stale clean copy and write it back over the page. So a write that ends inside a block also drops clean ones.
bool QcCachePreparePageFileWrite(QC_CACHE* c, LONGLONG first, ULONG length)
{
    if (!length || first < 0 || first > MAXLONGLONG - length)
        return true;
    if (!ReadNoFence64(reinterpret_cast<volatile LONG64*>(&c->State.DirtyBytes)) &&
        !ReadNoFence64(reinterpret_cast<volatile LONG64*>(&c->State.InFlightBytes)) &&
        (!ReadNoFence(reinterpret_cast<volatile LONG*>(&c->Count)) || (first % Chunk == 0 && length % Chunk == 0)))
        return true;
    const auto end = first + length;
    bool overlapped = false, waited = false, forward = true;
    ULONGLONG discarded = 0;
    AcquireCache(c);
    for (;;)
    {
        if (FlushOrdering(c))
        {
            forward = false;
            break;
        }
        bool busy = false;
        if (c->Capacity)
            for (auto block = first - first % Chunk; block < end; block += Chunk)
                for (auto i = c->Buckets[Bucket(c, block)]; i != NoSlot;)
                {
                    const auto slot = &c->Slots[i];
                    const auto next = slot->HashNext;
                    const auto index = i;
                    i = next;
                    if (slot->Offset.QuadPart != block)
                        continue;
                    if (slot->InFlight || slot->Filling || (slot->Dirty && slot->Pins))
                    {
                        overlapped = busy = true;
                        continue;
                    }
                    if (slot->Dirty)
                    {
                        const auto before = c->State.DirtyBytes;
                        overlapped = true;
                        TrimSlot(c, index, QcTrimMask(block, first, length));
                        discarded += before - c->State.DirtyBytes;
                    }
                    else
                        TrimSlot(c, index, 0); // A clean copy is stale too.
                }
        if (!busy || c->Gone)
            break;
        waited = true;
        WakeDrainers(c);
        WaitForChange(c);
    }
    if (overlapped)
    {
        ++c->Diagnostics.PageFileOverlaps;
        c->Diagnostics.PageFileDiscardedBytes += discarded;
        if (waited)
            ++c->Diagnostics.PageFileOverlapWaits;
        Publish(c);
        KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE); // A writer may wait for the room this freed.
    }
    ReleaseCache(c);
    return forward;
}
// Hands an asynchronous lower TRIM to an offload thread. The caller (inside this
// TRIM's own ordered processing, with offloads blocked) holds no lock.
static bool OffloadTrim(QC_CACHE* c, PIRP irp, ULONG fence, LONGLONG low, LONGLONG high)
{
    if (!WorkersRunning(c) || !c->CompleteRequest)
        return false;
    KIRQL irql;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    QC_PAGING_READ* entry = nullptr;
    if (!c->PagingStop)
        for (auto& read : c->PagingReads)
            if (!read.Irp)
            {
                entry = &read;
                break;
            }
    if (entry)
    {
        entry->Irp = irp;
        entry->Start = low;
        entry->End = high;
        entry->Sequence = ++c->PagingSequence;
        entry->Started = FALSE;
        entry->Write = entry->WriteThrough = FALSE;
        entry->Trim = TRUE;
        entry->Flush = entry->Forward = entry->Learn = FALSE;
        entry->Fence = fence;
        entry->Source = nullptr;
        // Not counted in PagingQueued: the caller path must not back off while a slow lower TRIM
        // is outstanding (plan 164). Its cache side is applied and its ranges are fenced.
    }
    KeReleaseSpinLock(&c->PagingLock, irql);
    if (!entry)
        return false;
    KeSetEvent(&c->PagingWork, IO_NO_INCREMENT, FALSE);
    return true;
}
// The lower TRIM of TrimFences[fence] returned, or a queued one was dropped unsent: count it and
// lift its fence.
static void FinishAsyncTrim(QC_CACHE* c, ULONG fence, NTSTATUS status, bool sent)
{
    AcquireCache(c);
    if (NT_SUCCESS(status))
        ++c->TrimRequests;
    auto& entry = c->TrimFences[fence];
    if (entry.Queued)
    {
        // Its caller already succeeded. A failed or unsent TRIM only leaves older bytes in
        // sectors the file system no longer uses, so neither faults the cache.
        --c->QueuedTrims;
        if (!sent)
            ++c->Diagnostics.OrderedTrimsDropped;
        else
        {
            ++c->Diagnostics.OrderedTrimsSent;
            if (!NT_SUCCESS(status))
            {
                ++c->Diagnostics.OrderedTrimFailures;
                c->Diagnostics.LastOrderedTrimFailure = { static_cast<ULONG>(status), entry.Flags,
                    entry.Count, entry.Ranges[0].LengthInBytes };
            }
        }
        entry.Queued = entry.Sending = FALSE;
    }
    auto ranges = entry.Ranges;
    if (FlushOrdering(c))
    {
        TrimCached(c, ranges, entry.Count, true, true); // Older dirty versions may now be retained clean.
#if QCACHE_LAB_CONTROLS
        c->EpochNeedsFlush = TRUE; // Only a lower flush makes the TRIM durable before later groups.
#endif
    }
    entry.Ranges = nullptr;
    entry.Count = 0;
    --c->TrimFenceCount;
    Publish(c);
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    WakeDrainers(c);
    ReleaseCache(c);
    ExFreePoolWithTag(ranges, Tag);
}
// Offload thread. QcTrimLabHold holds the lower TRIM first, so trim-cache can act
// while it is outstanding; drain batches are unaffected.
static NTSTATUS WaitTrimEpoch(QC_CACHE* c, ULONG fence)
{
    AcquireCache(c);
    if (!FlushOrdering(c))
    {
        ReleaseCache(c);
        return STATUS_SUCCESS;
    }
    const auto epoch = c->TrimFences[fence].Epoch;
    ++c->EpochWaiters;
    if (c->DrainEpoch < epoch) ++c->Diagnostics.EpochTrimWaits;
    WakeDrainers(c);
    while (c->DrainEpoch < epoch && NT_SUCCESS(c->State.LastError) && !c->Gone && !c->Stop)
    {
        KeClearEvent(&c->Changed);
        ReleaseCache(c);
        LARGE_INTEGER interval;
        interval.QuadPart = -1000000;
        KeWaitForSingleObject(&c->Changed, Executive, KernelMode, FALSE, &interval);
        AcquireCache(c);
    }
    --c->EpochWaiters;
    const auto status = c->Gone ? STATUS_DEVICE_NOT_CONNECTED : c->Stop ? STATUS_DEVICE_NOT_READY : c->State.LastError;
    Publish(c);
    ReleaseCache(c);
    return status;
}
static NTSTATUS RunAsyncTrim(QC_CACHE* c, const QC_PAGING_READ* entry)
{
    auto status = WaitTrimEpoch(c, entry->Fence);
    if (!NT_SUCCESS(status))
    {
        FinishAsyncTrim(c, entry->Fence, status);
        return status;
    }
#if QCACHE_LAB_CONTROLS
    const auto delay = (InterlockedCompareExchange(&c->TrimMode, 0, 0) & QcTrimLabHold) ? QcTrimLabHoldMs : 0UL;
    if (delay)
    {
        LARGE_INTEGER interval;
        interval.QuadPart = -10000LL * delay;
        KeDelayExecutionThread(KernelMode, FALSE, &interval);
    }
#endif
    status = OriginalIo(c, entry->Irp, false);
    FinishAsyncTrim(c, entry->Fence, status);
    return status;
}
// Drainer zero, Mutex released: a queued ordered TRIM's lower request, rebuilt from its fence
// with the caller's flags (that request already completed). *sent: it reached the lower device.
static NTSTATUS SendQueuedTrim(QC_CACHE* c, const DEVICE_DATA_SET_RANGE* ranges, ULONG count, ULONG flags, bool* sent)
{
    *sent = false;
    constexpr ULONG header = (sizeof(DEVICE_MANAGE_DATA_SET_ATTRIBUTES) + alignof(DEVICE_DATA_SET_RANGE) - 1) /
                             alignof(DEVICE_DATA_SET_RANGE) * alignof(DEVICE_DATA_SET_RANGE);
    // The merged ranges came from one caller request whose aligned range array followed its header
    // within a ULONG input length, so this request is never longer.
    const auto rangeBytes = count * static_cast<ULONG>(sizeof(DEVICE_DATA_SET_RANGE));
    const auto length = header + rangeBytes;
    auto request = static_cast<DEVICE_MANAGE_DATA_SET_ATTRIBUTES*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, length, Tag));
    if (!request)
        return STATUS_INSUFFICIENT_RESOURCES;
    request->Size = sizeof(*request);
    request->Action = DeviceDsmAction_Trim;
    request->Flags = flags;
    request->DataSetRangesOffset = header;
    request->DataSetRangesLength = rangeBytes;
    RtlCopyMemory(reinterpret_cast<PUCHAR>(request) + header, ranges, rangeBytes);
    KEVENT completed;
    KeInitializeEvent(&completed, NotificationEvent, FALSE);
    IO_STATUS_BLOCK iosb = {};
    auto irp = IoBuildDeviceIoControlRequest(IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES, c->Lower, request, length,
                                             nullptr, 0, FALSE, &completed, &iosb);
    if (!irp)
    {
        ExFreePoolWithTag(request, Tag);
        return STATUS_INSUFFICIENT_RESOURCES;
    }
    *sent = true;
    auto status = IoCallDriver(c->Lower, irp);
    if (status == STATUS_PENDING)
    {
        KeWaitForSingleObject(&completed, Executive, KernelMode, FALSE, nullptr);
        status = iosb.Status;
    }
    ExFreePoolWithTag(request, Tag); // METHOD_BUFFERED: the request was copied into the IRP's buffer.
    return status;
}
// True while an asynchronous lower TRIM overlapping [first, end) is outstanding.
static bool TrimsOverlap(QC_CACHE* c, LONGLONG first, LONGLONG end)
{
    bool overlap = false;
    KIRQL irql;
    KeAcquireSpinLock(&c->PagingLock, &irql);
    for (const auto& read : c->PagingReads)
        if (read.Irp && read.Trim && read.Start < end && read.End > first)
        {
            overlap = true;
            break;
        }
    KeReleaseSpinLock(&c->PagingLock, irql);
    return overlap;
}
// Mutex held. True while a drainer's outstanding lower write overlaps one of these
// sorted, merged TRIM ranges: the TRIM must not reach the disk first, or that write
// would land afterwards on sectors the file system has just freed.
static bool TrimOverlapsInFlight(QC_CACHE* c, const DEVICE_DATA_SET_RANGE* ranges, ULONG count)
{
    for (const auto& worker : c->Workers)
    {
        if (worker.InFlightStart == worker.InFlightEnd)
            continue;
        for (ULONG i = 0; i < count && ranges[i].StartingOffset < worker.InFlightEnd; ++i)
            if (ranges[i].StartingOffset + static_cast<LONGLONG>(ranges[i].LengthInBytes) > worker.InFlightStart)
                return true;
    }
    return false;
}
// TRIM: the file system declares these sectors free. Cached writes for them are
// dropped instead of written (they would overwrite what the disk now treats as
// unallocated), clean copies are dropped, and only already-issued writes that
// overlap a trimmed range are awaited. Any number of sector-aligned ranges is
// handled; only unknown flags or malformed input take the conservative ordered path.
static bool TryTrim(QC_CACHE* c, PIRP irp, LONGLONG deviceBytes, NTSTATUS* result)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    auto length = stack->Parameters.DeviceIoControl.InputBufferLength;
    if (length < sizeof(DEVICE_MANAGE_DATA_SET_ATTRIBUTES) || !irp->AssociatedIrp.SystemBuffer)
        return false;
    auto input = static_cast<DEVICE_MANAGE_DATA_SET_ATTRIBUTES*>(irp->AssociatedIrp.SystemBuffer);
    if (input->Size != sizeof(*input) || input->Action != DeviceDsmAction_Trim ||
        (input->Flags & ~(DEVICE_DSM_FLAG_TRIM_NOT_FS_ALLOCATED | DEVICE_DSM_FLAG_TRIM_BYPASS_RZAT)) ||
        input->ParameterBlockLength || input->ParameterBlockOffset || input->DataSetRangesOffset < sizeof(*input) ||
        input->DataSetRangesOffset % alignof(DEVICE_DATA_SET_RANGE) || input->DataSetRangesOffset > length ||
        input->DataSetRangesLength > length - input->DataSetRangesOffset || !input->DataSetRangesLength ||
        input->DataSetRangesLength % sizeof(DEVICE_DATA_SET_RANGE))
        return false;
    const ULONG count = input->DataSetRangesLength / sizeof(DEVICE_DATA_SET_RANGE);
    DEVICE_DATA_SET_RANGE local[128];
    auto ranges = local;
    if (count > RTL_NUMBER_OF(local))
    {
        ranges = static_cast<DEVICE_DATA_SET_RANGE*>(
            ExAllocatePool2(POOL_FLAG_NON_PAGED, static_cast<SIZE_T>(count) * sizeof(DEVICE_DATA_SET_RANGE), Tag));
        if (!ranges)
            return false;
    }
    RtlCopyMemory(ranges,
                  static_cast<PUCHAR>(irp->AssociatedIrp.SystemBuffer) + input->DataSetRangesOffset,
                  input->DataSetRangesLength);
    const LONGLONG sector = c->SectorBytes ? c->SectorBytes : 512;
    for (ULONG i = 0; i < count; ++i)
    {
        const auto& range = ranges[i];
        if (range.StartingOffset < 0 || range.StartingOffset > deviceBytes || !range.LengthInBytes ||
            range.LengthInBytes > static_cast<ULONGLONG>(deviceBytes - range.StartingOffset) ||
            range.StartingOffset % sector || range.LengthInBytes % sector)
        {
            if (ranges != local)
                ExFreePoolWithTag(ranges, Tag);
            return false;
        }
    }
    SortTrimRanges(ranges, count);
    // Merge overlap/adjacency so each block's covering ranges are contiguous in the array.
    ULONG merged = 0;
    for (ULONG i = 0; i < count; ++i)
    {
        if (merged && ranges[i].StartingOffset <=
                          ranges[merged - 1].StartingOffset + static_cast<LONGLONG>(ranges[merged - 1].LengthInBytes))
        {
            auto end = max(ranges[i].StartingOffset + static_cast<LONGLONG>(ranges[i].LengthInBytes),
                           ranges[merged - 1].StartingOffset + static_cast<LONGLONG>(ranges[merged - 1].LengthInBytes));
            ranges[merged - 1].LengthInBytes = end - ranges[merged - 1].StartingOffset;
        }
        else
            ranges[merged++] = ranges[i];
    }
    AcquireCache(c);
    for (ULONG i = 0; i < merged; ++i)
        InvalidateSafePaging(c, ranges[i].StartingOffset,
            ranges[i].StartingOffset + static_cast<LONGLONG>(ranges[i].LengthInBytes), QcSafeTrim);
    c->TrimPaused = TRUE;
    // The serialized request worker admits no subsequent writes while this request
    // runs, and TrimPaused starts no new drain batch. Wait only for already-issued
    // lower writes that overlap a trimmed range, NOT all queued payload: waiting for
    // every in-flight batch stalled Eager writes behind each TRIM (plan 158).
    while (TrimOverlapsInFlight(c, ranges, merged) && !c->Gone)
        WaitForChange(c);
    auto status = c->Gone ? STATUS_DEVICE_NOT_CONNECTED : c->State.LastError;
    const auto mode = static_cast<ULONG>(InterlockedCompareExchange(&c->TrimMode, 0, 0));
    if (FlushOrdering(c) && c->WriteEpoch >= MAXULONGLONG - 2)
    {
        status = STATUS_INTEGER_OVERFLOW;
        Fault(c, status);
    }
    // R5: a cache without its optional threads (no memory, no ordering) has nothing cached or ordered to fence, and no
    // thread to send the TRIM: it goes down below on this worker, without a fence.
    if (NT_SUCCESS(status) && (mode & QcTrimAsync) && WorkersRunning(c))
    {
        // Asynchronous lower TRIM: drop the cached data now, fence the ranges so no
        // newer version drains before the lower TRIM completes, and let an offload
        // thread send it while this worker continues with later requests.
        // Ordered Fast (plan 216): queue it instead. The caller completes now and drainer zero
        // sends the lower TRIM after every earlier group, like a write. Completing only after it
        // held the file system behind the whole backlog: 262 s after a flush-heavy burst on C:.
        const bool queue = FlushOrdering(c) && c->Enabled;
        ULONG fence = QcTrimFenceSlots;
        for (ULONG i = 0; i < QcTrimFenceSlots && fence == QcTrimFenceSlots; ++i)
            if (!c->TrimFences[i].Ranges)
                fence = i;
        auto owned = ranges != local ? ranges : nullptr;
        if (fence != QcTrimFenceSlots && !owned)
        {
            owned = static_cast<DEVICE_DATA_SET_RANGE*>(
                ExAllocatePool2(POOL_FLAG_NON_PAGED, static_cast<SIZE_T>(merged) * sizeof(DEVICE_DATA_SET_RANGE), Tag));
            if (owned)
                RtlCopyMemory(owned, ranges, static_cast<SIZE_T>(merged) * sizeof(DEVICE_DATA_SET_RANGE));
        }
        if (fence != QcTrimFenceSlots && owned)
        {
            TrimCached(c, owned, merged, (mode & QcTrimLookup) != 0);
            auto& entry = c->TrimFences[fence];
            if (FlushOrdering(c))
            {
                SealEpoch(c);
                entry.Epoch = c->WriteEpoch;
                c->EpochHasWrites = TRUE;
                SealEpoch(c); // A lower TRIM is its own ordered effect, including an empty range cache.
            }
            else entry.Epoch = 0;
            entry.Ranges = owned;
            entry.Count = merged;
            entry.Low = owned[0].StartingOffset;
            entry.High = owned[merged - 1].StartingOffset + static_cast<LONGLONG>(owned[merged - 1].LengthInBytes);
            entry.Flags = input->Flags;
            entry.Queued = queue;
            entry.Sending = FALSE;
            ++c->TrimFenceCount;
            if (queue)
            {
                if (c->DrainEpoch < entry.Epoch) ++c->Diagnostics.EpochTrimWaits; // Its lower TRIM waits.
                ++c->QueuedTrims;
                ++c->Diagnostics.OrderedTrimsQueued;
            }
            const auto low = entry.Low, high = entry.High;
            c->TrimPaused = FALSE;
            Publish(c);
            KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
            WakeDrainers(c);
            ReleaseCache(c);
            // The fence owns the ranges now, on every path below.
            if (queue)
            {
                irp->IoStatus.Information = 0;
                *result = STATUS_SUCCESS;
                return true;
            }
            if (OffloadTrim(c, irp, fence, low, high))
            {
                InterlockedIncrement64(&c->TrimAsync);
                *result = STATUS_PENDING; // the offload thread completes irp
                return true;
            }
            InterlockedIncrement64(&c->TrimAsyncFallbacks); // table full: send it here
            status = WaitTrimEpoch(c, fence);
            if (NT_SUCCESS(status)) status = OriginalIo(c, irp);
            FinishAsyncTrim(c, fence, status);
            *result = status;
            return true;
        }
        if (owned && owned != ranges)
            ExFreePoolWithTag(owned, Tag);
        if (queue)
        {
            // No fence slot or memory: never hold the caller behind the backlog. Sending no TRIM
            // is always safe (the disk keeps older bytes the file system no longer uses), and
            // Windows' scheduled retrim returns the space later.
            TrimCached(c, ranges, merged, (mode & QcTrimLookup) != 0);
            ++c->Diagnostics.OrderedTrimsSkipped;
            c->TrimPaused = FALSE;
            Publish(c);
            KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
            WakeDrainers(c);
            ReleaseCache(c);
            if (ranges != local)
                ExFreePoolWithTag(ranges, Tag);
            irp->IoStatus.Information = 0;
            *result = STATUS_SUCCESS;
            return true;
        }
        InterlockedIncrement64(&c->TrimAsyncFallbacks); // no fence slot: ordered path
    }
    const bool ordered = FlushOrdering(c);
    if (ordered && NT_SUCCESS(status))
    {
        // No fence/table memory: reconcile the closed history synchronously.
        // Only this unsupported/fallback TRIM path holds the foreground owner.
        TrimCached(c, ranges, merged, (mode & QcTrimLookup) != 0);
        c->TrimPaused = FALSE;
        ReleaseCache(c);
        status = QcCacheBarrier(c, FALSE, QcOrderedBarrier, irp);
    }
    else ReleaseCache(c);
    NTSTATUS orderedFlush = STATUS_SUCCESS;
    if (NT_SUCCESS(status))
    {
        status = OriginalIo(c, irp);
        if (ordered)
        {
            orderedFlush = LowerIo(c, IRP_MJ_FLUSH_BUFFERS);
            if (NT_SUCCESS(status)) status = orderedFlush;
        }
    }
    AcquireCache(c);
    if (!NT_SUCCESS(orderedFlush) && NT_SUCCESS(c->State.LastError)) Fault(c, orderedFlush);
    if (NT_SUCCESS(status))
    {
        ++c->TrimRequests;
        TrimCached(c, ranges, merged, (mode & QcTrimLookup) != 0, ordered);
    }
    c->TrimPaused = FALSE;
    Publish(c);
    KeSetEvent(&c->Changed, IO_NO_INCREMENT, FALSE);
    WakeDrainers(c);
    ReleaseCache(c);
    if (ranges != local)
        ExFreePoolWithTag(ranges, Tag);
    *result = status;
    return true;
}
static NTSTATUS Process(QC_CACHE* c, PIRP irp, LONGLONG deviceBytes)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    irp->IoStatus.Information = 0;
    if (c->State.DeviceBytes != static_cast<ULONGLONG>(deviceBytes))
    {
        // Unchanged for nearly every request: skip the mutex and snapshot copy then.
        AcquireCache(c);
        c->State.DeviceBytes = deviceBytes;
        Publish(c);
        ReleaseCache(c);
    }
    // Even after disconnect, a routed power-down must join already selected work.
    if (c->Gone && !(stack->MajorFunction == IRP_MJ_POWER && stack->Parameters.Power.State.DeviceState != PowerDeviceD0))
    {
        if ((stack->MajorFunction == IRP_MJ_PNP && !QcTrackedUsageNotification(stack)) ||
            stack->MajorFunction == IRP_MJ_POWER || stack->MajorFunction == IRP_MJ_CLEANUP ||
            stack->MajorFunction == IRP_MJ_CLOSE)
            return OriginalIo(c, irp);
        const auto status = STATUS_DEVICE_NOT_CONNECTED;
        if (QcTrackedUsageNotification(stack))
        {
            if (stack->Parameters.UsageNotification.InPath)
                QcCacheRecordUsage(c, stack->Parameters.UsageNotification.Type, FALSE);
            QcCacheRecordUsageCompletion(c, stack->Parameters.UsageNotification.Type,
                stack->Parameters.UsageNotification.InPath, status);
        }
        return status;
    }
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL &&
        stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_OPTIONS_V1)
    {
        if (stack->Parameters.DeviceIoControl.InputBufferLength != sizeof(QC_OPTIONS))
            return STATUS_INVALID_PARAMETER;
        const auto options = *static_cast<QC_OPTIONS*>(irp->AssociatedIrp.SystemBuffer);
        if (!QcValidOptions(options))
            return STATUS_INVALID_PARAMETER;
        AcquireCache(c);
        if (c->Enabled || c->State.DirtyBytes || !NT_SUCCESS(c->State.LastError))
        {
            ReleaseCache(c);
            return STATUS_DEVICE_BUSY;
        }
        ClearClean(c);
        c->Options = options;
        ++c->Generation;
        Publish(c);
        ReleaseCache(c);
        return STATUS_SUCCESS;
    }
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL &&
        stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_CONTROL_V1)
        return Control(c, irp, deviceBytes);
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL &&
        stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_SPECIAL_RANGES_V1)
        return SetSpecialRanges(c, irp);
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL)
    {
        auto code = stack->Parameters.DeviceIoControl.IoControlCode;
        // Neither-I/O and raw controller pass-through from an application may contain
        // uncaptured user pointers, which are not valid on this system worker. Kernel
        // components on a volume stack (snapshots, encryption) send kernel pointers.
        if (irp->RequestorMode != KernelMode &&
            ((code & 3) == METHOD_NEITHER || DEVICE_TYPE_FROM_CTL_CODE(code) == FILE_DEVICE_CONTROLLER))
            return STATUS_NOT_SUPPORTED;
    }
    if (stack->MajorFunction == IRP_MJ_SHUTDOWN)
    {
        AcquireCache(c);
        ++c->Diagnostics.ShutdownBarriers;
        Publish(c);
        ReleaseCache(c);
        auto status = QcCacheBarrier(c, TRUE, QcShutdownBarrier, irp);
        AcquireCache(c);
        c->Suspended = TRUE;
        c->ResumeEnabled = FALSE; // No D0 re-enables the cache after shutdown, even after an earlier power-down (R3).
        Publish(c);
        ReleaseCache(c);
        return NT_SUCCESS(status) ? OriginalIo(c, irp) : status;
    }
    if (stack->MajorFunction == IRP_MJ_POWER)
    {
        // Only device set-power requests reach the request worker; QcDispatch forwards every other power request.
        const auto state = stack->Parameters.Power.State.DeviceState;
        const auto start = KeQueryInterruptTime();
        if (state != PowerDeviceD0)
        {
            AcquireCache(c);
            const bool resumeEnabled = c->Enabled != FALSE;
            ++c->Diagnostics.PowerBarriers;
            Publish(c);
            ReleaseCache(c);
            // R3/R3a: even a failed barrier waits for selected work to retire. Keep
            // failed data for explicit Retry after D0 and always forward power below.
            const auto drained = QcCacheBarrier(c, TRUE, QcPowerBarrier, irp);
            AcquireCache(c);
            const auto retained = c->State.DirtyBytes;
            if (!NT_SUCCESS(drained))
                ++c->Diagnostics.PowerBarrierFailures;
            // Whether D0 may enable the cache again: only after a complete drain. A further power-down before D0
            // keeps what the first one recorded (that one already disabled the cache) unless its own drain failed.
            c->ResumeEnabled = (c->Suspended ? c->ResumeEnabled != FALSE : resumeEnabled) && NT_SUCCESS(drained);
            c->Suspended = TRUE;
            Publish(c);
            ReleaseCache(c);
            if (!NT_SUCCESS(drained))
                DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                           "QueueCache: the drain before a device power-down (state %d; 4 = D3) failed (0x%08X); %llu "
                           "unwritten bytes stay in RAM, and the request is still sent down\n",
                           static_cast<int>(state), drained, retained);
        }
        // The lower stack completes it; its status, not the drain's, is the request's.
        auto status = OriginalIo(c, irp);
        AcquireCache(c);
        ++c->Diagnostics.PowerRequestsForwarded;
        c->Diagnostics.LastPowerState = static_cast<ULONG>(state);
        c->Diagnostics.LastPowerStatus = static_cast<ULONG>(status);
        if (state != PowerDeviceD0)
            c->Diagnostics.LastPowerDownTime = KeQueryInterruptTime() - start;
        if (NT_SUCCESS(status) && state == PowerDeviceD0)
        {
            c->Suspended = FALSE;
            if (QcResumeAfterPower(c->ResumeEnabled != FALSE, c->Capacity != 0,
                                   NT_SUCCESS(c->State.LastError), c->Gone != FALSE))
                EnableCache(c);
            c->ResumeEnabled = FALSE;
            ++c->Generation;
        }
        Publish(c);
        ReleaseCache(c);
        return status;
    }
    if (QcTrackedUsageNotification(stack))
    {

        // In-path was reserved under QueueLock before this request entered the
        // worker. Preserve active routing. If ordinary dirty data predates the
        // first registration, drain only enough to establish its paging reserve.
        auto status = stack->Parameters.UsageNotification.InPath
            ? PrepareUsagePath(c, irp) : STATUS_SUCCESS;
        if (NT_SUCCESS(status))
            status = OriginalIo(c, irp);
        if (stack->Parameters.UsageNotification.InPath)
        {
            if (!NT_SUCCESS(status))
                QcCacheRecordUsage(c, stack->Parameters.UsageNotification.Type, FALSE);
        }
        else if (NT_SUCCESS(status))
            QcCacheRecordUsage(c, stack->Parameters.UsageNotification.Type, FALSE);
        QcCacheRecordUsageCompletion(c, stack->Parameters.UsageNotification.Type,
            stack->Parameters.UsageNotification.InPath, status);
        return status;
    }
    if (stack->MajorFunction == IRP_MJ_PNP && stack->MinorFunction == IRP_MN_QUERY_REMOVE_DEVICE)
    {
        // This IRP is ordered behind all earlier cached writes by the request
        // worker. Keep admission disabled through the PnP transaction, including
        // the interval between our successful query and final removal.
        AcquireCache(c);
        const BOOLEAN wasPending = c->QueryRemovePending;
        const BOOLEAN wasEnabled = c->Enabled;
        ReleaseCache(c);
        // Preserve the original pre-query setting on duplicate queries.
        if (wasPending)
            return OriginalIo(c, irp);
        auto status = QcCacheBarrier(c, TRUE, QcOrderedBarrier, irp);
        if (NT_SUCCESS(status))
            status = OriginalIo(c, irp);
        AcquireCache(c);
        if (NT_SUCCESS(status))
        {
            c->QueryRemovePending = TRUE;
            c->QueryRemoveWasEnabled = wasEnabled;
        }
        else if (!c->Gone && NT_SUCCESS(c->State.LastError) && wasEnabled)
            EnableCache(c);
        Publish(c);
        ReleaseCache(c);
        return status;
    }
    if (stack->MajorFunction == IRP_MJ_PNP && stack->MinorFunction == IRP_MN_CANCEL_REMOVE_DEVICE)
    {
        const auto status = OriginalIo(c, irp);
        AcquireCache(c);
        if (NT_SUCCESS(status) && c->QueryRemovePending)
        {
            if (!c->Gone && NT_SUCCESS(c->State.LastError) && c->QueryRemoveWasEnabled)
                EnableCache(c);
            c->QueryRemovePending = FALSE;
            Publish(c);
        }
        ReleaseCache(c);
        return status;
    }
    // Suspended (after shutdown or leaving D0) only blocks re-enabling the cache.
    // Windows still pages after IRP_MJ_SHUTDOWN (exiting processes fault in
    // kernel code), so requests continue: a successful barrier left the cache
    // disabled and empty, which forwards them; a failed one keeps its dirty data
    // authoritative. Failing them here caused bugcheck 0x7A during restart.
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL &&
        stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES)
    {
        NTSTATUS trimStatus;
        if (TryTrim(c, irp, deviceBytes, &trimStatus))
            return trimStatus;
    }
    if (stack->MajorFunction == IRP_MJ_READ || stack->MajorFunction == IRP_MJ_WRITE)
    {
        auto length = stack->Parameters.Read.Length;
        auto offset = stack->Parameters.Read.ByteOffset.QuadPart;
        if (deviceBytes <= 0 || offset < 0 || offset > deviceBytes ||
            length > static_cast<ULONGLONG>(deviceBytes - offset))
            return STATUS_INVALID_PARAMETER;
        if (c->SectorBytes && (offset % c->SectorBytes || length % c->SectorBytes))
            return STATUS_INVALID_PARAMETER;
        const bool pagingIo = (irp->Flags & IRP_PAGING_IO) != 0;
        const bool write = stack->MajorFunction == IRP_MJ_WRITE;
        if (pagingIo)
            InterlockedIncrement64(write ? &c->PagingRoutedWriteRequests : &c->PagingRoutedReadRequests);
        auto status = write ? Write(c, irp) : Read(c, irp, false, true, nullptr, false, !pagingIo);
        // A page-file learner handed to the offload table (plan 219) is counted when that completes it.
        if (pagingIo && !(write && status == QcWriteTransferred))
            InterlockedIncrement64(write
                ? NT_SUCCESS(status) ? &c->PagingRoutedWriteCompletions : &c->PagingRoutedWriteFailures
                : NT_SUCCESS(status) ? &c->PagingRoutedReadCompletions : &c->PagingRoutedReadFailures);
        return status;
    }
    if (stack->MajorFunction == IRP_MJ_FLUSH_BUFFERS)
    {
        AcquireCache(c);
        ++c->Diagnostics.ApplicationFlushes;
        // With 0% writes every write is already on its way to the disk, so its flush has to go there too: nothing else
        // would keep the file system's order in the disk's own cache, and nothing in RAM could be lost instead.
        const bool defer = c->Enabled && c->UnsafeDefer && WriteLimit(c) != 0;
        const auto error = c->State.LastError;
        if (defer && NT_SUCCESS(error))
        {
            ++c->Diagnostics.DeferredFlushes;
            SealEpoch(c);
        }
        const auto deferredStatus = c->State.LastError;
        Publish(c);
        ReleaseCache(c);
        // Unsafe policy changes only application/OS flush semantics. Never hide an existing I/O error.
        if (defer)
            return deferredStatus;
        return QcCacheBarrier(c, FALSE, QcApplicationBarrier, irp);
    }
    // Before the file system lets go of the volume, put its pending writes on the disk (#21): a detach
    // that follows removes the volume without asking. Clean data stays cached; nothing changed on disk.
    if (QcReleasesMedia(irp, stack))
    {
        AcquireCache(c);
        const bool pending = c->State.DirtyBytes != 0 || c->QueuedTrims; // Queued TRIMs are lower work too.
        if (pending)
        {
            ++c->Diagnostics.OtherBarriers;
            c->Diagnostics.LastBarrierCode = stack->Parameters.DeviceIoControl.IoControlCode;
            c->Diagnostics.LastBarrierAction = 0;
            Publish(c);
        }
        ReleaseCache(c);
        if (pending)
        {
            auto status = QcCacheBarrier(c, FALSE, QcOrderedBarrier, irp);
            if (!NT_SUCCESS(status))
                return status;
        }
        return OriginalIo(c, irp);
    }
    // A query cannot modify media, so it must neither drain nor invalidate cached data.
    // Windows' storage service, NTFS and monitoring tools poll read-only controls (disk
    // geometry/layout, media presence, SMART, IOCTL_STORAGE_FIRMWARE_GET_INFO) every few
    // seconds; treating each one as "unknown, therefore possibly destructive" emptied the
    // whole clean cache within seconds on an otherwise idle disk. Only newly admitted
    // data, real modifications and explicit pause/remove/reconfigure may displace it.
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL)
    {
        // Only explicit observations bypass admission. Other controls retain the
        // existing ordered-worker media-invalidation policy; do not turn every
        // vendor inventory query into a clean-cache wipe as a side effect here.
        if (QcObservationRequest(stack))
            return OriginalIo(c, irp);
        if (!MediaChangingControl(c, irp, stack))
        {
            // Plan 219: evidence that page-file preparation and data-set notifications were not drained.
            const auto code = stack->Parameters.DeviceIoControl.IoControlCode;
            if (code == QcVolumePreparePagingIo || code == IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES)
            {
                AcquireCache(c);
                if (code == QcVolumePreparePagingIo)
                    ++c->Diagnostics.CriticalIoPreparations;
                else
                    ++c->Diagnostics.DataSetNotifications;
                Publish(c);
                ReleaseCache(c);
            }
            return OriginalIo(c, irp);
        }
    }
    // Modifying and unclassified controls (including unsupported TRIM) must not overtake accepted dirty
    // writes or queued ordered TRIMs.
    AcquireCache(c);

    bool dirty = c->State.DirtyBytes != 0 || c->QueuedTrims;
    bool resident = c->CleanCount[0] != 0 || c->CleanCount[1] != 0;
    auto error = c->State.LastError;
    ReleaseCache(c);
    if (!NT_SUCCESS(error))
        return error;
    if (dirty || resident || stack->MajorFunction == IRP_MJ_PNP)
    {
        AcquireCache(c);
        ++c->Diagnostics.OtherBarriers;
        c->Diagnostics.LastBarrierCode =
            stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL
                ? stack->Parameters.DeviceIoControl.IoControlCode
                : stack->MajorFunction;
        c->Diagnostics.LastBarrierAction = DataSetAction(irp, stack); // Which data-set action still drained (plan 219).
        Publish(c);
        ReleaseCache(c);
    }
    // Shadow copies: volsnap's flush-and-hold drains the cache (the snapshot then contains
    // data that was pending in RAM); its other controls, notably release-writes, arrive
    // while volsnap holds every write. Draining then would wait for writes that only that
    // release lets through (found on the VM: the hold timed out and the snapshot failed).
    const bool snapshotControl = (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL ||
                                  stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL) &&
                                 QcSnapshotControlWithoutDrain(stack->Parameters.DeviceIoControl.IoControlCode);
    if (snapshotControl)
        dirty = false;
    auto status = dirty || stack->MajorFunction == IRP_MJ_PNP ? QcCacheBarrier(c, stack->MajorFunction == IRP_MJ_PNP, QcOrderedBarrier, irp)
                                                              : STATUS_SUCCESS;
    // Unknown commands can modify media (including unsupported TRIM shapes).
    // Invalidate AFTER the drain, which may itself have retained clean blocks.
    AcquireCache(c);
    ClearClean(c);
    Publish(c);
    ReleaseCache(c);
    if (!NT_SUCCESS(status))
        return status;
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL)
        return ForwardControl(c, irp);
    return OriginalIo(c, irp);
}
// Request-worker entry point. Offloaded reads run concurrently with the worker,
// so every request class states what it must not overlap:
// - paging read needing lower I/O, or a large read fully in RAM: handed to the
//   offloaded-read threads (never waits here);
// - write: waits only for offloaded reads overlapping its range, servicing
//   independent reads meanwhile; ActiveWrite keeps new offloads out of its range;
// - flush and read-only/observation controls: no slot retirement, no wait;
// - volsnap's prepare-for-snapshot (queued only with ordering on): waits on an offload thread, then
//   continues to volsnap (plan 223);
// - everything else (QueueCache controls, TRIM, power, shutdown, PnP, usage,
//   unknown controls) may retire pinned slots or change device state. It waits
//   for all offloaded reads and blocks new offloads (the synchronous service
//   lane remains) until it completes.
NTSTATUS QcCacheProcess(QC_CACHE* c, PIRP irp, LONGLONG deviceBytes, bool* transferred)
{
    *transferred = false;
    auto stack = IoGetCurrentIrpStackLocation(irp);
    const auto major = stack->MajorFunction;
    if (major == IRP_MJ_READ)
    {
        if (QcCacheOffloadPagingRead(c, irp, deviceBytes))
        {
            *transferred = true;
            return STATUS_PENDING;
        }
        // An older write whose copy is still offloaded owns Filling blocks in this
        // range; this read must return its data, so wait until it is published.
        const auto first = stack->Parameters.Read.ByteOffset.QuadPart;
        const auto length = stack->Parameters.Read.Length;
        if (first >= 0 && length)
            WaitForPagingReads(c, first, first > MAXLONGLONG - static_cast<LONGLONG>(length) ? MAXLONGLONG : first + length,
                               nullptr, nullptr, true);
        auto status = Process(c, irp, deviceBytes);
        if (status != QcReadMissOffload)
            return status;
        if (QcCacheOffloadPagingRead(c, irp, deviceBytes, true))
        {
            *transferred = true;
            return STATUS_PENDING;
        }
        return Read(c, irp); // Refused (table full, overlapping write or fence): the worker reads it.
    }
    if (major == IRP_MJ_WRITE)
    {
        const auto first = stack->Parameters.Write.ByteOffset.QuadPart;
        const auto length = stack->Parameters.Write.Length;
        if (first < 0 || !length)
            return Process(c, irp, deviceBytes); // Rejected or a no-op; owns no range.
        const auto end = first > MAXLONGLONG - static_cast<LONGLONG>(length) ? MAXLONGLONG : first + length;
        AcquireCache(c);
        c->ActiveWrite = TRUE;
        c->ActiveWriteStart = first;
        c->ActiveWriteEnd = end;
        ReleaseCache(c);
        WaitForPagingReads(c, first, end, irp, &c->PagingOffloadWriteWaits);
        auto status = Process(c, irp, deviceBytes);
        AcquireCache(c);
        c->ActiveWrite = FALSE;
        ReleaseCache(c);
        // Write offloaded its payload copy: the thread completes irp.
        *transferred = status == QcWriteTransferred;
        return status;
    }
    const bool control = major == IRP_MJ_DEVICE_CONTROL || major == IRP_MJ_INTERNAL_DEVICE_CONTROL;
    if (control && CopyOffload(irp, stack))
    {
        AcquireCache(c);
        const bool refuse = c->Enabled != FALSE;
        ReleaseCache(c);
        if (refuse)
            return STATUS_NOT_SUPPORTED; // Before any offload wait or barrier (plan 221).
    }
    // Queued here only with write ordering on (QcDispatch); never a barrier (plan 223).
    if (control && stack->Parameters.DeviceIoControl.IoControlCode == QcVolsnapPrepareForSnapshot)
    {
        const auto status = OffloadOrderedFlush(c, irp, true) ? QcControlForwarded : ForwardControl(c, irp);
        *transferred = status == QcControlForwarded;
        return status;
    }
    if (major == IRP_MJ_FLUSH_BUFFERS || (control && (QcObservationRequest(stack) || !MediaChangingControl(c, irp, stack))))
        return Process(c, irp, deviceBytes);
    AcquireCache(c);
    c->OffloadBlocked = TRUE;
    ReleaseCache(c);
    // TRIMs commute, so an asynchronous TRIM waits for other offloads (their pins and
    // copies) but not for earlier outstanding lower TRIMs. Neither it nor QueueCache's
    // explicit flush or lab gate waits for page-file learners (plan 219): learners pin
    // nothing, a TRIM queues behind them, the flush waits for its own groups (plan 217),
    // and a learner may be waiting for the hold that the gate command releases. Every
    // other control, including release and reconfiguration, still waits for them.
    if (control && stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES &&
        (InterlockedCompareExchange(&c->TrimMode, 0, 0) & QcTrimAsync))
        WaitForPagingReads(c, MINLONGLONG, MAXLONGLONG, nullptr, &c->PagingOffloadIdleWaits, false, false, false);
    else if (control && IgnoresPagingLearners(irp, stack))
        WaitForPagingReads(c, MINLONGLONG, MAXLONGLONG, nullptr, &c->PagingOffloadIdleWaits, false, true, false);
    else
        QcCacheWaitPagingReads(c);
    auto status = Process(c, irp, deviceBytes);
    AcquireCache(c);
    c->OffloadBlocked = FALSE;
    ReleaseCache(c);
    // A forwarded media-changing control: the lower device completes it.
    *transferred = control && status == QcControlForwarded;
    return status;
}
