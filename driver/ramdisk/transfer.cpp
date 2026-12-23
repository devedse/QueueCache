// SPDX-License-Identifier: MIT
// Copies and per-processor worker threads (see the strategy note in provider.h).
#include "provider.h"

struct SPLIT;
struct HELP { WORK Work; SPLIT* Split; BOOLEAN Taken; LONG64 PostedAt; };
// One large transfer copied in chunks by its submitter and any workers that join; lives on
// the submitter's stack. An asynchronous read's split is allocated (AsyncSplits) and copied
// by workers only: the worker that copies the last chunk completes it, and the last
// reference (each posted help, plus the submitter while posting) frees it.
struct SPLIT
{
    QC_RAM_STORE* Store; PUCHAR Buffer; ULONGLONG Offset; ULONG Bytes, Chunk, Chunks; BOOLEAN Write;
    volatile LONG Next, Helpers;
    HELP Help[MaxWorkers];
    BOOLEAN Diagnostic, Sampled;
    volatile LONG Copied, References;
    QC_RAM_READ_DONE* Done; PVOID DoneContext; ADAPTER* Adapter;
};

// Small transfers are cheapest inline (completed during StartIo). A large write goes to a
// worker when the submitter keeps others in flight; a run of writes that each found nothing
// outstanding means queue depth 1, so copy inline and probe a worker periodically.
static constexpr LONG InlineAfter = 16, ProbeEvery = 64;
bool UseWorker(ADAPTER* adapter, DISK* disk, ULONG bytes)
{
    // Reads copy fastest split (CopySplit); queued writes gain more from returning at once.
    if (!adapter->WorkerCount || bytes < WorkerMinBytes) return false;
    if (ReadNoFence(&disk->Outstanding) > 0) { disk->InlineStreak = 0; return true; }
    if (disk->InlineStreak < InlineAfter) { ++disk->InlineStreak; return true; }
    return ++disk->Probe % ProbeEvery == 0;
}
static bool Post(WORKER* worker, WORK* work)
{
    KIRQL irql; KeAcquireSpinLock(&worker->Lock, &irql);
    if (work->Kind == WorkRequest)
    {
        auto request = CONTAINING_RECORD(work, REQUEST, Work);
        // Reset closes the epoch before taking this same lock. Either its scan can
        // see the insertion, a worker owns it, or StartIo keeps ownership here.
        if (worker->Adapter->Closing || !CurrentEpoch(worker->Adapter, request->Epoch))
        {
            KeReleaseSpinLock(&worker->Lock, irql);
            return false;
        }
        InterlockedIncrement(&request->Disk->Outstanding);
    }
    InsertTailList(&worker->Queue, &work->Link);
    const bool wake = worker->Sleeping; worker->Sleeping = FALSE;
    KeReleaseSpinLock(&worker->Lock, irql);
    if (wake) KeSetEvent(&worker->Work, IO_NO_INCREMENT, FALSE);
    return true; // The SRB extension may already be gone.
}
bool QueueTransfer(ADAPTER* adapter, REQUEST* request)
{
    const auto count = adapter->WorkerCount;
    if (!count) return false;
    auto index = static_cast<ULONG>(InterlockedIncrement(&adapter->NextWorker)) % count;
    if (count > 1 && adapter->Workers[index].Processor == KeGetCurrentProcessorNumberEx(nullptr)) index = (index + 1) % count;
    request->Work.Kind = WorkRequest;
    return Post(&adapter->Workers[index], &request->Work);
}

#if QCACHE_LAB_CONTROLS
// Only a dequeued worker can pause, between chunks with no locks held. A lost
// controller cannot hold up removal indefinitely or delay worker shutdown.
static void PauseWorker(ADAPTER* adapter, DISK* disk, LONG expected, LONG held)
{
    NT_ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);
    if (InterlockedCompareExchange(&disk->ResetProbe, held, expected) != expected) return;
    LARGE_INTEGER delay{}; delay.QuadPart = -10000; // 1 ms
    while (disk->ResetProbe == held && !adapter->Closing && KeQueryInterruptTime() < disk->ProbeDeadline)
        KeDelayExecutionThread(KernelMode, FALSE, &delay);
    InterlockedCompareExchange(&disk->ResetProbe, ProbeExpired, held);
}
#endif

// Only mapped, resident bytes under this lock. Concurrent writers share it.
// An exclusive epoch change therefore observes every old chunk finished, and
// no later chunk of that request can start. Do not recheck after the last copy.
static constexpr ULONG MutationChunk = 16 * 1024;
bool Mutate(ADAPTER* adapter, DISK* disk, LONG64 epoch, ULONGLONG offset, PUCHAR data, ULONG bytes, Mutation kind)
{
    while (bytes)
    {
        const auto part = min(bytes, MutationChunk);
        const auto irql = ExAcquireSpinLockShared(&adapter->MutationLock);
        const bool current = CurrentEpoch(adapter, epoch);
        if (current) QcRamStoreCopy(&disk->Store, offset, data, part, true, kind == Mutation::Unmap);
        ExReleaseSpinLockShared(&adapter->MutationLock, irql);
        if (!current) return false;
#if QCACHE_LAB_CONTROLS
        if (kind == Mutation::Worker && offset == (1ULL << 20) && bytes == WorkerMinBytes && disk->ResetProbe == ProbeArmed)
            PauseWorker(adapter, disk, ProbeArmed, ProbeHeld);
#endif
        offset += part; bytes -= part;
        if (data) data += part;
    }
    return true;
}

// The queue lock transfers sole ownership to either WorkerMain or ResetTransfers.
// Only the owner ends admission, releases the reference and returns the SRB.
static void Finish(ADAPTER* adapter, REQUEST* request, bool detached = false)
{
    auto disk = request->Disk; auto srb = request->Srb;
    if (detached || !Mutate(adapter, disk, request->Epoch, request->Offset, request->Buffer, request->Bytes, Mutation::Worker))
    {
#if QCACHE_LAB_CONTROLS
        if (detached) InterlockedIncrement64(&disk->ResetDetached);
        else
        {
            InterlockedIncrement64(&disk->ResetInterrupted);
            // Inspect the bytes before RequestComplete allows a fresh class retry.
            if (disk->ResetProbe == ProbeResume) PauseWorker(adapter, disk, ProbeResume, ProbeInspect);
        }
#endif
        ResetStatus(srb);
    }
    else QcRamTimingEnd(&disk->Store, true, request->Started);
    QcRamStoreEndWrite(&disk->Store);
    InterlockedDecrement(&disk->Outstanding);
    DereferenceDisk(disk);
    KIRQL irql; KeRaiseIrql(DISPATCH_LEVEL, &irql);
    StorPortNotification(RequestComplete, adapter, srb);
    KeLowerIrql(irql);
}

// IOCTL_STORAGE_RESET_BUS can arrive at PASSIVE_LEVEL. Never hold the mutation
// lock across a queue lock, a completion, or a wait for a passive worker.
void ResetTransfers(ADAPTER* adapter, ULONG pathId)
{
    NT_ASSERT(KeGetCurrentIrql() <= DISPATCH_LEVEL);
    if (pathId != 0) return; // FindAdapter exposes only bus 0.
    KIRQL irql; KeRaiseIrql(DISPATCH_LEVEL, &irql);
    auto previous = ExAcquireSpinLockExclusive(&adapter->MutationLock);
    if (++adapter->Resets == 1) InterlockedIncrement64(&adapter->ResetEpoch);
    ExReleaseSpinLockExclusive(&adapter->MutationLock, previous);
    LIST_ENTRY detached; InitializeListHead(&detached);
    for (ULONG i = 0; i < adapter->WorkerCount; ++i)
    {
        auto worker = &adapter->Workers[i];
        KeAcquireSpinLockAtDpcLevel(&worker->Lock);
        for (auto entry = worker->Queue.Flink; entry != &worker->Queue;)
        {
            const auto next = entry->Flink;
            const auto work = CONTAINING_RECORD(entry, WORK, Link);
            if (work->Kind == WorkRequest && static_cast<ULONG>(CONTAINING_RECORD(work, REQUEST, Work)->Srb->PathId) == pathId)
            {
                RemoveEntryList(entry);
                InsertTailList(&detached, entry);
            }
            entry = next;
        }
        KeReleaseSpinLockFromDpcLevel(&worker->Lock);
    }
    while (!IsListEmpty(&detached))
    {
        auto request = CONTAINING_RECORD(CONTAINING_RECORD(RemoveHeadList(&detached), WORK, Link), REQUEST, Work);
        Finish(adapter, request, true);
    }
    previous = ExAcquireSpinLockExclusive(&adapter->MutationLock);
    if (--adapter->Resets == 0) InterlockedIncrement64(&adapter->ResetEpoch);
    ExReleaseSpinLockExclusive(&adapter->MutationLock, previous);
    KeLowerIrql(irql);
}
static void CopyChunks(SPLIT* split, bool helper = false)
{
    ULONG copied = 0;
    for (;;)
    {
        const auto index = static_cast<ULONG>(InterlockedIncrement(&split->Next) - 1);
        if (index >= split->Chunks) break;
        const auto start = index * split->Chunk, bytes = min(split->Chunk, split->Bytes - start);
        QcRamStoreCopy(split->Store, split->Offset + start, split->Buffer + start, bytes, split->Write);
        if (split->Diagnostic) copied += bytes;
    }
    if (split->Diagnostic)
        InterlockedAdd64(helper ? &split->Store->Coordination.Counts.HelperBytes : &split->Store->Coordination.Counts.CallerBytes, copied);
}
static void CopyAsyncChunks(SPLIT* split)
{
    for (;;)
    {
        const auto index = static_cast<ULONG>(InterlockedIncrement(&split->Next) - 1);
        if (index >= split->Chunks) return; // Taken by another worker; the split may be complete.
        const auto start = index * split->Chunk, bytes = min(split->Chunk, split->Bytes - start);
        QcRamStoreCopy(split->Store, split->Offset + start, split->Buffer + start, bytes, false);
        if (static_cast<ULONG>(InterlockedIncrement(&split->Copied)) == split->Chunks)
            split->Done(split->DoneContext); // The caller's hold on the store ends here.
    }
}
static void ReleaseAsync(SPLIT* split)
{
    if (InterlockedDecrement(&split->References) == 0) ExFreeToLookasideListEx(split->Adapter->AsyncSplits, split);
}
static void WorkerMain(PVOID context)
{
    auto worker = static_cast<WORKER*>(context); auto adapter = worker->Adapter;
    KeSetSystemAffinityThreadEx(static_cast<KAFFINITY>(1) << worker->Processor);
    bool spin = false;
    for (;;)
    {
        WORK* work = nullptr;
        // Read before the queue: everything was posted before Closing was set, so a queue found empty stays empty.
        const bool closing = adapter->Closing != FALSE;
        // Stay at DISPATCH_LEVEL from taking a help request until its chunks are copied:
        // the submitter spins for this worker, so it must not be preempted in between.
        KIRQL irql; KeRaiseIrql(DISPATCH_LEVEL, &irql);
        KeAcquireSpinLockAtDpcLevel(&worker->Lock);
        if (!IsListEmpty(&worker->Queue))
        {
            // Removal claims the work; a bus reset may instead remove a waiting request (ResetTransfers).
            work = CONTAINING_RECORD(RemoveHeadList(&worker->Queue), WORK, Link);
            // Taken and Helpers change under the queue lock that CopySplit's withdrawal holds.
            if (work->Kind == WorkHelp)
            {
                auto help = CONTAINING_RECORD(work, HELP, Work); help->Taken = TRUE;
                InterlockedIncrement(&help->Split->Helpers);
                if (help->Split->Diagnostic)
                {
                    auto& counts = help->Split->Store->Coordination.Counts;
                    InterlockedIncrement64(&counts.Taken);
                    InterlockedOr64(&counts.HelperCpuMask, 1LL << worker->Processor);
                    if (help->PostedAt)
                    {
                        InterlockedAdd64(&counts.TakeTicks, KeQueryPerformanceCounter(nullptr).QuadPart - help->PostedAt);
                        InterlockedIncrement64(&counts.TakeSamples);
                    }
                }
            }
        }
        KeReleaseSpinLockFromDpcLevel(&worker->Lock);
        const bool found = work != nullptr;
        if (found && work->Kind == WorkHelp)
        {
            // The help request lives on the submitter's stack; it may be gone after the decrement.
            auto split = CONTAINING_RECORD(work, HELP, Work)->Split;
            CopyChunks(split, true); InterlockedDecrement(&split->Helpers); work = nullptr;
        }
        else if (found && work->Kind == WorkAsyncHelp)
        {
            auto split = CONTAINING_RECORD(work, HELP, Work)->Split;
            CopyAsyncChunks(split); ReleaseAsync(split); work = nullptr;
        }
        KeLowerIrql(irql);
        if (found)
        {
            if (work) Finish(adapter, CONTAINING_RECORD(work, REQUEST, Work));
            spin = true; continue;
        }
        if (closing) break;
        if (spin)
        {
            // Just finished a request: poll briefly before paying for a sleep and wake-up.
            spin = false;
            LARGE_INTEGER frequency; const auto start = KeQueryPerformanceCounter(&frequency).QuadPart;
            const auto limit = frequency.QuadPart * WorkerSpinMicroseconds / 1000000;
            bool arrived = false;
            while (!(arrived = ReadPointerNoFence(reinterpret_cast<PVOID volatile*>(&worker->Queue.Flink)) != &worker->Queue) &&
                   !adapter->Closing && KeQueryPerformanceCounter(nullptr).QuadPart - start < limit)
                for (ULONG i = 0; i < 64; ++i) YieldProcessor();
            if (arrived) continue;
        }
        bool sleep = false;
        KeAcquireSpinLock(&worker->Lock, &irql);
        if (IsListEmpty(&worker->Queue) && !adapter->Closing) { worker->Sleeping = TRUE; KeClearEvent(&worker->Work); sleep = true; }
        KeReleaseSpinLock(&worker->Lock, irql);
        if (sleep) KeWaitForSingleObject(&worker->Work, Executive, KernelMode, FALSE, nullptr);
    }
    PsTerminateSystemThread(STATUS_SUCCESS);
}
void StopWorkers(ADAPTER* adapter)
{
    adapter->Closing = TRUE;
    for (ULONG i = 0; i < adapter->WorkerCount; ++i)
    {
        auto worker = &adapter->Workers[i];
        // Serialize with the final Closing check and KeClearEvent before sleep.
        KIRQL irql; KeAcquireSpinLock(&worker->Lock, &irql);
        KeSetEvent(&worker->Work, IO_NO_INCREMENT, FALSE);
        KeReleaseSpinLock(&worker->Lock, irql);
    }
    for (ULONG i = 0; i < adapter->WorkerCount; ++i)
    {
        auto& thread = adapter->Workers[i].Thread;
        auto status = ZwWaitForSingleObject(thread, FALSE, nullptr);
        NT_ASSERT(status == STATUS_SUCCESS);
        status = ZwClose(thread);
        NT_ASSERT(NT_SUCCESS(status)); UNREFERENCED_PARAMETER(status);
        thread = nullptr;
    }
    adapter->WorkerCount = 0;
#if DBG
    for (const auto& worker : adapter->Workers) NT_ASSERT(!worker.Thread);
#endif
    // Every posted help was processed before its worker exited; no split remains.
    if (adapter->AsyncSplits)
    {
        ExDeleteLookasideListEx(adapter->AsyncSplits);
        ExFreePoolWithTag(adapter->AsyncSplits, Tag);
        adapter->AsyncSplits = nullptr;
    }
}
void StartWorkers(ADAPTER* adapter)
{
    auto splits = static_cast<PLOOKASIDE_LIST_EX>(ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(LOOKASIDE_LIST_EX), Tag));
    if (splits && !NT_SUCCESS(ExInitializeLookasideListEx(splits, nullptr, nullptr, NonPagedPoolNx, 0, sizeof(SPLIT), Tag, 0)))
    {
        ExFreePoolWithTag(splits, Tag);
        splits = nullptr;
    }
    adapter->AsyncSplits = splits; // Null disables asynchronous reads.
    const auto processors = KeQueryActiveProcessorCountEx(0);
    const auto wanted = min(processors, MaxWorkers);
    for (ULONG i = 0; i < wanted; ++i)
    {
        auto worker = &adapter->Workers[i];
        KeInitializeSpinLock(&worker->Lock); InitializeListHead(&worker->Queue);
        KeInitializeEvent(&worker->Work, SynchronizationEvent, FALSE);
        worker->Processor = i; worker->Adapter = adapter;
        OBJECT_ATTRIBUTES attributes; InitializeObjectAttributes(&attributes, nullptr, OBJ_KERNEL_HANDLE, nullptr, nullptr);
        HANDLE handle;
        if (!NT_SUCCESS(PsCreateSystemThread(&handle, SYNCHRONIZE, &attributes, nullptr, nullptr, WorkerMain, worker))) break;
        // No fallible step between creation and ownership. A later failure leaves this prefix usable.
        worker->Thread = handle;
        adapter->WorkerCount = i + 1;
    }
#if DBG
    for (ULONG i = 0; i < MaxWorkers; ++i)
        NT_ASSERT((adapter->Workers[i].Thread != nullptr) == (i < adapter->WorkerCount));
#endif
}
// Copy a large transfer in chunks; workers that are awake join in. Unclaimed help requests
// are withdrawn, so the submitter never waits for a sleeping worker to wake.
void CopySplit(ADAPTER* adapter, QC_RAM_STORE* store, ULONGLONG offset, PUCHAR buffer, ULONG bytes, bool write)
{
    SPLIT split{}; split.Store = store; split.Buffer = buffer; split.Offset = offset; split.Bytes = bytes; split.Write = write;
    split.Chunk = SplitChunk; split.Chunks = (bytes + split.Chunk - 1) / split.Chunk;
    // Read-only research scope. The held rundown covers every stack-backed helper.
    split.Diagnostic = !write && QcRamCoordinationBegin(&store->Coordination);
    if (split.Diagnostic)
    {
        const auto sequence = InterlockedIncrement64(&store->Coordination.Counts.Splits);
        InterlockedAdd64(&store->Coordination.Counts.SplitBytes, bytes);
        split.Sampled = (sequence & 63) == 1;
        if (split.Sampled) InterlockedIncrement64(&store->Coordination.Counts.SampledSplits);
    }
    LONG64 stamp = split.Sampled ? KeQueryPerformanceCounter(nullptr).QuadPart : 0;
    const auto current = KeGetCurrentProcessorNumberEx(nullptr);
    WORKER* targets[MaxWorkers]{}; ULONG helpers = 0;
    for (ULONG i = 0; i < adapter->WorkerCount && helpers + 1 < split.Chunks; ++i)
    {
        auto worker = &adapter->Workers[i];
        if (worker->Processor == current) continue;
        auto help = &split.Help[helpers]; help->Work.Kind = WorkHelp; help->Split = &split;
        if (split.Sampled) help->PostedAt = KeQueryPerformanceCounter(nullptr).QuadPart;
        Post(worker, &help->Work);
        if (split.Diagnostic) InterlockedIncrement64(&store->Coordination.Counts.Posted);
        targets[helpers++] = worker;
    }
    if (stamp) InterlockedAdd64(&store->Coordination.Counts.PostTicks, KeQueryPerformanceCounter(nullptr).QuadPart - stamp);
    CopyChunks(&split);
    stamp = split.Sampled ? KeQueryPerformanceCounter(nullptr).QuadPart : 0;
    for (ULONG i = 0; i < helpers; ++i)
    {
        KIRQL irql; KeAcquireSpinLock(&targets[i]->Lock, &irql);
        if (!split.Help[i].Taken)
        {
            RemoveEntryList(&split.Help[i].Work.Link);
            if (split.Diagnostic) InterlockedIncrement64(&store->Coordination.Counts.Withdrawn);
        }
        KeReleaseSpinLock(&targets[i]->Lock, irql);
    }
    if (stamp) InterlockedAdd64(&store->Coordination.Counts.WithdrawTicks, KeQueryPerformanceCounter(nullptr).QuadPart - stamp);
    stamp = split.Sampled ? KeQueryPerformanceCounter(nullptr).QuadPart : 0;
    while (ReadNoFence(&split.Helpers)) YieldProcessor();
    if (stamp) InterlockedAdd64(&store->Coordination.Counts.WaitTicks, KeQueryPerformanceCounter(nullptr).QuadPart - stamp);
    if (split.Diagnostic) QcRamCoordinationEnd(&store->Coordination);
}
// Direct access (volume filter): split a large copy across idle workers. Raised to
// DISPATCH_LEVEL as in StartIo, so the request is copied without being preempted.
void LargeCopy(PVOID context, QC_RAM_STORE* store, ULONGLONG offset, PUCHAR buffer, ULONG bytes, BOOLEAN write)
{
    auto adapter = static_cast<ADAPTER*>(context);
    KIRQL irql; KeRaiseIrql(DISPATCH_LEVEL, &irql);
    if (adapter->WorkerCount > 1 && bytes >= 2 * SplitChunk) CopySplit(adapter, store, offset, buffer, bytes, write != FALSE);
    else QcRamStoreCopy(store, offset, buffer, bytes, write != FALSE);
    KeLowerIrql(irql);
}
// Asynchronous Direct read (default-off experiment, ramasync.h): the same chunks and
// helpers as CopySplit, but the submitter returns at once instead of copying and waiting.
// Helpers receive work on every read, so they stay awake between reads. Workers outlive
// the request: the store is held by the caller until done runs, and the adapter withdraws
// every view before stopping its workers.
BOOLEAN LargeReadAsync(PVOID context, QC_RAM_STORE* store, ULONGLONG offset, PUCHAR buffer, ULONG bytes,
    QC_RAM_READ_DONE* done, PVOID doneContext)
{
    auto adapter = static_cast<ADAPTER*>(context);
    // At least two helpers on other processors, or splitting buys nothing over inline.
    if (!adapter->AsyncSplits || adapter->Closing || adapter->WorkerCount < 3 || bytes < 2 * SplitChunk) return FALSE;
    auto split = static_cast<SPLIT*>(ExAllocateFromLookasideListEx(adapter->AsyncSplits));
    if (!split) return FALSE;
    RtlZeroMemory(split, sizeof(*split));
    split->Store = store; split->Buffer = buffer; split->Offset = offset; split->Bytes = bytes;
    split->Chunk = SplitChunk; split->Chunks = (bytes + SplitChunk - 1) / SplitChunk;
    split->Done = done; split->DoneContext = doneContext; split->Adapter = adapter;
    split->References = 1; // Until every help is posted.
    KIRQL irql; KeRaiseIrql(DISPATCH_LEVEL, &irql);
    const auto current = KeGetCurrentProcessorNumberEx(nullptr);
    ULONG helpers = 0;
    for (ULONG i = 0; i < adapter->WorkerCount && helpers < split->Chunks; ++i)
    {
        auto worker = &adapter->Workers[i];
        if (worker->Processor == current) continue; // This processor returns to the submitter.
        auto help = &split->Help[helpers++]; help->Work.Kind = WorkAsyncHelp; help->Split = split;
        InterlockedIncrement(&split->References);
        Post(worker, &help->Work);
    }
    KeLowerIrql(irql);
    ReleaseAsync(split);
    return TRUE;
}
