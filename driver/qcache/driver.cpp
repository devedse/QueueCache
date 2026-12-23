// SPDX-License-Identifier: MIT
// Current QueueCache storage filter. It remains inactive pass-through until an
// explicit cache configuration enables routing for a supported disk.
#include <ntifs.h>
#include <ntdddisk.h>
#include <ntddstor.h>
#include <ntstrsafe.h>
#include "qcachemsg.h"
#include "qcstats.h"
#include "observation.h"
#include "readselection.h"
#include "devicecontrol.h"
#include "../shared/budgetprotocol.h"
#include "../shared/buildvariant.h"
#if QCACHE_CACHE_DRIVER
#include "writecache.h"
#include "ramdirect.h"
#endif

constexpr ULONG RecentKept = 16; // QC_EXTENSION::RecentRequests
struct QC_EXTENSION
{
    PDEVICE_OBJECT Self;
    PDEVICE_OBJECT Pdo;
    PDEVICE_OBJECT Lower;
    IO_REMOVE_LOCK RemoveLock;
    volatile LONG64 ReadBytes;
    volatile LONG64 WrittenBytes;
    LARGE_INTEGER Size;
#if QCACHE_CACHE_DRIVER
    QC_CACHE Cache;
    QC_RAM_BINDING RamDirect; // Direct access when the volume is on a QueueCache RAM disk.
    GUID RamResource;         // From the RAM disk's serial (EnsureDeviceGeometry).
    BOOLEAN RamSerial;
    ULONG RecentRequests[RecentKept]; // RecordRecent: the last non-data requests, for the removal event.
    volatile LONG RecentCount;
#endif
#if QCACHE_SERIALIZED_IO
    IO_CSQ Csq;
    KSPIN_LOCK QueueLock;
    LIST_ENTRY Pending;
    KEVENT WorkAvailable;
    HANDLE Worker;
    BOOLEAN Closing; // Protected by QueueLock, including the CSQ insertion gate.
    BOOLEAN Routing; // QueueLock: transition gate between direct I/O and cached I/O.
    LONG DirectCount;
    LONG PendingControls;
    KEVENT DirectIdle;
    ULONGLONG NextSequence;
    ULONGLONG ReadServiceEpoch;                // Normal worker admissions, not drain wakeups.
    QcReadSelection<LIST_ENTRY> ReadSelection; // QueueLock; see readselection.h.
    bool ReadSelectionAllowsFlush;             // Reset cursors when the eligibility changes.
    ULONGLONG QueueDepth, QueueWaitTicks, MaxQueueWaitTicks, ActiveMajor, ActiveSince;
    BOOLEAN CallerActive; // QueueLock: a caller-thread request owns the cache (counted in DirectCount).
    volatile LONG GeometryState; // EnsureDeviceGeometry: 0 not known, 1 querying, 2 done; set under QueueLock.
    KEVENT GeometryReady;        // QueueLock with GeometryState: cleared when a query starts, set when it ends.
    ULONG CallerStreak;   // QueueLock: caller-path requests since the last probe via the worker.
    ULONG WorkerWindow;   // QueueLock: candidates still routed to the worker (QcCallerPathWorkerWindow).
#endif
};
// Attachment policy (QcShouldAttach), read once at load (ReadServiceSettings). LegacySelector: AllowedDriverKey
// holds a valid LabAllowedDriverKey; read only without class coverage.
static WCHAR ExpectedDriverKey[512];
static UNICODE_STRING AllowedDriverKey;
static BOOLEAN ClassCoverage, LegacySelector;
#if QCACHE_LAB_CONTROLS
// Lab bisection aid for the volume-filter branch (service value DiagnosticMode, read
// once at load): 1 = attach as a pure pass-through filter (no cache, no threads),
// 2 = do not mirror DO_POWER_PAGABLE, 4 = skip paging classification at dispatch (and its counters, V34's included),
// 8 = never query the length/geometry (see EnsureDeviceGeometry). Lab faults for the
// optional setup steps (stabilization R9): 16 = no budget control device, 32 = every
// volume attached as if its shutdown notification failed (no cache), 64 = no volume
// attached, as if each request worker failed to start.
static ULONG DiagnosticMode;
#endif
extern "C" DRIVER_INITIALIZE DriverEntry;
DRIVER_ADD_DEVICE QcAddDevice;
DRIVER_DISPATCH QcDispatch;
DRIVER_UNLOAD QcUnload;
IO_COMPLETION_ROUTINE QcCompletion;
IO_COMPLETION_ROUTINE QcStartCompletion;

static NTSTATUS Complete(PIRP irp, NTSTATUS status, ULONG_PTR bytes = 0)
{
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = bytes;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

NTSTATUS QcCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    if (irp->PendingReturned)
        IoMarkIrpPending(irp);
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return STATUS_CONTINUE_COMPLETION;
}

NTSTATUS QcStartCompletion(PDEVICE_OBJECT, PIRP, PVOID context)
{
    KeSetEvent(static_cast<PKEVENT>(context), IO_NO_INCREMENT, FALSE);
    return STATUS_MORE_PROCESSING_REQUIRED;
}

#if QCACHE_CACHE_DRIVER
static void UsageStateChanged(QC_EXTENSION* ext)
{
    if (QcCachePagingPathCount(&ext->Cache) > 0)
        ext->Self->Flags &= ~DO_POWER_PAGABLE;
    else if (!(ext->Self->Flags & DO_POWER_INRUSH))
        ext->Self->Flags |= DO_POWER_PAGABLE;
    IoInvalidateDeviceState(ext->Pdo);
}

static NTSTATUS UsageInCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    if (irp->PendingReturned)
        IoMarkIrpPending(irp);
    // In-path is recorded before forwarding so cache activation cannot race a
    // pending usage notification. Roll it back only if the lower stack rejects it.
    auto type = IoGetCurrentIrpStackLocation(irp)->Parameters.UsageNotification.Type;
    QcCacheRecordUsageCompletion(&ext->Cache, type, TRUE, irp->IoStatus.Status);
    if (!NT_SUCCESS(irp->IoStatus.Status))
        QcCacheRecordUsage(&ext->Cache, type, FALSE);
    else
        UsageStateChanged(ext);
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return STATUS_CONTINUE_COMPLETION;
}

static NTSTATUS UsageOutCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    if (irp->PendingReturned)
        IoMarkIrpPending(irp);
    auto type = IoGetCurrentIrpStackLocation(irp)->Parameters.UsageNotification.Type;
    QcCacheRecordUsageCompletion(&ext->Cache, type, FALSE, irp->IoStatus.Status);
    if (NT_SUCCESS(irp->IoStatus.Status))
    {
        QcCacheRecordUsage(&ext->Cache, type, FALSE);
        UsageStateChanged(ext);
    }
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return STATUS_CONTINUE_COMPLETION;
}

static NTSTATUS ForwardUsage(QC_EXTENSION* ext, PIRP irp, BOOLEAN inPath)
{
    IoCopyCurrentIrpStackLocationToNext(irp);
    IoSetCompletionRoutine(irp, inPath ? UsageInCompletion : UsageOutCompletion, ext, TRUE, TRUE, TRUE);
    return IoCallDriver(ext->Lower, irp);
}

static NTSTATUS QueryPnpStateCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    if (irp->PendingReturned)
        IoMarkIrpPending(irp);
    if (NT_SUCCESS(irp->IoStatus.Status) && QcCachePagingPathCount(&ext->Cache) > 0)
        irp->IoStatus.Information |= PNP_DEVICE_NOT_DISABLEABLE;
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return STATUS_CONTINUE_COMPLETION;
}

static NTSTATUS ForwardQueryPnpState(QC_EXTENSION* ext, PIRP irp)
{
    IoCopyCurrentIrpStackLocationToNext(irp);
    IoSetCompletionRoutine(irp, QueryPnpStateCompletion, ext, TRUE, TRUE, TRUE);
    return IoCallDriver(ext->Lower, irp);
}
#endif

static NTSTATUS Forward(QC_EXTENSION* ext, PIRP irp)
{
    IoCopyCurrentIrpStackLocationToNext(irp);
    IoSetCompletionRoutine(irp, QcCompletion, ext, TRUE, TRUE, TRUE);
#if QCACHE_CACHE_DRIVER
    QcCacheRecordLowerAttempt(&ext->Cache, IoGetCurrentIrpStackLocation(irp)->MajorFunction, irp);
#endif
    return IoCallDriver(ext->Lower, irp);
}
// See observation.h: with write ordering on, volsnap's prepare-for-snapshot takes the request worker's route,
// which hands it to an offload thread to wait for the groups before it (plan 223).
static bool QueuesSnapshotPreparation(QC_EXTENSION* ext, PIO_STACK_LOCATION stack)
{
#if QCACHE_CACHE_DRIVER
    return stack->Parameters.DeviceIoControl.IoControlCode == QcVolsnapPrepareForSnapshot &&
           ReadNoFence(&ext->Cache.FlushOrderMode) != 0;
#else
    UNREFERENCED_PARAMETER(ext);
    UNREFERENCED_PARAMETER(stack);
    return false;
#endif
}

#if QCACHE_CACHE_DRIVER
// Keeps the last non-data requests, overwriting the oldest, so the removal event shows what
// reached the volume before it disappeared (#21: a virtual-disk detach sends no query-remove).
// A device control records its code; any other request 0xFF00MMmm (major, minor).
static void RecordRecent(QC_EXTENSION* ext, PIO_STACK_LOCATION stack)
{
    const auto major = stack->MajorFunction;
    if (major == IRP_MJ_READ || major == IRP_MJ_WRITE)
        return;
    const ULONG value = major == IRP_MJ_DEVICE_CONTROL || major == IRP_MJ_INTERNAL_DEVICE_CONTROL
                            ? stack->Parameters.DeviceIoControl.IoControlCode
                            : (0xFF000000UL | (static_cast<ULONG>(major) << 8) | stack->MinorFunction);
    const auto slot = static_cast<ULONG>(InterlockedIncrement(&ext->RecentCount) - 1);
    ext->RecentRequests[slot % RecentKept] = value;
}
// Records a cached volume's removal in the System log (qcachemsg.mc): %2 is the volume device
// (\Device\HarddiskVolumeN, the bottom of this stack) and %3 the pending Fast-mode bytes. Dump
// data: the pending bytes (two ULONGs, low first), then the recent requests, oldest first.
// Pending bytes are a snapshot of possible volatile loss, not a claim that this many bytes were
// lost on the physical disk. PASSIVE_LEVEL (surprise removal). Out of line, so its name buffers stay out of
// QcDispatch's frame (see DiagnosticsReply).
static __declspec(noinline) void LogRemoval(PDEVICE_OBJECT device, ULONGLONG pending)
{
    WCHAR volume[80] = L"(unknown)";
    if (auto bottom = IoGetDeviceAttachmentBaseRef(device))
    {
        UCHAR nameBuffer[sizeof(OBJECT_NAME_INFORMATION) + 80 * sizeof(WCHAR)];
        auto name = reinterpret_cast<POBJECT_NAME_INFORMATION>(nameBuffer);
        ULONG returned = 0;
        if (NT_SUCCESS(ObQueryNameString(bottom, name, sizeof(nameBuffer), &returned)) && name->Name.Length)
            (void)RtlStringCchCopyNW(volume, RTL_NUMBER_OF(volume), name->Name.Buffer, name->Name.Length / sizeof(WCHAR));
        ObDereferenceObject(bottom);
    }
    WCHAR bytes[24];
    if (!NT_SUCCESS(RtlStringCchPrintfW(bytes, RTL_NUMBER_OF(bytes), L"%I64u", pending)))
        return;
    size_t volumeChars = 0, byteChars = 0;
    if (!NT_SUCCESS(RtlStringCchLengthW(volume, RTL_NUMBER_OF(volume), &volumeChars)) ||
        !NT_SUCCESS(RtlStringCchLengthW(bytes, RTL_NUMBER_OF(bytes), &byteChars)))
        return;
    const auto ext = static_cast<QC_EXTENSION*>(device->DeviceExtension);
    constexpr ULONG Slot = sizeof(ULONG);
    const auto recorded = static_cast<ULONG>(InterlockedCompareExchange(&ext->RecentCount, 0, 0));
    ULONG recent = recorded < RecentKept ? recorded : RecentKept;
    const ULONG volumeBytes = static_cast<ULONG>((volumeChars + 1) * sizeof(WCHAR));
    const ULONG fixed = FIELD_OFFSET(IO_ERROR_LOG_PACKET, DumpData) + 2 * Slot + volumeBytes +
                        static_cast<ULONG>((byteChars + 1) * sizeof(WCHAR));
    if (fixed > ERROR_LOG_MAXIMUM_SIZE)
        return;
    while (recent && fixed + recent * Slot > ERROR_LOG_MAXIMUM_SIZE)
        --recent; // Keep the newest requests that fit.
    const ULONG dumpBytes = (2 + recent) * Slot;
    const ULONG stringOffset = FIELD_OFFSET(IO_ERROR_LOG_PACKET, DumpData) + dumpBytes;
    const ULONG size = fixed + recent * Slot;
    auto entry = static_cast<PIO_ERROR_LOG_PACKET>(IoAllocateErrorLogEntry(device, static_cast<UCHAR>(size)));
    if (!entry)
        return;
    RtlZeroMemory(entry, size);
    entry->ErrorCode = pending ? QC_LOG_REMOVED_WITH_PENDING_WRITES : QC_LOG_REMOVED;
    entry->FinalStatus = STATUS_DEVICE_NOT_CONNECTED;
    entry->DumpDataSize = static_cast<USHORT>(dumpBytes);
    entry->DumpData[0] = static_cast<ULONG>(pending);
    entry->DumpData[1] = static_cast<ULONG>(pending >> 32);
    for (ULONG i = 0; i < recent; ++i)
        entry->DumpData[2 + i] = ext->RecentRequests[(recorded - recent + i) % RecentKept];
    entry->NumberOfStrings = 2;
    entry->StringOffset = static_cast<USHORT>(stringOffset);
    auto strings = reinterpret_cast<PUCHAR>(entry) + stringOffset;
    RtlCopyMemory(strings, volume, volumeBytes);
    RtlCopyMemory(strings + volumeBytes, bytes, (byteChars + 1) * sizeof(WCHAR));
    IoWriteErrorLogEntry(entry);
}
#endif

#if QCACHE_SERIALIZED_IO
static NTSTATUS DirectCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    if (irp->PendingReturned)
        IoMarkIrpPending(irp);
#if QCACHE_CACHE_DRIVER
    if (IoGetCurrentIrpStackLocation(irp)->MajorFunction == IRP_MJ_READ)
        QcCacheForegroundReadDone(&ext->Cache);
#endif
    KIRQL irql;
    KeAcquireSpinLock(&ext->QueueLock, &irql);
    if (--ext->DirectCount == 0)
        KeSetEvent(&ext->DirectIdle, IO_NO_INCREMENT, FALSE);
    KeReleaseSpinLock(&ext->QueueLock, irql);
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return STATUS_CONTINUE_COMPLETION;
}
#endif

#if QCACHE_SERIALIZED_IO
// Worker foundation: original requests only, NO early acknowledgements or cached data.
// CSQ owns cancellation while queued; the lower driver owns it after dequeue/forward.
static constexpr ULONG_PTR UsageReservationMarker = 2;

#if QCACHE_CACHE_DRIVER
static bool HasUsageReservation(PIRP irp)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    return QcTrackedUsageNotification(stack) && stack->Parameters.UsageNotification.InPath &&
           irp->Tail.Overlay.DriverContext[2] == reinterpret_cast<PVOID>(UsageReservationMarker);
}
// Stabilization R3: function and filter drivers above the bus driver must not fail a device set-power request; each
// sends it down. A routed volume's goes to the request worker, which drains the cache first (Process).
static bool DeviceSetPower(PIO_STACK_LOCATION stack)
{
    return stack->MajorFunction == IRP_MJ_POWER && stack->MinorFunction == IRP_MN_SET_POWER &&
           stack->Parameters.Power.Type == DevicePowerState;
}
#endif

static QC_EXTENSION* QueueOwner(PIO_CSQ csq)
{
    return CONTAINING_RECORD(csq, QC_EXTENSION, Csq);
}
static NTSTATUS QueueInsert(PIO_CSQ csq, PIRP irp, PVOID reinsert)
{
    auto ext = QueueOwner(csq);
    if (ext->Closing)
        return STATUS_DELETE_PENDING;
    ext->Routing = TRUE;
    if (reinsert)
    {
        // Back to its arrival position (DriverContext[0] keeps the sequence), not the head:
        // head reinsertion let newer reads overtake older ones for as long as reads kept
        // arriving (issue #14: single reads waited up to 59 s of a 60 s test). It crosses
        // nothing it had not already passed, so ordering against older writes is unchanged.
        const auto sequence = reinterpret_cast<ULONGLONG>(irp->Tail.Overlay.DriverContext[0]);
        auto next = QcReadReinsertPosition(&ext->Pending, [](PLIST_ENTRY node) { return node->Flink; },
            [sequence](PLIST_ENTRY node) {
                return reinterpret_cast<ULONGLONG>(CONTAINING_RECORD(node, IRP, Tail.Overlay.ListEntry)->Tail.Overlay.DriverContext[0]) < sequence;
            });
        InsertTailList(next, &irp->Tail.Overlay.ListEntry); // Inserts before next.
        ext->ReadSelection.Reset(ext->Pending.Flink);
    }
    else
    {
        auto stack = IoGetCurrentIrpStackLocation(irp);
#if QCACHE_CACHE_DRIVER
        if (QcTrackedUsageNotification(stack) && stack->Parameters.UsageNotification.InPath)
        {
            // QcDispatch reserved this before routing selection. The marker lets
            // cancellation undo a notification the worker never sees.
            irp->Tail.Overlay.DriverContext[2] = reinterpret_cast<PVOID>(UsageReservationMarker);
        }
        else
#endif
            irp->Tail.Overlay.DriverContext[2] = nullptr; // Last unsuccessful read-bypass epoch.
        irp->Tail.Overlay.DriverContext[0] = reinterpret_cast<PVOID>(++ext->NextSequence);
        irp->Tail.Overlay.DriverContext[1] = reinterpret_cast<PVOID>(KeQueryPerformanceCounter(nullptr).QuadPart);
        InsertTailList(&ext->Pending, &irp->Tail.Overlay.ListEntry);
        ext->ReadSelection.Appended(&ext->Pending, &irp->Tail.Overlay.ListEntry);
        KeSetEvent(&ext->WorkAvailable, IO_NO_INCREMENT, FALSE);
    }
    ++ext->QueueDepth;
    return STATUS_SUCCESS;
}
static void QueueRemove(PIO_CSQ csq, PIRP irp)
{
    auto ext = QueueOwner(csq);
    --ext->QueueDepth;
    auto now = static_cast<ULONGLONG>(KeQueryPerformanceCounter(nullptr).QuadPart);
    auto elapsed = now - reinterpret_cast<ULONGLONG>(irp->Tail.Overlay.DriverContext[1]);
    ext->QueueWaitTicks += elapsed;
    ext->MaxQueueWaitTicks = max(ext->MaxQueueWaitTicks, elapsed);
    irp->Tail.Overlay.DriverContext[1] = reinterpret_cast<PVOID>(now);
    ext->ReadSelection.Removing(&irp->Tail.Overlay.ListEntry, irp->Tail.Overlay.ListEntry.Flink);
    RemoveEntryList(&irp->Tail.Overlay.ListEntry);
    // Cancellation can remove a fence/dependency without a new insertion.
    KeSetEvent(&ext->WorkAvailable, IO_NO_INCREMENT, FALSE);
}
struct READ_SELECTION
{
    PIRP BlockedRequest;
    ULONGLONG AfterSequence;
    bool More;
    bool AllowApplicationFlush;
};
#if QCACHE_CACHE_DRIVER
static void Increment(ULONGLONG* value)
{
    InterlockedIncrement64(reinterpret_cast<volatile LONG64*>(value));
}
#endif
static void RecordSelection(QC_PERFORMANCE* performance, PIRP request, ULONG scanned)
{
    auto stack = IoGetCurrentIrpStackLocation(request);
    performance->LastSelectionMajor = stack->MajorFunction;
    performance->LastSelectionCode =
        stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL
            ? stack->Parameters.DeviceIoControl.IoControlCode
            : 0;
    performance->LastSelectionSequence = reinterpret_cast<ULONGLONG>(request->Tail.Overlay.DriverContext[0]);
    performance->LastSelectionScanned = scanned;
    if (stack->MajorFunction == IRP_MJ_READ || stack->MajorFunction == IRP_MJ_WRITE)
    {
        performance->LastSelectionOffset = stack->Parameters.Read.ByteOffset.QuadPart;
        performance->LastSelectionLength = stack->Parameters.Read.Length;
    }
    else
    {
        performance->LastSelectionOffset = performance->LastSelectionLength = 0;
        if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL)
        {
            performance->LastSelectionLength = stack->Parameters.DeviceIoControl.InputBufferLength;
            // This IOCTL carries TRIM and other dataset actions. Record the
            // buffered action rather than guessing which request fenced reads.
            if (performance->LastSelectionCode == IOCTL_STORAGE_MANAGE_DATA_SET_ATTRIBUTES &&
                request->AssociatedIrp.SystemBuffer &&
                performance->LastSelectionLength >= sizeof(DEVICE_MANAGE_DATA_SET_ATTRIBUTES))
                performance->LastSelectionOffset =
                    static_cast<PDEVICE_MANAGE_DATA_SET_ATTRIBUTES>(request->AssociatedIrp.SystemBuffer)->Action;
        }
    }
}
static bool Overlaps(PIRP read, PIRP write)
{
    auto r = IoGetCurrentIrpStackLocation(read);
    auto w = IoGetCurrentIrpStackLocation(write);
    auto a = r->Parameters.Read.ByteOffset.QuadPart;
    auto b = w->Parameters.Write.ByteOffset.QuadPart;
    if (a < 0 || b < 0)
        return true;
    return a <= b ? static_cast<ULONGLONG>(b - a) < r->Parameters.Read.Length
                  : static_cast<ULONGLONG>(a - b) < w->Parameters.Write.Length;
}
// Adapter keeps WDM classification/diagnostics separate from cursor ownership.
struct ReadQueueView
{
    QC_EXTENSION* Ext;
    READ_SELECTION* Selection;
    ULONG Scanned;
    static PIRP Request(PLIST_ENTRY node)
    {
        return CONTAINING_RECORD(node, IRP, Tail.Overlay.ListEntry);
    }
    PLIST_ENTRY Next(PLIST_ENTRY node)
    {
        return node->Flink;
    }
    void Count(ULONGLONG* value)
    {
#if QCACHE_CACHE_DRIVER
        if (Ext->Cache.Timing)
            Increment(value);
#else
        UNREFERENCED_PARAMETER(value);
#endif
    }
    bool Fence(PLIST_ENTRY node)
    {
        auto request = Request(node);
        auto stack = IoGetCurrentIrpStackLocation(request);
        ++Scanned;
#if QCACHE_CACHE_DRIVER
        if (Ext->Cache.Timing)
            RecordSelection(&Ext->Cache.Performance, request, Scanned);
#endif
        if (stack->MajorFunction == IRP_MJ_READ || stack->MajorFunction == IRP_MJ_WRITE || QcObservationRequest(stack))
            return false;
        // Do not dequeue/acknowledge the flush. A Fast application flush does not
        // alter cached bytes; independent reads may cross it, but validation must
        // still visit every older write on BOTH sides of it. Other fences remain.
        if (stack->MajorFunction == IRP_MJ_FLUSH_BUFFERS && Selection->AllowApplicationFlush)
            return false;
#if QCACHE_CACHE_DRIVER
        Count(&Ext->Cache.Performance.SelectionRejectFence);
#endif
        return true;
    }
    bool Eligible(PLIST_ENTRY node)
    {
        auto request = Request(node);
        auto stack = IoGetCurrentIrpStackLocation(request);
        if (stack->MajorFunction != IRP_MJ_READ)
        {
#if QCACHE_CACHE_DRIVER
            Count(&Ext->Cache.Performance.SelectionRejectNotRead);
#endif
            return false;
        }
        if (reinterpret_cast<ULONGLONG>(request->Tail.Overlay.DriverContext[2]) == Ext->ReadServiceEpoch)
            return false;
        if (stack->Parameters.Read.Length > 1024 * 1024)
        {
#if QCACHE_CACHE_DRIVER
            Count(&Ext->Cache.Performance.SelectionRejectMaxSize);
#endif
            return false;
        }
        if (Selection->BlockedRequest && Overlaps(request, Selection->BlockedRequest))
        {
#if QCACHE_CACHE_DRIVER
            Count(&Ext->Cache.Performance.SelectionRejectActiveOverlap);
#endif
            return false;
        }
        return true;
    }
    bool Conflict(PLIST_ENTRY candidate, PLIST_ENTRY older)
    {
        auto request = Request(older);
        if (IoGetCurrentIrpStackLocation(request)->MajorFunction != IRP_MJ_WRITE ||
            !Overlaps(Request(candidate), request))
            return false;
#if QCACHE_CACHE_DRIVER
        Count(&Ext->Cache.Performance.SelectionRejectOlderWriteOverlap);
#endif
        return true;
    }
};
static PIRP QueuePeek(PIO_CSQ csq, PIRP irp, PVOID context)
{
    auto ext = QueueOwner(csq);
    auto head = &ext->Pending;
    auto next = irp ? irp->Tail.Overlay.ListEntry.Flink : head->Flink;
    if (!context)
        return next == head ? nullptr : CONTAINING_RECORD(next, IRP, Tail.Overlay.ListEntry);
    auto selection = static_cast<READ_SELECTION*>(context);
    ReadQueueView view{ext, selection, 0};
    auto found = ext->ReadSelection.Step(head, view, 64, selection->More);
#if QCACHE_CACHE_DRIVER
    if (selection->More && ext->Cache.Timing)
        Increment(&ext->Cache.Performance.SelectionScanLimit);
#endif
    return found ? ReadQueueView::Request(found) : nullptr;
}
static void QueueAcquire(PIO_CSQ csq, PKIRQL irql)
{
    KeAcquireSpinLock(&QueueOwner(csq)->QueueLock, irql);
}
static void QueueRelease(PIO_CSQ csq, KIRQL irql)
{
    KeReleaseSpinLock(&QueueOwner(csq)->QueueLock, irql);
}
static void QueueCancel(PIO_CSQ csq, PIRP irp)
{
#if QCACHE_CACHE_DRIVER
    auto ext = QueueOwner(csq);
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (QcTrackedUsageNotification(stack))
        QcCacheRecordUsageCompletion(&ext->Cache, stack->Parameters.UsageNotification.Type,
            stack->Parameters.UsageNotification.InPath, STATUS_CANCELLED);
    if (HasUsageReservation(irp))
    {
        QcCacheRecordUsage(&ext->Cache,
            IoGetCurrentIrpStackLocation(irp)->Parameters.UsageNotification.Type, FALSE);
        irp->Tail.Overlay.DriverContext[2] = nullptr;
    }
#endif
    IoReleaseRemoveLock(&QueueOwner(csq)->RemoveLock, irp);
    Complete(irp, STATUS_CANCELLED);
}
#if QCACHE_CACHE_DRIVER
static bool ServiceCachedReads(PVOID context, PIRP blockedRequest)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    QC_STATE state;
    QcCacheSnapshot(&ext->Cache, &state);
    const bool allowFlush = QcReadMayPassApplicationFlush(state.Flags);
    KIRQL irql;
    KeAcquireSpinLock(&ext->QueueLock, &irql);
    if (ext->ReadSelectionAllowsFlush != allowFlush)
    {
        ext->ReadSelection.Reset(ext->Pending.Flink);
        ext->ReadSelectionAllowsFlush = allowFlush;
    }
    const bool diagnostics = ext->Cache.Timing != 0;
    if (diagnostics)
    {
        Increment(&ext->Cache.Performance.ServiceReadCalls);
        ext->Cache.Performance.LastAfterSequence = 0;
        if (blockedRequest)
        {
            auto stack = IoGetCurrentIrpStackLocation(blockedRequest);
            ext->Cache.Performance.LastBlockedMajor = stack->MajorFunction;
            ext->Cache.Performance.LastBlockedOffset = stack->Parameters.Write.ByteOffset.QuadPart;
            ext->Cache.Performance.LastBlockedLength = stack->Parameters.Write.Length;
        }
        else
            ext->Cache.Performance.LastBlockedMajor = ext->Cache.Performance.LastBlockedOffset =
                ext->Cache.Performance.LastBlockedLength = 0;
    }
    KeClearEvent(&ext->WorkAvailable);
    const bool closing = ext->Closing != FALSE;
    KeReleaseSpinLock(&ext->QueueLock, irql);
    if (closing)
        return false;
    // Policy mutations are executed by this same foreground worker, never during
    // this callback. Queued policy changes remain fences. SnapshotLock is released
    // before QueueLock; no cache mutex acquisition inside a CSQ callback.
    READ_SELECTION selection{blockedRequest, 0, false, allowFlush};
    bool completed = false;
    ULONG used = 0;
    for (ULONG n = 0; n < 8; ++n)
    {
        auto read = IoCsqRemoveNextIrp(&ext->Csq, &selection);
        if (!read)
        {
            if (diagnostics)
                Increment(&ext->Cache.Performance.ServiceReadNoCandidate);
            break;
        }
        ++used;
        if (diagnostics)
            Increment(&ext->Cache.Performance.ServiceReadAttempts);
        selection.AfterSequence = reinterpret_cast<ULONGLONG>(read->Tail.Overlay.DriverContext[0]);
        if (diagnostics)
            InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&ext->Cache.Performance.LastAfterSequence),
                                  selection.AfterSequence);
        NTSTATUS status;
        const auto deviceBytes = InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0);
        if (QcCacheOffloadPagingRead(&ext->Cache, read, deviceBytes))
        {
            // An offloaded-read thread owns and completes this read; this
            // lane does not wait for its lower I/O. Do not touch it again.
            if (diagnostics)
                Increment(&ext->Cache.Performance.ServiceReadCompletions);
            completed = true;
            continue;
        }
        // Offload refused (full hit, active range, blocked request or full table):
        // a hit completes here; otherwise the bounded synchronous lane remains.
        if (QcCacheTryReadHit(&ext->Cache, read, deviceBytes, &status) ||
            QcCacheTryPagingReadProgress(&ext->Cache, read, deviceBytes, &status))
        {
            auto bytes = NT_SUCCESS(status) ? read->IoStatus.Information : 0;
            IoReleaseRemoveLock(&ext->RemoveLock, read);
            Complete(read, status, bytes);
            if (diagnostics)
                Increment(&ext->Cache.Performance.ServiceReadCompletions);
            completed = true;
        }
        else if (QcCacheOffloadPagingRead(&ext->Cache, read, deviceBytes, true))
        {
            // An ordinary miss (QcCopyOffloadMisses): an offloaded-read thread reads and
            // keeps it, so this lane neither waits for the disk nor requeues it.
            if (diagnostics)
                Increment(&ext->Cache.Performance.ServiceReadCompletions);
            completed = true;
        }
        else
        {
            if (diagnostics)
                Increment(&ext->Cache.Performance.ServiceReadMisses);
            // The sole foreground owner is still blocked. Ordinary misses cannot
            // populate a missing block; retry after normal admission advances.
            // DriverContext[3] belongs to CSQ and must never be used here.
            read->Tail.Overlay.DriverContext[2] = reinterpret_cast<PVOID>(ext->ReadServiceEpoch);
            // A miss that could not be offloaded must not block this lane on the lower
            // device. QueueInsert puts it back at its arrival position, so it crosses
            // nothing and keeps its turn. No lower read is issued here; the normal
            // worker later executes this independent miss.
            // CSQ may cancel/free it inline; never touch it after successful insert.
            status = IoCsqInsertIrpEx(&ext->Csq, read, nullptr, reinterpret_cast<PVOID>(1));
            if (!NT_SUCCESS(status))
            {
                IoReleaseRemoveLock(&ext->RemoveLock, read);
                Complete(read, status);
            }
        }
    }
    if (diagnostics && used == 8)
        Increment(&ext->Cache.Performance.ServiceReadBudgetExhausted);
    // A chunk may finish without selecting an IRP. Let the owner recheck its
    // completion/capacity, then continue scanning without a 100 ms sleep. A
    // stable fence, exhausted queue or known miss returns false (no busy retry).
    return completed || selection.More;
}
// Paging-thread callback for an offloaded original read. Its remove-lock
// reference was taken in QcDispatch and is released exactly once here.
// A forwarded control completes in the lower device; only the remove lock remains ours.
static void ReleaseForwardedRequest(PVOID context, PIRP irp)
{
    IoReleaseRemoveLock(&static_cast<QC_EXTENSION*>(context)->RemoveLock, irp);
}
static void CompleteOffloadedRead(PVOID context, PIRP irp, NTSTATUS status)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    auto bytes = NT_SUCCESS(status) ? irp->IoStatus.Information : 0;
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    Complete(irp, status, bytes);
}
#endif
static __declspec(noinline) void EnsureDeviceGeometry(QC_EXTENSION* ext); // Out of line: see DiagnosticsReply.
static void RefreshDeviceLength(QC_EXTENSION* ext);
static bool BeyondKnownEnd(QC_EXTENSION* ext, PIRP irp);
static void RequestWorker(PVOID context)
{
    auto ext = static_cast<QC_EXTENSION*>(context);
    bool spin = false;
    for (;;)
    {
        auto irp = IoCsqRemoveNextIrp(&ext->Csq, nullptr);
        if (irp)
        {
            KIRQL activeIrql;
            KeAcquireSpinLock(&ext->QueueLock, &activeIrql);
            ext->ActiveMajor = IoGetCurrentIrpStackLocation(irp)->MajorFunction;
            if (++ext->ReadServiceEpoch == 0)
                ++ext->ReadServiceEpoch;
            ext->ReadSelection.Reset(ext->Pending.Flink);
            ext->ActiveSince = KeQueryPerformanceCounter(nullptr).QuadPart;
            KeReleaseSpinLock(&ext->QueueLock, activeIrql);
            // A control request closes direct admission under QueueLock. Complete
            // older direct I/O before any queued request changes cache state.
            KeWaitForSingleObject(&ext->DirectIdle, Executive, KernelMode, FALSE, nullptr);
            EnsureDeviceGeometry(ext);
            if (BeyondKnownEnd(ext, irp))
                RefreshDeviceLength(ext);
#if QCACHE_CACHE_DRIVER
            bool transferred;
            auto status = QcCacheProcess(&ext->Cache, irp, InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0),
                                         &transferred);
            if (transferred)
            {
                // An offloaded-read thread or the lower device (a forwarded control)
                // completes it and releases its remove lock.
                KeAcquireSpinLock(&ext->QueueLock, &activeIrql);
                ext->ActiveSince = 0;
                KeReleaseSpinLock(&ext->QueueLock, activeIrql);
                spin = true;
                continue;
            }
            auto stack = IoGetCurrentIrpStackLocation(irp);
            if (NT_SUCCESS(status) && QcTrackedUsageNotification(stack))
                UsageStateChanged(ext);
            auto bytes = NT_SUCCESS(status) ? irp->IoStatus.Information : 0;
#else
            KEVENT completed;
            KeInitializeEvent(&completed, NotificationEvent, FALSE);
            IoCopyCurrentIrpStackLocationToNext(irp);
            IoSetCompletionRoutine(irp, QcStartCompletion, &completed, TRUE, TRUE, TRUE);
            auto status = IoCallDriver(ext->Lower, irp);
            if (status == STATUS_PENDING)
                KeWaitForSingleObject(&completed, Executive, KernelMode, FALSE, nullptr);
            // Completion retained this IRP. Preserve lower status and exact byte count.
            status = irp->IoStatus.Status;
            auto bytes = irp->IoStatus.Information;
#endif
            KeAcquireSpinLock(&ext->QueueLock, &activeIrql);
            ext->ActiveSince = 0;
            KeReleaseSpinLock(&ext->QueueLock, activeIrql);
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            Complete(irp, status, bytes);
            spin = true;
            continue;
        }
        if (spin)
        {
            // Just finished a request: poll briefly before paying for a sleep and
            // wake-up (QcWorkerSpinMicroseconds). Unlocked reads; the locked idle
            // check below remains authoritative.
            spin = false;
            LARGE_INTEGER frequency;
            const auto start = KeQueryPerformanceCounter(&frequency).QuadPart;
            const auto limit = frequency.QuadPart * QcWorkerSpinMicroseconds / 1000000;
            bool arrived = false;
            while (!(arrived = ReadNoFence64(reinterpret_cast<volatile LONG64*>(&ext->QueueDepth)) != 0) &&
                   !*static_cast<volatile BOOLEAN*>(&ext->Closing) && KeQueryPerformanceCounter(nullptr).QuadPart - start < limit)
                for (ULONG i = 0; i < 64; ++i)
                    YieldProcessor();
            if (arrived)
                continue;
        }
        // Clear/check under insertion's lock: no lost wakeup if a request races idle.
        KIRQL irql;
        KeAcquireSpinLock(&ext->QueueLock, &irql);
        const bool empty = IsListEmpty(&ext->Pending) != FALSE;
        const bool stop = ext->Closing && empty;
        if (empty)
        {
#if QCACHE_CACHE_DRIVER
            // Direct power requests must not overtake cache work, even after Disable.
            if (!ext->PendingControls &&
#if QCACHE_LAB_CONTROLS
                !ReadNoFence(&ext->Cache.ForceDirectPaging) &&
#endif
                QcCacheCanBypass(&ext->Cache))
                ext->Routing = FALSE;
#else
            ext->Routing = FALSE;
#endif
        }
        if (empty)
            KeClearEvent(&ext->WorkAvailable);
        KeReleaseSpinLock(&ext->QueueLock, irql);
        if (stop)
            break;
        if (empty)
            KeWaitForSingleObject(&ext->WorkAvailable, Executive, KernelMode, FALSE, nullptr);
    }
#if QCACHE_CACHE_DRIVER
    // Closing stops new caller-thread requests; one already running still owns the cache.
    KeWaitForSingleObject(&ext->DirectIdle, Executive, KernelMode, FALSE, nullptr);
    QcCacheWaitPagingReads(&ext->Cache);
    QcCacheBarrier(&ext->Cache, TRUE, QcRemoveBarrier);
#endif
    PsTerminateSystemThread(STATUS_SUCCESS);
}
static NTSTATUS QueueRequest(QC_EXTENSION* ext, PIRP irp)
{
#if QCACHE_CACHE_DRIVER
    // Save before insertion: cancellation may complete/free the IRP inline.
    auto stack = IoGetCurrentIrpStackLocation(irp);
    const bool control = stack->MajorFunction == IRP_MJ_DEVICE_CONTROL &&
                         (stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_CONTROL_V1 ||
                          stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_OPTIONS_V1 ||
                          stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_SPECIAL_RANGES_V1);
    const bool usageNotification = QcTrackedUsageNotification(stack);
    const auto usageType = usageNotification ? stack->Parameters.UsageNotification.Type : DeviceUsageTypePaging;
    const BOOLEAN usageInPath = usageNotification ? stack->Parameters.UsageNotification.InPath : FALSE;
    const bool usageReservation = HasUsageReservation(irp);
#endif
    // The CSQ/worker can complete the original IRP before insertion returns.
    // Keep the extension alive for the admission-accounting epilogue.
    UCHAR submissionTag = 0;
    auto admission = IoAcquireRemoveLock(&ext->RemoveLock, &submissionTag);
    if (!NT_SUCCESS(admission))
    {
#if QCACHE_CACHE_DRIVER
        if (usageNotification)
            QcCacheRecordUsageCompletion(&ext->Cache, usageType, usageInPath, admission);
        if (usageReservation)
        {
            QcCacheRecordUsage(&ext->Cache, usageType, FALSE);
            irp->Tail.Overlay.DriverContext[2] = nullptr;
        }
        if (control)
        {
            KIRQL irql;
            KeAcquireSpinLock(&ext->QueueLock, &irql);
            --ext->PendingControls;
            KeSetEvent(&ext->WorkAvailable, IO_NO_INCREMENT, FALSE);
            KeReleaseSpinLock(&ext->QueueLock, irql);
        }
        // R3: removal has begun, but a device set-power request is still sent down rather than failed. Its own
        // remove lock (QcDispatch) keeps the lower device attached until QcCompletion releases it.
        if (DeviceSetPower(stack))
            return Forward(ext, irp);
#endif
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, admission);
    }
    IoMarkIrpPending(irp);
    auto status = IoCsqInsertIrpEx(&ext->Csq, irp, nullptr, nullptr);
#if QCACHE_CACHE_DRIVER
    if (control)
    {
        KIRQL irql;
        KeAcquireSpinLock(&ext->QueueLock, &irql);
        --ext->PendingControls;
        // Also wake on cancellation/rejection, when QueueInsert may not run.
        KeSetEvent(&ext->WorkAvailable, IO_NO_INCREMENT, FALSE);
        KeReleaseSpinLock(&ext->QueueLock, irql);
    }
#endif
    if (!NT_SUCCESS(status))
    {
#if QCACHE_CACHE_DRIVER
        if (usageNotification)
            QcCacheRecordUsageCompletion(&ext->Cache, usageType, usageInPath, status);
        if (usageReservation)
            QcCacheRecordUsage(&ext->Cache, usageType, FALSE);
        // R3: QueueInsert refused it because removal has begun (Closing); the queue never owned it. A device set-power
        // request is sent down instead of failed, already marked pending; QcCompletion releases its remove lock.
        if (DeviceSetPower(stack))
            Forward(ext, irp);
        else
#endif
        {
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            Complete(irp, status);
        }
    }
    IoReleaseRemoveLock(&ext->RemoveLock, &submissionTag);
    // Pending was marked even if insertion rejected or cancellation completed inline.
    return STATUS_PENDING;
}
#endif

#if QCACHE_SERIALIZED_IO
// Queries the lower device's length and sector size once, on first need, from a
// PASSIVE_LEVEL thread (a management request's caller or the request worker).
// Sending these queries from the IRP_MN_START_DEVICE handler of the boot volume
// (below: snapshots, BitLocker, the volume manager) reset the machine during boot.
// Reads the lower device's current length (PASSIVE_LEVEL only). A volume can be
// extended or shrunk while the filter is loaded.
static void QueryDeviceLength(QC_EXTENSION* ext)
{
    GET_LENGTH_INFORMATION length = {};
    ULONG_PTR returned = 0;
    if (NT_SUCCESS(QcSendControl(ext->Lower, IOCTL_DISK_GET_LENGTH_INFO, nullptr, 0, &length, sizeof(length), &returned)) &&
        returned >= sizeof(length) && length.Length.QuadPart > 0)
        InterlockedExchange64(&ext->Size.QuadPart, length.Length.QuadPart);
}

// A caller that finds a query in progress waits for it to end, successful or not,
// and does not repeat it; a later caller retries a failed query. GeometryState and
// GeometryReady change together under QueueLock (cleared when a query starts, set
// when it ends), so the event is never signalled while a query is in progress and
// every set ends one. A waiter that saw a query in progress returns when it ends,
// or, if delayed until a later query had started, when that one ends. A pulse
// (set, then clear on failure) could leave a delayed waiter blocked indefinitely.
static __declspec(noinline) void EnsureDeviceGeometry(QC_EXTENSION* ext)
{
#if QCACHE_LAB_CONTROLS
    if (DiagnosticMode & 8) return;
#endif
    if (ext->GeometryState == 2 || KeGetCurrentIrql() != PASSIVE_LEVEL)
        return;
    KIRQL irql;
    KeAcquireSpinLock(&ext->QueueLock, &irql);
    const LONG state = ext->GeometryState;
    if (state == 0)
    {
        ext->GeometryState = 1;
        KeClearEvent(&ext->GeometryReady);
    }
    KeReleaseSpinLock(&ext->QueueLock, irql);
    if (state == 2)
        return;
    if (state == 1)
    {
        KeWaitForSingleObject(&ext->GeometryReady, Executive, KernelMode, FALSE, nullptr);
        return;
    }
    QueryDeviceLength(ext);
#if QCACHE_CACHE_DRIVER
    DISK_GEOMETRY geometry = {};
    ULONG_PTR returned = 0;
    if (NT_SUCCESS(QcSendControl(ext->Lower, IOCTL_DISK_GET_DRIVE_GEOMETRY, nullptr, 0, &geometry, sizeof(geometry), &returned)) &&
        returned >= sizeof(geometry))
        ext->Cache.SectorBytes = geometry.BytesPerSector;
    // Only the one-time geometry/control preparation probes identity. Harmless
    // state polling and the RAM-first write admission path never query backing.
    STORAGE_PROPERTY_QUERY identityQuery{};
    identityQuery.PropertyId = StorageDeviceProperty; identityQuery.QueryType = PropertyStandardQuery;
    UCHAR descriptor[1024]{};
    if (NT_SUCCESS(QcSendControl(ext->Lower, IOCTL_STORAGE_QUERY_PROPERTY, &identityQuery, sizeof(identityQuery),
            descriptor, sizeof(descriptor), &returned)) && returned >= sizeof(STORAGE_DEVICE_DESCRIPTOR))
    {
        auto storage = reinterpret_cast<PSTORAGE_DEVICE_DESCRIPTOR>(descriptor);
        const auto offset = storage->SerialNumberOffset;
        if (offset && offset <= sizeof(descriptor) - 35 && returned >= offset + 35 && descriptor[offset + 34] == 0 &&
            QcBudgetParseRamSerial(reinterpret_cast<char*>(descriptor + offset), 34, &ext->RamResource))
        {
            ext->RamSerial = TRUE;
            ext->Cache.OwnedRamDevice = QcBudgetIsReserved(ext->RamResource);
        }
    }
#endif
    // Ready only after the length, sector size and identity above are stored.
    // Retry on a later request if the length could not be read.
    const bool ready = InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0) > 0;
    KeAcquireSpinLock(&ext->QueueLock, &irql);
    InterlockedExchange(&ext->GeometryState, ready ? 2 : 0);
    KeSetEvent(&ext->GeometryReady, IO_NO_INCREMENT, FALSE);
    KeReleaseSpinLock(&ext->QueueLock, irql);
}

// After the first query, re-reads the length: a management request reports the
// current volume size, and a read or write beyond the known end (the file system
// extending the volume) is judged against the new length rather than refused.
static void RefreshDeviceLength(QC_EXTENSION* ext)
{
#if QCACHE_LAB_CONTROLS
    if (DiagnosticMode & 8) return;
#endif
    if (ext->GeometryState != 2 || KeGetCurrentIrql() != PASSIVE_LEVEL)
        return;
    QueryDeviceLength(ext);
}

static bool BeyondKnownEnd(QC_EXTENSION* ext, PIRP irp)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack->MajorFunction != IRP_MJ_READ && stack->MajorFunction != IRP_MJ_WRITE)
        return false;
    const auto size = InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0);
    const auto offset = stack->Parameters.Read.ByteOffset.QuadPart;
    return offset >= 0 && (offset > size || stack->Parameters.Read.Length > static_cast<ULONGLONG>(size - offset));
}
#endif

#if QCACHE_CACHE_DRIVER
// Bind (PASSIVE_LEVEL) and/or report Direct access for this volume. Out of line: see DiagnosticsReply.
static __declspec(noinline) NTSTATUS RamDirectControl(QC_EXTENSION* ext, PIRP irp, ULONG code)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack->Parameters.DeviceIoControl.OutputBufferLength < sizeof(QC_RAM_DIRECT_STATE))
        return STATUS_BUFFER_TOO_SMALL;
    if (code == IOCTL_QCACHE_RAM_DIRECT_BIND_V1)
    {
        QC_RAM_DIRECT_BIND bind = {};
        if (stack->Parameters.DeviceIoControl.InputBufferLength != sizeof(bind))
            return STATUS_INVALID_PARAMETER;
        RtlCopyMemory(&bind, irp->AssociatedIrp.SystemBuffer, sizeof(bind));
        if (bind.Size != sizeof(bind) || bind.Version != 1 || bind.Reserved || (bind.Flags & ~QcRamDirectBindReadsOnly))
            return STATUS_INVALID_PARAMETER;
        if (KeGetCurrentIrql() != PASSIVE_LEVEL)
            return STATUS_INVALID_DEVICE_STATE;
        // EnsureDeviceGeometry ran for this management request (dispatch, above).
        QC_STATE cache;
        QcCacheSnapshot(&ext->Cache, &cache);
        if (!ext->RamSerial || !ext->Cache.OwnedRamDevice)
            QcRamDirectRefuse(&ext->RamDirect, QcRamDirectNotRamDisk);
        else if (cache.Flags & 1)
            QcRamDirectRefuse(&ext->RamDirect, QcRamDirectCacheActive);
        else
            QcRamDirectBind(&ext->RamDirect, ext->Lower, ext->RamResource,
                static_cast<ULONGLONG>(InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0)), bind.Flags);
    }
    QcRamDirectState(&ext->RamDirect, static_cast<QC_RAM_DIRECT_STATE*>(irp->AssociatedIrp.SystemBuffer));
    return STATUS_SUCCESS;
}
// The management replies the filter completes itself (DiagnosticsReply to DeviceDataReply, RamDirectControl) are
// kept out of QcDispatch on purpose: the compiler gives each local of QcDispatch's inlined branches its own space in
// QcDispatch's single frame, and that frame is on the stack for every request the filter passes down, also while a
// volume stack nested below it (a VHDX on a cached volume) runs. Inlined, the reply structures put QcDispatch's frame
// at 3,248 bytes per pass on 0.4.947.1 (Driver Verifier stack overflow in the volumes suite, two passes on one stack);
// QC_DIAGNOSTICS alone is 1,768 bytes. Each completes the request exactly as the inline branch did.
// IOCTL_QCACHE_DIAGNOSTICS_V1.
static __declspec(noinline) NTSTATUS DiagnosticsReply(QC_EXTENSION* ext, PIRP irp, ULONG outputLength)
{
    if (outputLength < QcDiagnosticsV1Size)
    {
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, STATUS_BUFFER_TOO_SMALL);
    }
    QC_DIAGNOSTICS diagnostics;
    QcCacheDiagnostics(&ext->Cache, &diagnostics);
    auto returned = outputLength >= sizeof(diagnostics) ? sizeof(diagnostics) :
        outputLength >= QcDiagnosticsV36Size ? QcDiagnosticsV36Size :
        outputLength >= QcDiagnosticsV35Size ? QcDiagnosticsV35Size :
        outputLength >= QcDiagnosticsV34Size ? QcDiagnosticsV34Size :
        outputLength >= QcDiagnosticsV33Size ? QcDiagnosticsV33Size :
        outputLength >= QcDiagnosticsV32Size ? QcDiagnosticsV32Size :
        outputLength >= QcDiagnosticsV31Size ? QcDiagnosticsV31Size :
        outputLength >= QcDiagnosticsV30Size ? QcDiagnosticsV30Size :
        outputLength >= QcDiagnosticsV29Size ? QcDiagnosticsV29Size :
        outputLength >= QcDiagnosticsV28Size ? QcDiagnosticsV28Size :
        outputLength >= QcDiagnosticsV27Size ? QcDiagnosticsV27Size :
        outputLength >= QcDiagnosticsV26Size ? QcDiagnosticsV26Size :
        outputLength >= QcDiagnosticsV25Size ? QcDiagnosticsV25Size :
        outputLength >= QcDiagnosticsV24Size ? QcDiagnosticsV24Size :
        outputLength >= QcDiagnosticsV23Size ? QcDiagnosticsV23Size :
        outputLength >= QcDiagnosticsV22Size ? QcDiagnosticsV22Size :
        outputLength >= QcDiagnosticsV21Size ? QcDiagnosticsV21Size :
        outputLength >= QcDiagnosticsV20Size ? QcDiagnosticsV20Size :
        outputLength >= QcDiagnosticsV19Size ? QcDiagnosticsV19Size :
        outputLength >= QcDiagnosticsV18Size ? QcDiagnosticsV18Size :
        outputLength >= QcDiagnosticsV17Size ? QcDiagnosticsV17Size :
        outputLength >= QcDiagnosticsV16Size ? QcDiagnosticsV16Size :
        outputLength >= QcDiagnosticsV15Size ? QcDiagnosticsV15Size :
        outputLength >= QcDiagnosticsV14Size ? QcDiagnosticsV14Size :
        outputLength >= QcDiagnosticsV13Size ? QcDiagnosticsV13Size :
        outputLength >= QcDiagnosticsV12Size ? QcDiagnosticsV12Size :
        outputLength >= QcDiagnosticsV11Size ? QcDiagnosticsV11Size :
        outputLength >= QcDiagnosticsV10Size ? QcDiagnosticsV10Size :
        outputLength >= QcDiagnosticsV9Size ? QcDiagnosticsV9Size :
        outputLength >= QcDiagnosticsV8Size ? QcDiagnosticsV8Size :
        outputLength >= QcDiagnosticsV7Size ? QcDiagnosticsV7Size :
        outputLength >= QcDiagnosticsV6Size ? QcDiagnosticsV6Size :
        outputLength >= QcDiagnosticsV5Size ? QcDiagnosticsV5Size :
        outputLength >= QcDiagnosticsV4Size ? QcDiagnosticsV4Size :
        outputLength >= QcDiagnosticsV3Size ? QcDiagnosticsV3Size :
        outputLength >= QcDiagnosticsV2Size ? QcDiagnosticsV2Size : QcDiagnosticsV1Size;
    diagnostics.Version = returned == QcDiagnosticsV1Size ? 1 : returned == QcDiagnosticsV2Size ? 2 :
        returned == QcDiagnosticsV3Size ? 3 : returned == QcDiagnosticsV4Size ? 4 :
        returned == QcDiagnosticsV5Size ? 5 : returned == QcDiagnosticsV6Size ? 6 :
        returned == QcDiagnosticsV7Size ? 7 : returned == QcDiagnosticsV8Size ? 8 : returned == QcDiagnosticsV9Size ? 9 :
        returned == QcDiagnosticsV10Size ? 10 : returned == QcDiagnosticsV11Size ? 11 :
        returned == QcDiagnosticsV12Size ? 12 : returned == QcDiagnosticsV13Size ? 13 :
        returned == QcDiagnosticsV14Size ? 14 : returned == QcDiagnosticsV15Size ? 15 :
        returned == QcDiagnosticsV16Size ? 16 : returned == QcDiagnosticsV17Size ? 17 :
        returned == QcDiagnosticsV18Size ? 18 : returned == QcDiagnosticsV19Size ? 19 :
        returned == QcDiagnosticsV20Size ? 20 : returned == QcDiagnosticsV21Size ? 21 :
        returned == QcDiagnosticsV22Size ? 22 : returned == QcDiagnosticsV23Size ? 23 :
        returned == QcDiagnosticsV24Size ? 24 : returned == QcDiagnosticsV25Size ? 25 :
        returned == QcDiagnosticsV26Size ? 26 : returned == QcDiagnosticsV27Size ? 27 :
        returned == QcDiagnosticsV28Size ? 28 : returned == QcDiagnosticsV29Size ? 29 :
        returned == QcDiagnosticsV30Size ? 30 : returned == QcDiagnosticsV31Size ? 31 :
        returned == QcDiagnosticsV32Size ? 32 : returned == QcDiagnosticsV33Size ? 33 :
        returned == QcDiagnosticsV34Size ? 34 : returned == QcDiagnosticsV35Size ? 35 :
        returned == QcDiagnosticsV36Size ? 36 : 37;
    diagnostics.Size = static_cast<ULONG>(returned);
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &diagnostics, returned);
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return Complete(irp, STATUS_SUCCESS, returned);
}
// IOCTL_QCACHE_STATE_V3.
static __declspec(noinline) NTSTATUS StateV3Reply(QC_EXTENSION* ext, PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->Parameters.DeviceIoControl.OutputBufferLength < sizeof(QC_STATE_V3))
    {
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, STATUS_BUFFER_TOO_SMALL);
    }
    KIRQL irql;
    KeAcquireSpinLock(&ext->QueueLock, &irql);
    QC_STATE_V3 state;
    QcCacheSnapshotV3(&ext->Cache, &state);
    if (ext->Routing && !ext->Closing)
        state.Base.Base.Flags |= 512;
    KeReleaseSpinLock(&ext->QueueLock, irql);
    state.Base.Base.DeviceBytes = InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0);
    if (ext->Cache.Gone)
        state.Base.Base.Flags |= 16;
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &state, sizeof(state));
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return Complete(irp, STATUS_SUCCESS, sizeof(state));
}
// IOCTL_QCACHE_STATE_V2.
static __declspec(noinline) NTSTATUS StateV2Reply(QC_EXTENSION* ext, PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->Parameters.DeviceIoControl.OutputBufferLength < sizeof(QC_STATE_V2))
    {
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, STATUS_BUFFER_TOO_SMALL);
    }
    QC_STATE_V2 state;
    QcCacheSnapshotV2(&ext->Cache, &state);
    state.Base.DeviceBytes = InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0);
    if (ext->Cache.Gone)
        state.Base.Flags |= 16;
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &state, sizeof(state));
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return Complete(irp, STATUS_SUCCESS, sizeof(state));
}
// IOCTL_QCACHE_PERFORMANCE_V1.
static __declspec(noinline) NTSTATUS PerformanceReply(QC_EXTENSION* ext, PIRP irp, PIO_STACK_LOCATION stack)
{
    auto outputLength = stack->Parameters.DeviceIoControl.OutputBufferLength;
    if (outputLength < QcPerformanceV1Size)
    {
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, STATUS_BUFFER_TOO_SMALL);
    }
    QC_PERFORMANCE performance;
    QcCachePerformance(&ext->Cache, &performance);
#if QCACHE_SERIALIZED_IO
    KIRQL irql;
    KeAcquireSpinLock(&ext->QueueLock, &irql);
    auto now = static_cast<ULONGLONG>(KeQueryPerformanceCounter(nullptr).QuadPart);
    performance.QueueDepth = ext->QueueDepth;
    performance.QueuedRequests = ext->NextSequence;
    performance.QueueWaitTicks = ext->QueueWaitTicks;
    performance.MaxQueueWaitTicks = ext->MaxQueueWaitTicks;
    performance.ActiveMajor = ext->ActiveSince ? ext->ActiveMajor : 0;
    performance.ActiveAgeTicks = ext->ActiveSince ? now - ext->ActiveSince : 0;
    if (!ext->ActiveSince)
        performance.Phase = QcIdlePhase;
    else if (!performance.Phase)
        performance.Phase = QcRequestPhase;
    if (!IsListEmpty(&ext->Pending))
    {
        auto first = CONTAINING_RECORD(ext->Pending.Flink, IRP, Tail.Overlay.ListEntry);
        performance.OldestQueuedTicks = now - reinterpret_cast<ULONGLONG>(first->Tail.Overlay.DriverContext[1]);
    }
    KeReleaseSpinLock(&ext->QueueLock, irql);
#endif
    auto bytes = outputLength < QcPerformanceV2Size ? QcPerformanceV1Size
                 : outputLength < QcPerformanceV3Size ? QcPerformanceV2Size
                 : outputLength < QcPerformanceV4Size ? QcPerformanceV3Size
                 : outputLength < sizeof(performance) ? QcPerformanceV4Size
                                                     : sizeof(performance);
    if (bytes == QcPerformanceV1Size)
    {
        performance.Version = 1;
        performance.Size = QcPerformanceV1Size;
    }
    else if (bytes == QcPerformanceV2Size)
    {
        performance.Version = 2;
        performance.Size = QcPerformanceV2Size;
    }
    else if (bytes == QcPerformanceV3Size)
    {
        performance.Version = 3;
        performance.Size = QcPerformanceV3Size;
    }
    else if (bytes == QcPerformanceV4Size)
    {
        performance.Version = 4;
        performance.Size = QcPerformanceV4Size;
    }
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &performance, bytes);
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return Complete(irp, STATUS_SUCCESS, bytes);
}
// IOCTL_QCACHE_STATE_V1.
static __declspec(noinline) NTSTATUS StateV1Reply(QC_EXTENSION* ext, PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->Parameters.DeviceIoControl.OutputBufferLength < sizeof(QC_STATE))
    {
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, STATUS_BUFFER_TOO_SMALL);
    }
    QC_STATE state;
    QcCacheSnapshot(&ext->Cache, &state);
    state.DeviceBytes = InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0);
    if (ext->Cache.Gone)
        state.Flags |= 16;
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &state, sizeof(state));
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return Complete(irp, STATUS_SUCCESS, sizeof(state));
}
#endif
// IOCTL_QCACHE_GET_DEVICE_DATA (every variant, like its branch in QcDispatch).
static __declspec(noinline) NTSTATUS DeviceDataReply(QC_EXTENSION* ext, PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->Parameters.DeviceIoControl.OutputBufferLength < sizeof(DEVICE_STATISTICS))
    {
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, STATUS_BUFFER_TOO_SMALL);
    }
    DEVICE_STATISTICS stats = {};
    stats.Version = sizeof(stats);
    stats.Size.QuadPart = InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0);
    stats.ReadBytes = InterlockedCompareExchange64(&ext->ReadBytes, 0, 0);
    stats.WrittenBytes = InterlockedCompareExchange64(&ext->WrittenBytes, 0, 0);
#if QCACHE_CACHE_DRIVER
    QC_STATE state;
    QcCacheSnapshot(&ext->Cache, &state);
    stats.IsCached = (state.Flags & 1) != 0;
    stats.LastErrorCode = state.LastError;
    stats.WriteQueueItems = state.OccupiedSlots;
    stats.WriteQueueSize = state.DirtyBytes;
    stats.WriteQueueSizeTop = state.PeakDirtyBytes;
    stats.MaxQueueSize = state.PayloadCapacity;
    stats.LowMemQueued = state.ThrottleWaits;
    stats.PagingPathCount = QcCachePagingPathCount(&ext->Cache);
#endif
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &stats, sizeof(stats));
    IoReleaseRemoveLock(&ext->RemoveLock, irp);
    return Complete(irp, STATUS_SUCCESS, sizeof(stats));
}

// PASSIVE_LEVEL, for QueueCache's own controls only.
static bool FromAdministrator(PIRP irp)
{
    if (irp->RequestorMode == KernelMode)
        return true;
    const auto process = IoGetRequestorProcess(irp);
    if (!process)
        return false;
    const auto token = PsReferencePrimaryToken(process);
    const bool administrator = SeTokenIsAdmin(token) != FALSE;
    PsDereferencePrimaryToken(token);
    return administrator;
}
NTSTATUS QcDispatch(PDEVICE_OBJECT device, PIRP irp)
{
    if (QcBudgetOwnsDevice(device)) return QcBudgetDispatch(device, irp);
    auto ext = static_cast<QC_EXTENSION*>(device->DeviceExtension);
    auto status = IoAcquireRemoveLock(&ext->RemoveLock, irp);
    if (!NT_SUCCESS(status))
        return Complete(irp, status);
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (stack->MajorFunction == IRP_MJ_POWER && stack->MinorFunction == IRP_MN_SET_POWER && stack->Parameters.Power.Type == SystemPowerState)
        QcBudgetObserveSystemPower(stack->Parameters.Power.State.SystemState, stack->Parameters.Power.SystemPowerStateContext);
#if QCACHE_CACHE_DRIVER
    RecordRecent(ext, stack);
#endif
#if QCACHE_LAB_CONTROLS
    if (DiagnosticMode & 1)
    {
        IoSkipCurrentIrpStackLocation(irp);
        if (stack->MajorFunction == IRP_MJ_PNP && stack->MinorFunction == IRP_MN_REMOVE_DEVICE)
        {
            IoReleaseRemoveLockAndWait(&ext->RemoveLock, irp);
            auto lower = ext->Lower;
            status = IoCallDriver(lower, irp);
            IoDetachDevice(lower);
            IoDeleteDevice(device);
            return status;
        }
        status = IoCallDriver(ext->Lower, irp);
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return status;
    }
#endif
#if QCACHE_CACHE_DRIVER
    // Record paging traffic before routing selection, including disabled pass-through.
    const bool pagingFile =
#if QCACHE_LAB_CONTROLS
        !(DiagnosticMode & 4) &&
#endif
        (QcCacheRecordPagingIo(&ext->Cache, irp)
#if QCACHE_LAB_CONTROLS
         || QcCacheLabPageFileWrite(&ext->Cache, irp)
#endif
        );
#endif
    if (stack->MajorFunction == IRP_MJ_PNP)
    {
        if (stack->MinorFunction == IRP_MN_REMOVE_DEVICE)
        {
#if QCACHE_CACHE_DRIVER
            // Final removal also occurs without a successful query or a prior
            // surprise notification. Do not wait for unavailable storage to
            // drain before publishing the admission cutoff.
            QcCacheDisconnect(&ext->Cache, nullptr);
#endif
#if QCACHE_SERIALIZED_IO
            KIRQL irql;
            KeAcquireSpinLock(&ext->QueueLock, &irql);
            ext->Closing = TRUE;
            KeSetEvent(&ext->WorkAvailable, IO_NO_INCREMENT, FALSE);
            KeReleaseSpinLock(&ext->QueueLock, irql);
#endif
            // Close admission and wait before allowing the lower stack to disappear.
            IoReleaseRemoveLockAndWait(&ext->RemoveLock, irp);
#if QCACHE_CACHE_DRIVER
            QcRamDirectEnd(&ext->RamDirect, QcRamDirectRemoved);
#endif
#if QCACHE_SERIALIZED_IO
            ZwWaitForSingleObject(ext->Worker, FALSE, nullptr);
            ZwClose(ext->Worker);
#endif
#if QCACHE_CACHE_DRIVER
            if (ext->Cache.ShutdownRegistered) // R9: attached without it if its registration failed.
                IoUnregisterShutdownNotification(device);
            QcCacheDestroy(&ext->Cache);
#endif
            auto lower = ext->Lower;
            IoSkipCurrentIrpStackLocation(irp);
            status = IoCallDriver(lower, irp);
            IoDetachDevice(lower);
            IoDeleteDevice(device);
            return status;
        }
#if QCACHE_CACHE_DRIVER
        if (stack->MinorFunction == IRP_MN_SURPRISE_REMOVAL)
        {
            QC_STATE removalSnapshot;
            // The cache IOCTL disappears with the volume. Keep a one-shot event in the
            // Windows System log for post-removal diagnosis, only for a volume that had a
            // cache or pending writes: every removed volume has a filter instance.
            if (QcCacheDisconnect(&ext->Cache, &removalSnapshot) && (removalSnapshot.BudgetBytes || removalSnapshot.DirtyBytes))
                LogRemoval(device, removalSnapshot.DirtyBytes);
            // A notification cannot be vetoed and must reach the lower stack
            // promptly, independently of the request worker's lower-I/O wait.
            irp->IoStatus.Status = STATUS_SUCCESS;
            return Forward(ext, irp);
        }
        if (ext->Cache.Gone)
            return Forward(ext, irp); // Still handle PnP, including cancel/cleanup sequencing.
        if (stack->MinorFunction == IRP_MN_QUERY_STOP_DEVICE || stack->MinorFunction == IRP_MN_QUERY_REMOVE_DEVICE)
        {
            KIRQL irql;
            KeAcquireSpinLock(&ext->QueueLock, &irql);
            const bool specialFilePath = QcCachePagingPathCount(&ext->Cache) > 0;
            const bool routed = ext->Routing;
            KeReleaseSpinLock(&ext->QueueLock, irql);
            if (specialFilePath)
            {
                IoReleaseRemoveLock(&ext->RemoveLock, irp);
                return Complete(irp, STATUS_UNSUCCESSFUL);
            }
            return routed ? QueueRequest(ext, irp) : Forward(ext, irp);
        }
        if (stack->MinorFunction == IRP_MN_CANCEL_REMOVE_DEVICE)
            return QueueRequest(ext, irp); // Restore the state saved by QUERY_REMOVE, even if routing went idle.
        if (stack->MinorFunction == IRP_MN_QUERY_PNP_DEVICE_STATE)
            return ForwardQueryPnpState(ext, irp);
#endif
        if (QcTrackedUsageNotification(stack))
        {
            QcCacheRecordUsageRequest(&ext->Cache, stack->Parameters.UsageNotification.Type,
                stack->Parameters.UsageNotification.InPath,
                reinterpret_cast<ULONGLONG>(PsGetCurrentProcessId()));
            KIRQL irql;
            KeAcquireSpinLock(&ext->QueueLock, &irql);
            if (stack->Parameters.UsageNotification.InPath && !QcMayRegisterUsage(ext->Cache.FlushOrderMode))
            {
                // A later registration must not turn an experimentally ordered
                // data volume into an unqualified paging/hibernation/dump path.
                // No count is reserved and no lower request has been issued.
                KeReleaseSpinLock(&ext->QueueLock, irql);
                QcCacheRecordUsageCompletion(&ext->Cache, stack->Parameters.UsageNotification.Type,
                    TRUE, STATUS_NOT_SUPPORTED);
                IoReleaseRemoveLock(&ext->RemoveLock, irp);
                return Complete(irp, STATUS_NOT_SUPPORTED);
            }
            if (stack->Parameters.UsageNotification.InPath)
                // Mode selection and Enable hold this same lock, so either the
                // experimental selection or this reservation is refused.
                QcCacheRecordUsage(&ext->Cache, stack->Parameters.UsageNotification.Type, TRUE);
            const bool routed = ext->Routing != FALSE;
            if (routed && stack->Parameters.UsageNotification.InPath)
                irp->Tail.Overlay.DriverContext[2] = reinterpret_cast<PVOID>(UsageReservationMarker);
            KeReleaseSpinLock(&ext->QueueLock, irql);
            return routed ? QueueRequest(ext, irp)
                          : ForwardUsage(ext, irp, stack->Parameters.UsageNotification.InPath);
        }
        if (stack->MinorFunction == IRP_MN_START_DEVICE)
        {
            KEVENT event;
            KeInitializeEvent(&event, NotificationEvent, FALSE);
            IoCopyCurrentIrpStackLocationToNext(irp);
            IoSetCompletionRoutine(irp, QcStartCompletion, &event, TRUE, TRUE, TRUE);
            status = IoCallDriver(ext->Lower, irp);
            if (status == STATUS_PENDING)
                KeWaitForSingleObject(&event, Executive, KernelMode, FALSE, nullptr);
            status = irp->IoStatus.Status;
            // Length and sector size are queried later (EnsureDeviceGeometry): the same
            // queries sent to the boot volume from this start handler reset the machine.
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            return Complete(irp, status, irp->IoStatus.Information);
        }
    }
#if QCACHE_CACHE_DRIVER
    if (ext->Cache.Gone)
    {
        if (stack->MajorFunction == IRP_MJ_POWER || stack->MajorFunction == IRP_MJ_CLEANUP ||
            stack->MajorFunction == IRP_MJ_CLOSE)
            return Forward(ext, irp);
        // Reject before observation, paging-file and inactive direct bypasses.
        // None may admit a new data/control operation after the cutoff.
        IoReleaseRemoveLock(&ext->RemoveLock, irp);
        return Complete(irp, STATUS_DEVICE_NOT_CONNECTED);
    }
    // Before any control is acted on or forwarded: Direct access steps aside first.
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL)
        QcRamDirectObserveControl(&ext->RamDirect, stack->Parameters.DeviceIoControl.IoControlCode);
#endif
    if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL)
    {
        auto code = stack->Parameters.DeviceIoControl.IoControlCode;
        // Changing a cache takes an administrator, also on a volume that Windows lets every signed-in user write to
        // (a USB disk): one cache may hold most of the PC's memory. Queries stay open to all.
        if (DEVICE_TYPE_FROM_CTL_CODE(code) == DEVICE_TYPE_FROM_CTL_CODE(IOCTL_QCACHE_GET_DEVICE_DATA) &&
            ((code >> 14) & 3) != FILE_ANY_ACCESS && !FromAdministrator(irp))
        {
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            return Complete(irp, STATUS_ACCESS_DENIED);
        }
#if QCACHE_SERIALIZED_IO
        // QueueCache management requests report and validate the device length.
        if (DEVICE_TYPE_FROM_CTL_CODE(code) == DEVICE_TYPE_FROM_CTL_CODE(IOCTL_QCACHE_GET_DEVICE_DATA))
        {
            const bool known = ext->GeometryState == 2;
            EnsureDeviceGeometry(ext);
            if (known)
                RefreshDeviceLength(ext);
        }
#endif
#if QCACHE_CACHE_DRIVER
        if (code == IOCTL_QCACHE_RAM_DIRECT_STATE_V1 || code == IOCTL_QCACHE_RAM_DIRECT_BIND_V1)
        {
            status = RamDirectControl(ext, irp, code);
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            return Complete(irp, status, NT_SUCCESS(status) ? sizeof(QC_RAM_DIRECT_STATE) : 0);
        }
        if (code == IOCTL_QCACHE_STATE_V3)
            return StateV3Reply(ext, irp, stack);
        if (code == IOCTL_QCACHE_STATE_V2)
            return StateV2Reply(ext, irp, stack);
        if (code == IOCTL_QCACHE_DIAGNOSTICS_V1)
            return DiagnosticsReply(ext, irp, stack->Parameters.DeviceIoControl.OutputBufferLength);
        if (code == IOCTL_QCACHE_LAYOUT_MAP_V1)
        {
            const auto outputLength = stack->Parameters.DeviceIoControl.OutputBufferLength;
            if (outputLength < sizeof(QC_LAYOUT_MAP))
            {
                IoReleaseRemoveLock(&ext->RemoveLock, irp);
                return Complete(irp, STATUS_BUFFER_TOO_SMALL);
            }
            auto header = static_cast<QC_LAYOUT_MAP*>(irp->AssociatedIrp.SystemBuffer);
            QcCacheLayoutMap(&ext->Cache, header, reinterpret_cast<QC_LAYOUT_CHUNK*>(header + 1),
                             static_cast<ULONG>((outputLength - sizeof(QC_LAYOUT_MAP)) / sizeof(QC_LAYOUT_CHUNK)));
            const auto returned = header->Size;
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            return Complete(irp, STATUS_SUCCESS, returned);
        }
        if (code == IOCTL_QCACHE_PERFORMANCE_V1)
            return PerformanceReply(ext, irp, stack);
        if (code == IOCTL_QCACHE_STATE_V1)
            return StateV1Reply(ext, irp, stack);
#endif
        if (code == IOCTL_QCACHE_GET_DEVICE_DATA)
            return DeviceDataReply(ext, irp, stack);
        if (code == IOCTL_QCACHE_ON || code == IOCTL_QCACHE_OFF || code == IOCTL_QCACHE_FLUSH)
        {
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            return Complete(irp, STATUS_NOT_SUPPORTED);
        }
    }
    if (stack->MajorFunction == IRP_MJ_READ)
        InterlockedAdd64(&ext->ReadBytes, stack->Parameters.Read.Length);
    if (stack->MajorFunction == IRP_MJ_WRITE)
        InterlockedAdd64(&ext->WrittenBytes, stack->Parameters.Write.Length);
#if QCACHE_SERIALIZED_IO
    if (QcObservationRequest(stack))
    {
        KIRQL irql;
        KeAcquireSpinLock(&ext->QueueLock, &irql);
        const bool closing = ext->Closing != FALSE;
        KeReleaseSpinLock(&ext->QueueLock, irql);
        if (closing)
        {
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            return Complete(irp, STATUS_DELETE_PENDING);
        }
        // Preserve caller context, real lower response and normal cancellation.
        // RemoveLock spans completion/removal. No DirectCount: an observation
        // must not hold up subsequent cache admission behind DirectIdle.
        return Forward(ext, irp);
    }
    if ((stack->MajorFunction == IRP_MJ_DEVICE_CONTROL || stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL) &&
        QcSnapshotControlWithoutDrain(stack->Parameters.DeviceIoControl.IoControlCode) && !QueuesSnapshotPreparation(ext, stack))
        return Forward(ext, irp); // See observation.h: shadow-copy controls after flush-and-hold.
#if QCACHE_CACHE_DRIVER
    // Page-ins must never wait behind the worker: lower drivers can fault pages
    // while it waits for I/O. Unordered page-file writes also forward here.
    // Ordered writes use the safe-range protocol below. No DirectCount for the
    // forwarded requests, like observations.
    // Ordered page-file writes need the safe-range fence/learning path. Page-ins
    // still bypass the worker so lower drivers can fault pages while it waits.
    // An unordered page-file write first drops older cached data for its own sectors (QcCachePreparePageFileWrite).
    if (pagingFile && (stack->MajorFunction != IRP_MJ_WRITE ||
                       (ReadNoFence(&ext->Cache.FlushOrderMode) == 0 &&
                        QcCachePreparePageFileWrite(&ext->Cache, stack->Parameters.Write.ByteOffset.QuadPart,
                                                    stack->Parameters.Write.Length))))
    {
        InterlockedIncrement64(&ext->Cache.PagingFileBypasses);
        return Forward(ext, irp);
    }
#endif
#if QCACHE_CACHE_DRIVER
    // Direct access: a read or write on a bound RAM-disk volume is copied here, in the
    // caller's thread. Declined requests continue on the standard path below.
    if ((stack->MajorFunction == IRP_MJ_READ || stack->MajorFunction == IRP_MJ_WRITE) && ReadNoFence(&ext->RamDirect.Access))
    {
        const auto direct = QcRamDirectTransfer(&ext->RamDirect, irp);
        if (direct == QcRamDirectResult::Pending)
            return STATUS_PENDING; // Not touched again here: it may already be complete.
        if (direct == QcRamDirectResult::Served)
        {
            IoReleaseRemoveLock(&ext->RemoveLock, irp);
            IoCompleteRequest(irp, IO_NO_INCREMENT);
            return STATUS_SUCCESS;
        }
    }
#endif
    // Inactive devices have true pass-through semantics, including METHOD_NEITHER
    // requests which must retain the original caller context. A control request
    // atomically switches subsequent traffic to the ordered worker.
    if (stack->MajorFunction != IRP_MJ_PNP)
    {
#if QCACHE_CACHE_DRIVER
        // The caller path waits for the cache mutex and copies on this thread:
        // PASSIVE_LEVEL, a locked buffer and enough stack for the cache code
        // (including a 1 KiB pin scratch in QcCacheTryCallerPath).
        const bool callerCandidate =
            (stack->MajorFunction == IRP_MJ_READ || stack->MajorFunction == IRP_MJ_WRITE) &&
            ext->Cache.CallerPath && !(irp->Flags & IRP_PAGING_IO) && irp->MdlAddress &&
            KeGetCurrentIrql() == PASSIVE_LEVEL && IoGetRemainingStackSize() >= 10240;
#endif
        KIRQL irql;
        KeAcquireSpinLock(&ext->QueueLock, &irql);
#if QCACHE_CACHE_DRIVER
        const bool control = stack->MajorFunction == IRP_MJ_DEVICE_CONTROL &&
                             (stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_CONTROL_V1 ||
                              stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_OPTIONS_V1 ||
                          stack->Parameters.DeviceIoControl.IoControlCode == IOCTL_QCACHE_SPECIAL_RANGES_V1);
#else
        const bool control = FALSE;
#endif
        if (control)
        {
            ext->Routing = TRUE;
            ++ext->PendingControls;
        }
        const bool direct = !ext->Routing && !ext->Closing;
#if QCACHE_CACHE_DRIVER
        // Caller-thread path: only when no request is queued, being processed by the
        // worker or on another caller thread. The worker takes the next request
        // only after DirectIdle, so this request is the sole foreground owner, and
        // every later arrival queues (or waits its turn) behind it.
        bool caller = !direct && !ext->Closing && callerCandidate;
        if (caller)
        {
            InterlockedIncrement64(&ext->Cache.CallerCandidates);
            const auto backoff = static_cast<ULONG>(ReadNoFence(&ext->Cache.CallerBackoff));
            if (ext->WorkerWindow > backoff) ext->WorkerWindow = backoff;
            // Offloaded reads still copying also mean several requests are outstanding
            // (a heuristic, so the unlocked read of PagingQueued is sufficient).
            volatile LONG64* reason = ext->PendingControls ? &ext->Cache.CallerControls :
                !IsListEmpty(&ext->Pending) ? &ext->Cache.CallerQueued :
                ext->ActiveSince ? &ext->Cache.CallerWorkerActive :
                ext->CallerActive ? &ext->Cache.CallerOwnerActive :
                ReadNoFence(reinterpret_cast<volatile LONG*>(&ext->Cache.PagingQueued)) ? &ext->Cache.CallerOffloaded : nullptr;
            if (reason)
            {
                InterlockedIncrement64(reason);
                ext->WorkerWindow = backoff;
                caller = false;
            }
            else if (ext->WorkerWindow)
            {
                --ext->WorkerWindow;
                InterlockedIncrement64(&ext->Cache.CallerBackoffRequests);
                caller = false;
            }
            else if (++ext->CallerStreak >= QcCallerPathProbeInterval)
            {
                ext->CallerStreak = 0;
                InterlockedIncrement64(&ext->Cache.CallerProbes);
                caller = false; // Probe: see QcCallerPathProbeInterval.
            }
        }
        if (caller)
            ext->CallerActive = TRUE;
#else
        const bool caller = false;
#endif
        if ((direct || caller) && ++ext->DirectCount == 1)
            KeClearEvent(&ext->DirectIdle);
        KeReleaseSpinLock(&ext->QueueLock, irql);
#if QCACHE_CACHE_DRIVER
        if (caller)
        {
            NTSTATUS callerStatus;
            const bool served = QcCacheTryCallerPath(&ext->Cache, irp,
                InterlockedCompareExchange64(&ext->Size.QuadPart, 0, 0), &callerStatus);
            KeAcquireSpinLock(&ext->QueueLock, &irql);
            ext->CallerActive = FALSE;
            if (--ext->DirectCount == 0)
                KeSetEvent(&ext->DirectIdle, IO_NO_INCREMENT, FALSE);
            KeReleaseSpinLock(&ext->QueueLock, irql);
            if (served)
            {
                auto bytes = NT_SUCCESS(callerStatus) ? irp->IoStatus.Information : 0;
                IoReleaseRemoveLock(&ext->RemoveLock, irp);
                return Complete(irp, callerStatus, bytes);
            }
            // Declined unchanged: the ordered worker path below handles it.
        }
#endif
        if (direct)
        {
            IoCopyCurrentIrpStackLocationToNext(irp);
            IoSetCompletionRoutine(irp, DirectCompletion, ext, TRUE, TRUE, TRUE);
#if QCACHE_CACHE_DRIVER
            QcCacheRecordLowerAttempt(&ext->Cache, stack->MajorFunction, irp);
            if (stack->MajorFunction == IRP_MJ_READ)
                InterlockedIncrement(&ext->Cache.ForegroundReads); // QcLabReadAware
#endif
            return IoCallDriver(ext->Lower, irp);
        }
    }
#if QCACHE_CACHE_DRIVER
    // Routed: the worker drains before a device power-down, then always sends it down (R3).
    if (stack->MajorFunction == IRP_MJ_SHUTDOWN || DeviceSetPower(stack))
        return QueueRequest(ext, irp);
#endif
    if (stack->MajorFunction == IRP_MJ_READ || stack->MajorFunction == IRP_MJ_WRITE ||
        stack->MajorFunction == IRP_MJ_FLUSH_BUFFERS || stack->MajorFunction == IRP_MJ_DEVICE_CONTROL ||
        stack->MajorFunction == IRP_MJ_INTERNAL_DEVICE_CONTROL)
        return QueueRequest(ext, irp);
#endif
    // Includes real flush/write-through, power, shutdown, TRIM and all unknown IOCTLs.
    // Never synthesize success for a storage operation.
    return Forward(ext, irp);
}

NTSTATUS QcAddDevice(PDRIVER_OBJECT driver, PDEVICE_OBJECT pdo)
{
    // Stabilization R9: a failed AddDevice fails the volume's stack, and for the Windows volume the boot. So this
    // never fails. A volume it cannot attach to safely (no device object, attachment or request worker) starts
    // without the filter once everything created for it is undone; one attached without its shutdown notification
    // passes I/O through and refuses a cache (QC_CACHE::ShutdownRegistered).
    // Idempotent migration: class and old per-device registrations may coexist
    // if setup was interrupted. Never attach this driver twice to the same stack.
    auto existing = IoGetAttachedDeviceReference(pdo);
    while (existing)
    {
        if (existing->DriverObject == driver)
        {
            ObDereferenceObject(existing);
            return STATUS_SUCCESS;
        }
        auto next = IoGetLowerDeviceObject(existing);
        ObDereferenceObject(existing);
        existing = next;
    }
    // R9: class coverage attaches to every volume; only a legacy per-device selection reads this volume's driver key.
    bool selected = false;
    if (!ClassCoverage && LegacySelector)
    {
        WCHAR key[512] = {};
        ULONG required = 0;
        const auto keyStatus = IoGetDeviceProperty(pdo, DevicePropertyDriverKeyName, sizeof(key), key, &required);
        if (NT_SUCCESS(keyStatus) && required >= sizeof(WCHAR) && required <= sizeof(key) &&
            key[required / sizeof(WCHAR) - 1] == 0)
        {
            UNICODE_STRING actual;
            RtlInitUnicodeString(&actual, key);
            selected = RtlEqualUnicodeString(&actual, &AllowedDriverKey, TRUE) != FALSE;
        }
    }
    if (!QcShouldAttach(ClassCoverage != FALSE, LegacySelector != FALSE, selected))
        return STATUS_SUCCESS;
    PDEVICE_OBJECT device = nullptr;
    auto status = IoCreateDevice(
        driver, sizeof(QC_EXTENSION), nullptr, FILE_DEVICE_DISK, FILE_DEVICE_SECURE_OPEN, FALSE, &device);
    if (!NT_SUCCESS(status))
    {
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: not attached to volume PDO %p: no device object (0x%08X)\n", pdo, status);
        return STATUS_SUCCESS;
    }
    auto ext = static_cast<QC_EXTENSION*>(device->DeviceExtension);
    RtlZeroMemory(ext, sizeof(*ext));
#if QCACHE_CACHE_DRIVER
    QcRamDirectInitialize(&ext->RamDirect, &ext->RemoveLock);
#endif
    ext->Self = device;
    ext->Pdo = pdo;
    IoInitializeRemoveLock(&ext->RemoveLock, 'bLCQ', 0, 0);
    status = IoAttachDeviceToDeviceStackSafe(device, pdo, &ext->Lower);
    if (!NT_SUCCESS(status))
    {
        IoDeleteDevice(device);
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: not attached to volume PDO %p: attachment failed (0x%08X)\n", pdo, status);
        return STATUS_SUCCESS;
    }
    // Volume stacks (volume.sys, volsnap) are power-pageable: a filter above a
    // pageable driver must be pageable too, so power IRPs arrive at PASSIVE_LEVEL.
    // Our dispatch handles power at PASSIVE_LEVEL; its code stays nonpageable.
    ULONG mirrorFlags = DO_DIRECT_IO | DO_BUFFERED_IO | DO_POWER_PAGABLE;
#if QCACHE_LAB_CONTROLS
    if (DiagnosticMode & 2) mirrorFlags &= ~DO_POWER_PAGABLE;
#endif
    device->Flags |= ext->Lower->Flags & mirrorFlags;
    device->Characteristics |= ext->Lower->Characteristics;
#if QCACHE_LAB_CONTROLS
    if (DiagnosticMode & 1)
    {
        device->Flags &= ~DO_DEVICE_INITIALIZING;
        return STATUS_SUCCESS;
    }
#endif
#if QCACHE_CACHE_DRIVER
    // Cache state only (stabilization R5): its offloaded-request threads and drainers start when it is configured.
    QcCacheInitialize(&ext->Cache, device, ext->Lower);
    // R9: without it the volume would not get the shutdown request that writes a cache's data to the disk. It stays
    // attached and passes I/O through; Configure refuses a cache (QcCachingUnavailable).
    status =
#if QCACHE_LAB_CONTROLS
        (DiagnosticMode & 32) ? STATUS_INSUFFICIENT_RESOURCES :
#endif
        IoRegisterLastChanceShutdownNotification(device);
    ext->Cache.ShutdownRegistered = NT_SUCCESS(status) ? TRUE : FALSE;
    if (!NT_SUCCESS(status))
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: volume PDO %p attached without a cache: shutdown notification failed (0x%08X)\n", pdo,
                   status);
#endif
#if QCACHE_SERIALIZED_IO
    KeInitializeSpinLock(&ext->QueueLock);
#if QCACHE_CACHE_DRIVER
    ext->Cache.RoutingLock = &ext->QueueLock;
#endif
    KeInitializeEvent(&ext->DirectIdle, NotificationEvent, TRUE);
    KeInitializeEvent(&ext->GeometryReady, NotificationEvent, FALSE);
    InitializeListHead(&ext->Pending);
    ext->ReadSelection.Reset(&ext->Pending);
    KeInitializeEvent(&ext->WorkAvailable, NotificationEvent, FALSE);
#if QCACHE_CACHE_DRIVER
    ext->Cache.ServiceReads = ServiceCachedReads;
    ext->Cache.CompleteRequest = CompleteOffloadedRead;
    ext->Cache.ReleaseRequest = ReleaseForwardedRequest;
    ext->Cache.ServiceContext = ext;
    ext->Cache.RequestAvailable = &ext->WorkAvailable;
#endif
    status = IoCsqInitializeEx(&ext->Csq, QueueInsert, QueueRemove, QueuePeek, QueueAcquire, QueueRelease, QueueCancel);
    if (NT_SUCCESS(status))
    {
        OBJECT_ATTRIBUTES attrs;
        InitializeObjectAttributes(&attrs, nullptr, OBJ_KERNEL_HANDLE, nullptr, nullptr);
        status =
#if QCACHE_LAB_CONTROLS
            (DiagnosticMode & 64) ? STATUS_INSUFFICIENT_RESOURCES :
#endif
            PsCreateSystemThread(&ext->Worker, THREAD_ALL_ACCESS, &attrs, nullptr, nullptr, RequestWorker, ext);
    }
    if (!NT_SUCCESS(status))
    {
        // R9: without its request worker the filter cannot route a request, so the volume starts without it. Nothing
        // has reached this device yet (it is still initializing): undo in reverse order and detach before deleting.
#if QCACHE_CACHE_DRIVER
        if (ext->Cache.ShutdownRegistered)
            IoUnregisterShutdownNotification(device);
        QcCacheDestroy(&ext->Cache);
#endif
        IoDetachDevice(ext->Lower);
        IoDeleteDevice(device);
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: not attached to volume PDO %p: no request worker (0x%08X)\n", pdo, status);
        return STATUS_SUCCESS;
    }
#endif
    device->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}

void QcUnload(PDRIVER_OBJECT driver)
{
    QcBudgetDestroy();
    NT_ASSERT(driver->DeviceObject == nullptr);
    UNREFERENCED_PARAMETER(driver);
}

// Stabilization R9: the attachment policy (QcShouldAttach) and the lab switches (Lab builds only, R12), read once at
// load. Nothing here can fail the load: an unreadable service key, or a missing or malformed legacy selector without
// class coverage, attaches the filter to no volume.
static void ReadServiceSettings(PUNICODE_STRING registryPath)
{
    OBJECT_ATTRIBUTES attrs;
    InitializeObjectAttributes(&attrs, registryPath, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, nullptr, nullptr);
    HANDLE key = nullptr;
    auto status = ZwOpenKey(&key, KEY_QUERY_VALUE, &attrs);
    if (!NT_SUCCESS(status))
    {
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: service key unreadable (0x%08X); attached to no volume\n", status);
        return;
    }
    // An explicit installer DWORD selects class coverage; setup always writes it.
    UNICODE_STRING className = RTL_CONSTANT_STRING(L"ClassCoverage");
    alignas(KEY_VALUE_PARTIAL_INFORMATION)
        UCHAR classBuffer[sizeof(KEY_VALUE_PARTIAL_INFORMATION) + sizeof(ULONG)] = {};
    ULONG classRequired;
    if (NT_SUCCESS(ZwQueryValueKey(
            key, &className, KeyValuePartialInformation, classBuffer, sizeof(classBuffer), &classRequired)))
    {
        auto classValue = reinterpret_cast<KEY_VALUE_PARTIAL_INFORMATION*>(classBuffer);
        ClassCoverage = classValue->Type == REG_DWORD && classValue->DataLength == sizeof(ULONG) &&
                        *reinterpret_cast<ULONG*>(classValue->Data) == 1;
    }
#if QCACHE_LAB_CONTROLS
    UNICODE_STRING diagnosticName = RTL_CONSTANT_STRING(L"DiagnosticMode");
    if (NT_SUCCESS(ZwQueryValueKey(
            key, &diagnosticName, KeyValuePartialInformation, classBuffer, sizeof(classBuffer), &classRequired)))
    {
        auto diagnosticValue = reinterpret_cast<KEY_VALUE_PARTIAL_INFORMATION*>(classBuffer);
        if (diagnosticValue->Type == REG_DWORD && diagnosticValue->DataLength == sizeof(ULONG))
            DiagnosticMode = *reinterpret_cast<ULONG*>(diagnosticValue->Data);
    }
#endif
    if (!ClassCoverage)
    {
        // Legacy per-device selection (lab bring-up, early per-device installs): one volume's exact driver key, a
        // REG_SZ of at least one character, terminated and without an embedded NUL. Class coverage never reads it.
        UNICODE_STRING name = RTL_CONSTANT_STRING(L"LabAllowedDriverKey");
        alignas(KEY_VALUE_PARTIAL_INFORMATION)
            UCHAR buffer[sizeof(KEY_VALUE_PARTIAL_INFORMATION) + sizeof(ExpectedDriverKey)] = {};
        ULONG required;
        status = ZwQueryValueKey(key, &name, KeyValuePartialInformation, buffer, sizeof(buffer), &required);
        auto value = reinterpret_cast<KEY_VALUE_PARTIAL_INFORMATION*>(buffer);
        const ULONG bytes = NT_SUCCESS(status) && value->Type == REG_SZ ? value->DataLength : 0;
        if (bytes >= 2 * sizeof(WCHAR) && bytes <= sizeof(ExpectedDriverKey) && bytes % sizeof(WCHAR) == 0)
        {
            RtlCopyMemory(ExpectedDriverKey, value->Data, bytes);
            // Terminated before RtlInitUnicodeString scans it.
            if (ExpectedDriverKey[bytes / sizeof(WCHAR) - 1] == 0)
            {
                RtlInitUnicodeString(&AllowedDriverKey, ExpectedDriverKey);
                LegacySelector = AllowedDriverKey.Length + sizeof(WCHAR) == bytes ? TRUE : FALSE;
            }
        }
        if (!LegacySelector)
            DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                       "QueueCache: ClassCoverage is not 1 and LabAllowedDriverKey is missing or malformed (0x%08X); "
                       "attached to no volume\n",
                       status);
    }
    ZwClose(key);
}

extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    // Stabilization R9: this Volume-class upper filter is in every volume's stack, the Windows volume's too, and a
    // failed load fails each of those stacks. So nothing here fails it: attachment needs no particular service value
    // (ReadServiceSettings), and the budget's control device is optional.
    ReadServiceSettings(registryPath);
    for (ULONG i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; ++i)
        driver->MajorFunction[i] = QcDispatch;
    driver->DriverExtension->AddDevice = QcAddDevice;
    driver->DriverUnload = QcUnload;
#if QCACHE_CACHE_DRIVER
    QcRamDirectInitialize();
#endif
    // The shared memory budget is set up in any case; only its control device can fail. Without it no RAM disk can
    // reserve memory, register Direct access or read the startup session (each request is refused), while volume
    // caches keep the same budget and limit.
#if QCACHE_LAB_CONTROLS
    const auto budget = QcBudgetInitialize(driver, (DiagnosticMode & 16) != 0);
#else
    const auto budget = QcBudgetInitialize(driver, false);
#endif
    if (!NT_SUCCESS(budget))
        DbgPrintEx(DPFLTR_IHVDRIVER_ID, DPFLTR_ERROR_LEVEL,
                   "QueueCache: budget control device not created (0x%08X); RAM disks are unavailable\n", budget);
    return STATUS_SUCCESS;
}
