// QueueCache Lab power device (stabilization R3/R3a). Lab builds only; never part of a Distribution package.
//
// A root-enumerated 1 MiB RAM device. `qcache developer verify --suite device-power` creates it, installs this driver
// with the QueueCache filter as its upper filter, runs its checks and removes it again. As the device's power policy
// owner it asks the power manager for D3 and D0 on its own stack, so the QueueCache filter above it receives real
// device set-power requests while Windows stays awake. It records the order in which writes, flushes and power
// requests arrive, and can hold one write and fail another, so a power-down can be tested while a drain write is still
// outstanding.
#include <ntddk.h>
#include <ntdddisk.h>
#include <wdmsec.h>
#include "powerlab.h"

namespace
{
constexpr ULONG Tag = 'lPcQ';
constexpr ULONG FixtureKind = 'xFcQ', ControlKind = 'tCcQ';
constexpr GUID DataInterface = QC_POWER_LAB_DATA_INTERFACE_GUID;
// Lets an administrator override the control device's security; no other meaning.
constexpr GUID ControlClass = {0x41bdbfd0, 0x8879, 0x4703, {0xab, 0xdf, 0x05, 0x1e, 0x8c, 0xbf, 0xaf, 0xda}};
constexpr WCHAR HardwareId[] = L"ROOT\\QueueCachePowerLab";
// The status reports states as 64-bit values; compare them without mixing signedness.
constexpr ULONGLONG AwakeState = PowerDeviceD0;
constexpr LONGLONG CapacityBytes = QC_POWER_LAB_CAPACITY;
constexpr ULONG SectorBytes = QC_POWER_LAB_SECTOR;

struct Device
{
    ULONG Kind;
    PDEVICE_OBJECT Self, Pdo, Lower;
    IO_REMOVE_LOCK RemoveLock;
    UNICODE_STRING Interface;
    // Protects everything below. Never held across IoCallDriver, IoCompleteRequest or a power request.
    KSPIN_LOCK Lock;
    QC_POWER_LAB_STATUS Status;
    UCHAR* Bytes;
    BOOLEAN Started;
    LONGLONG HoldOffset, FailOffset;
    PIRP Held, Failing;
    UCHAR* HeldMemory;
    LONGLONG HeldAt;
    ULONG HeldLength, Outstanding;
    // Interrupt time at which a held or waiting write expires. A timer routine queued for an earlier one finds a
    // later deadline and does nothing.
    ULONGLONG HoldDeadline, FailDeadline;
    KTIMER HoldTimer, FailTimer;
    KDPC HoldDpc, FailDpc;
};

struct ControlExtension
{
    ULONG Kind;
};

// One power request the power manager owns until PowerComplete runs. Its address tags the remove lock.
struct Transition
{
    Device* Target;
};

// Only one fixture exists. FixtureLock protects Fixture and the acquisition of its remove lock by the control device.
KSPIN_LOCK FixtureLock;
Device* Fixture;
LONG Claimed;
PDEVICE_OBJECT Control;
UNICODE_STRING ControlLink = RTL_CONSTANT_STRING(L"\\DosDevices\\Global\\QueueCachePowerLabControl");

NTSTATUS Complete(PIRP irp, NTSTATUS status, ULONG_PTR bytes = 0)
{
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = bytes;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

// Completes a write this driver pended and releases the remove lock its dispatch took.
void Finish(Device* device, PIRP irp, NTSTATUS status, ULONG_PTR bytes)
{
    Complete(irp, status, bytes);
    IoReleaseRemoveLock(&device->RemoveLock, irp);
}

// Lands the held write and completes it. timedOut: from the timer instead of RELEASE.
bool LandHeld(Device* device, bool timedOut)
{
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    auto irp = device->Held;
    const auto length = device->HeldLength;
    if (irp && timedOut && KeQueryInterruptTime() < device->HoldDeadline)
        irp = nullptr;
    if (irp)
    {
        RtlCopyMemory(device->Bytes + device->HeldAt, device->HeldMemory, length);
        device->Held = nullptr;
        --device->Outstanding;
        auto& info = device->Status;
        info.HoldActive = 0;
        info.HoldCompleted = ++info.Sequence;
        if (timedOut)
            ++info.HoldTimeouts;
    }
    KeReleaseSpinLock(&device->Lock, irql);
    if (irp)
        Finish(device, irp, STATUS_SUCCESS, length);
    return irp != nullptr;
}

// Fails the write waiting for a hold that did not arrive in time.
void FailWaiting(Device* device)
{
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    auto irp = KeQueryInterruptTime() < device->FailDeadline ? nullptr : device->Failing;
    if (irp)
    {
        device->Failing = nullptr;
        --device->Outstanding;
        device->Status.FailCompleted = ++device->Status.Sequence;
        ++device->Status.FailWaitTimeouts;
    }
    KeReleaseSpinLock(&device->Lock, irql);
    if (irp)
        Finish(device, irp, STATUS_IO_DEVICE_ERROR, 0);
}

void HoldExpired(PKDPC, PVOID context, PVOID, PVOID)
{
    LandHeld(static_cast<Device*>(context), true);
}

void FailExpired(PKDPC, PVOID context, PVOID, PVOID)
{
    FailWaiting(static_cast<Device*>(context));
}

// Stop, surprise removal and removal: disarm and complete anything pending, without landing it.
void DropPending(Device* device)
{
    KeCancelTimer(&device->HoldTimer);
    KeCancelTimer(&device->FailTimer);
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    auto held = device->Held, failing = device->Failing;
    device->Held = device->Failing = nullptr;
    device->HoldOffset = device->FailOffset = -1;
    auto& info = device->Status;
    info.HoldOffset = info.FailOffset = MAXULONGLONG;
    info.HoldActive = 0;
    device->Outstanding = 0;
    if (held)
        info.HoldCompleted = ++info.Sequence;
    if (failing)
        info.FailCompleted = ++info.Sequence;
    KeReleaseSpinLock(&device->Lock, irql);
    if (held)
        Finish(device, held, STATUS_DEVICE_NOT_READY, 0);
    if (failing)
        Finish(device, failing, STATUS_IO_DEVICE_ERROR, 0);
}

void SetReportedPower(Device* device, DEVICE_POWER_STATE state)
{
    POWER_STATE power{};
    power.DeviceState = state;
    PoSetPowerState(device->Self, DevicePowerState, power);
}

NTSTATUS PowerUpCompletion(PDEVICE_OBJECT, PIRP irp, PVOID context)
{
    auto device = static_cast<Device*>(context);
    if (irp->PendingReturned)
        IoMarkIrpPending(irp);
    if (NT_SUCCESS(irp->IoStatus.Status))
    {
        SetReportedPower(device, PowerDeviceD0);
        KIRQL irql;
        KeAcquireSpinLock(&device->Lock, &irql);
        device->Status.PowerState = AwakeState;
        KeReleaseSpinLock(&device->Lock, irql);
    }
    IoReleaseRemoveLock(&device->RemoveLock, irp);
    return STATUS_CONTINUE_COMPLETION;
}

void PowerComplete(PDEVICE_OBJECT, UCHAR, POWER_STATE power, PVOID context, PIO_STATUS_BLOCK result)
{
    auto transition = static_cast<Transition*>(context);
    auto device = transition->Target;
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    auto& info = device->Status;
    info.CompletedState = power.DeviceState;
    info.CompletionStatus = static_cast<ULONG>(result->Status);
    info.CompletionSequence = ++info.Sequence;
    info.Pending = 0;
    KeReleaseSpinLock(&device->Lock, irql);
    // Free first: the release can let removal proceed, so nothing may follow it. The tag is only compared.
    ExFreePoolWithTag(transition, Tag);
    IoReleaseRemoveLock(&device->RemoveLock, transition);
}

// One transition at a time, only between D0 and D3, only while started.
NTSTATUS RequestPower(Device* device, DEVICE_POWER_STATE state)
{
    if (state != PowerDeviceD0 && state != PowerDeviceD3)
        return STATUS_INVALID_PARAMETER;
    auto transition = static_cast<Transition*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(Transition), Tag));
    if (!transition)
        return STATUS_INSUFFICIENT_RESOURCES;
    transition->Target = device;
    auto status = IoAcquireRemoveLock(&device->RemoveLock, transition);
    if (!NT_SUCCESS(status))
    {
        ExFreePoolWithTag(transition, Tag);
        return status;
    }
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    auto& info = device->Status;
    const bool refused = !device->Started || info.Pending || info.PowerState == static_cast<ULONGLONG>(state);
    if (!refused)
    {
        info.Pending = 1;
        info.RequestedState = state;
    }
    KeReleaseSpinLock(&device->Lock, irql);
    if (refused)
        status = STATUS_INVALID_DEVICE_STATE;
    else
    {
        POWER_STATE power{};
        power.DeviceState = state;
        status = PoRequestPowerIrp(device->Pdo, IRP_MN_SET_POWER, power, PowerComplete, transition, nullptr);
        if (status == STATUS_PENDING)
            return STATUS_SUCCESS; // PowerComplete owns the transition now.
        KeAcquireSpinLock(&device->Lock, &irql);
        info.Pending = 0;
        KeReleaseSpinLock(&device->Lock, irql);
        if (NT_SUCCESS(status))
            status = STATUS_UNSUCCESSFUL; // No callback will report it.
    }
    IoReleaseRemoveLock(&device->RemoveLock, transition);
    ExFreePoolWithTag(transition, Tag);
    return status;
}

bool ValidArm(LONGLONG offset)
{
    return offset == -1 || (offset >= 0 && offset < CapacityBytes && offset % SectorBytes == 0);
}

NTSTATUS Arm(Device* device, const QC_POWER_LAB_ARM& arm)
{
    if (!ValidArm(arm.HoldOffset) || !ValidArm(arm.FailOffset) ||
        (arm.HoldOffset != -1 && arm.HoldOffset == arm.FailOffset))
        return STATUS_INVALID_PARAMETER;
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    const bool busy = device->Held || device->Failing || !device->Started;
    if (!busy)
    {
        device->HoldOffset = arm.HoldOffset;
        device->FailOffset = arm.FailOffset;
        device->Status.HoldOffset = static_cast<ULONGLONG>(arm.HoldOffset);
        device->Status.FailOffset = static_cast<ULONGLONG>(arm.FailOffset);
    }
    KeReleaseSpinLock(&device->Lock, irql);
    return busy ? STATUS_INVALID_DEVICE_STATE : STATUS_SUCCESS;
}

void Query(Device* device, QC_POWER_LAB_STATUS* reply)
{
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    *reply = device->Status;
    KeReleaseSpinLock(&device->Lock, irql);
}

NTSTATUS ControlDispatch(PIRP irp, PIO_STACK_LOCATION stack)
{
    if (stack->MajorFunction == IRP_MJ_CREATE || stack->MajorFunction == IRP_MJ_CLOSE ||
        stack->MajorFunction == IRP_MJ_CLEANUP)
        return Complete(irp, STATUS_SUCCESS);
    if (stack->MajorFunction != IRP_MJ_DEVICE_CONTROL)
        return Complete(irp, STATUS_INVALID_DEVICE_REQUEST);

    KIRQL irql;
    KeAcquireSpinLock(&FixtureLock, &irql);
    auto device = Fixture;
    const auto acquired = device ? IoAcquireRemoveLock(&device->RemoveLock, irp) : STATUS_NO_SUCH_DEVICE;
    KeReleaseSpinLock(&FixtureLock, irql);
    if (!NT_SUCCESS(acquired))
        return Complete(irp, acquired);

    const auto& args = stack->Parameters.DeviceIoControl;
    auto buffer = irp->AssociatedIrp.SystemBuffer;
    NTSTATUS status = STATUS_INVALID_PARAMETER;
    ULONG_PTR bytes = 0;
    switch (args.IoControlCode)
    {
    case IOCTL_QC_POWER_LAB_QUERY:
        if (args.InputBufferLength == 0 && args.OutputBufferLength >= sizeof(QC_POWER_LAB_STATUS))
        {
            Query(device, static_cast<QC_POWER_LAB_STATUS*>(buffer));
            bytes = sizeof(QC_POWER_LAB_STATUS);
            status = STATUS_SUCCESS;
        }
        break;
    case IOCTL_QC_POWER_LAB_REQUEST:
        if (args.InputBufferLength == sizeof(ULONG) && args.OutputBufferLength == 0)
            status = RequestPower(device, static_cast<DEVICE_POWER_STATE>(*static_cast<const ULONG*>(buffer)));
        break;
    case IOCTL_QC_POWER_LAB_ARM:
        if (args.InputBufferLength == sizeof(QC_POWER_LAB_ARM) && args.OutputBufferLength == 0)
            status = Arm(device, *static_cast<const QC_POWER_LAB_ARM*>(buffer));
        break;
    case IOCTL_QC_POWER_LAB_RELEASE:
        if (args.InputBufferLength == 0 && args.OutputBufferLength == 0)
        {
            KeCancelTimer(&device->HoldTimer);
            status = LandHeld(device, false) ? STATUS_SUCCESS : STATUS_NOT_FOUND;
        }
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }
    IoReleaseRemoveLock(&device->RemoveLock, irp);
    return Complete(irp, status, bytes);
}

// Device controls on the data stack: the geometry QueueCache reads, and QUERY, which shows which fixture a data handle
// reaches. Power and the armed writes are only available on the control device.
NTSTATUS DeviceControl(Device* device, PIRP irp, const IO_STACK_LOCATION& stack, ULONG_PTR& bytes)
{
    auto buffer = irp->AssociatedIrp.SystemBuffer;
    const auto& args = stack.Parameters.DeviceIoControl;
    switch (args.IoControlCode)
    {
    case IOCTL_QC_POWER_LAB_QUERY:
        if (args.InputBufferLength || args.OutputBufferLength < sizeof(QC_POWER_LAB_STATUS))
            return STATUS_INVALID_PARAMETER;
        Query(device, static_cast<QC_POWER_LAB_STATUS*>(buffer));
        bytes = sizeof(QC_POWER_LAB_STATUS);
        return STATUS_SUCCESS;
    case IOCTL_DISK_GET_LENGTH_INFO:
        if (args.OutputBufferLength < sizeof(GET_LENGTH_INFORMATION))
            return STATUS_BUFFER_TOO_SMALL;
        static_cast<GET_LENGTH_INFORMATION*>(buffer)->Length.QuadPart = QC_POWER_LAB_CAPACITY;
        bytes = sizeof(GET_LENGTH_INFORMATION);
        return STATUS_SUCCESS;
    case IOCTL_DISK_GET_DRIVE_GEOMETRY:
    {
        if (args.OutputBufferLength < sizeof(DISK_GEOMETRY))
            return STATUS_BUFFER_TOO_SMALL;
        auto geometry = static_cast<DISK_GEOMETRY*>(buffer);
        RtlZeroMemory(geometry, sizeof(*geometry));
        geometry->Cylinders.QuadPart = QC_POWER_LAB_CAPACITY / QC_POWER_LAB_SECTOR;
        geometry->MediaType = FixedMedia;
        geometry->TracksPerCylinder = 1;
        geometry->SectorsPerTrack = 1;
        geometry->BytesPerSector = QC_POWER_LAB_SECTOR;
        bytes = sizeof(DISK_GEOMETRY);
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

// Reads, writes and flushes. Returns STATUS_PENDING only for a write it holds or keeps waiting; it then owns the IRP
// and the remove lock its dispatch took.
NTSTATUS DataRequest(Device* device, PIRP irp, const IO_STACK_LOCATION& stack, ULONG_PTR& bytes)
{
    const bool flush = stack.MajorFunction == IRP_MJ_FLUSH_BUFFERS;
    const bool write = stack.MajorFunction == IRP_MJ_WRITE;
    const auto offset = flush ? 0 : write ? stack.Parameters.Write.ByteOffset.QuadPart : stack.Parameters.Read.ByteOffset.QuadPart;
    const ULONG length = flush ? 0 : write ? stack.Parameters.Write.Length : stack.Parameters.Read.Length;
    UCHAR* memory = nullptr;
    if (length)
    {
        if (offset < 0 || offset > CapacityBytes || length > CapacityBytes - offset ||
            offset % SectorBytes || length % SectorBytes || !irp->MdlAddress ||
            MmGetMdlByteCount(irp->MdlAddress) < length)
            return STATUS_INVALID_PARAMETER;
        memory = static_cast<UCHAR*>(MmGetSystemAddressForMdlSafe(irp->MdlAddress, NormalPagePriority | MdlMappingNoExecute));
        if (!memory)
            return STATUS_INSUFFICIENT_RESOURCES;
    }
    PIRP failNow = nullptr;
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    auto& info = device->Status;
    const bool lowPower = info.PowerState > AwakeState;
    const bool awake = device->Started && info.PowerState == AwakeState;
    if (write)
    {
        info.LastWrite = ++info.Sequence;
        info.LastWriteOffset = static_cast<ULONGLONG>(offset);
        info.LastWriteLength = length;
        ++info.WriteAttempts;
        if (lowPower)
            ++info.WritesWhileD3;
    }
    if (flush)
    {
        info.LastFlush = ++info.Sequence;
        ++info.FlushAttempts;
        if (lowPower)
            ++info.FlushesWhileD3;
    }
    NTSTATUS status = awake ? STATUS_SUCCESS : STATUS_DEVICE_NOT_READY;
    if (awake && write && length && offset == device->HoldOffset)
    {
        device->HoldOffset = -1;
        info.HoldOffset = MAXULONGLONG;
        device->Held = irp;
        device->HeldMemory = memory;
        device->HeldAt = offset;
        device->HeldLength = length;
        ++device->Outstanding;
        info.HoldArrival = info.Sequence;
        info.HoldActive = 1;
        IoMarkIrpPending(irp);
        // A failure that waited for this hold happens now, while the hold is outstanding.
        failNow = device->Failing;
        if (failNow)
        {
            device->Failing = nullptr;
            --device->Outstanding;
            info.FailCompleted = ++info.Sequence;
        }
        if (failNow)
            KeCancelTimer(&device->FailTimer);
        LARGE_INTEGER due;
        due.QuadPart = -10000LL * QC_POWER_LAB_WAIT_MS;
        device->HoldDeadline = KeQueryInterruptTime() + 10000ULL * QC_POWER_LAB_WAIT_MS;
        KeSetTimer(&device->HoldTimer, due, &device->HoldDpc);
        status = STATUS_PENDING;
    }
    else if (awake && write && length && offset == device->FailOffset)
    {
        device->FailOffset = -1;
        info.FailOffset = MAXULONGLONG;
        info.FailArrival = info.Sequence;
        if (device->HoldOffset != -1)
        {
            // The hold is armed but has not arrived: wait for it.
            device->Failing = irp;
            ++device->Outstanding;
            IoMarkIrpPending(irp);
            LARGE_INTEGER due;
            due.QuadPart = -10000LL * QC_POWER_LAB_WAIT_MS;
            device->FailDeadline = KeQueryInterruptTime() + 10000ULL * QC_POWER_LAB_WAIT_MS;
            KeSetTimer(&device->FailTimer, due, &device->FailDpc);
            status = STATUS_PENDING;
        }
        else
        {
            info.FailCompleted = ++info.Sequence;
            status = STATUS_IO_DEVICE_ERROR;
        }
    }
    else if (awake && length)
    {
        if (write)
            RtlCopyMemory(device->Bytes + offset, memory, length);
        else
            RtlCopyMemory(memory, device->Bytes + offset, length);
        bytes = length;
    }
    KeReleaseSpinLock(&device->Lock, irql);
    if (failNow)
        Finish(device, failNow, STATUS_IO_DEVICE_ERROR, 0);
    return status;
}

NTSTATUS StartComplete(PDEVICE_OBJECT, PIRP, PVOID context)
{
    KeSetEvent(static_cast<PKEVENT>(context), IO_NO_INCREMENT, FALSE);
    return STATUS_MORE_PROCESSING_REQUIRED;
}

void MarkStopped(Device* device)
{
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    const bool started = device->Started != FALSE;
    device->Started = FALSE;
    KeReleaseSpinLock(&device->Lock, irql);
    if (started)
        IoSetDeviceInterfaceState(&device->Interface, FALSE);
    DropPending(device);
}

NTSTATUS Forward(Device* device, PIRP irp)
{
    IoSkipCurrentIrpStackLocation(irp);
    const auto status = IoCallDriver(device->Lower, irp);
    IoReleaseRemoveLock(&device->RemoveLock, irp);
    return status;
}

NTSTATUS Pnp(Device* device, PIRP irp, const IO_STACK_LOCATION& stack)
{
    switch (stack.MinorFunction)
    {
    case IRP_MN_START_DEVICE:
    {
        KEVENT started;
        KeInitializeEvent(&started, NotificationEvent, FALSE);
        IoCopyCurrentIrpStackLocationToNext(irp);
        IoSetCompletionRoutine(irp, StartComplete, &started, TRUE, TRUE, TRUE);
        if (IoCallDriver(device->Lower, irp) == STATUS_PENDING)
            KeWaitForSingleObject(&started, Executive, KernelMode, FALSE, nullptr);
        auto status = irp->IoStatus.Status;
        if (NT_SUCCESS(status))
        {
            SetReportedPower(device, PowerDeviceD0);
            KIRQL irql;
            KeAcquireSpinLock(&device->Lock, &irql);
            device->Status.PowerState = AwakeState;
            device->Started = TRUE;
            KeReleaseSpinLock(&device->Lock, irql);
            status = IoSetDeviceInterfaceState(&device->Interface, TRUE);
            if (!NT_SUCCESS(status))
            {
                KeAcquireSpinLock(&device->Lock, &irql);
                device->Started = FALSE;
                KeReleaseSpinLock(&device->Lock, irql);
            }
        }
        IoReleaseRemoveLock(&device->RemoveLock, irp);
        return Complete(irp, status);
    }
    case IRP_MN_STOP_DEVICE:
    case IRP_MN_SURPRISE_REMOVAL:
        MarkStopped(device);
        irp->IoStatus.Status = STATUS_SUCCESS;
        return Forward(device, irp);
    case IRP_MN_REMOVE_DEVICE:
    {
        MarkStopped(device);
        KIRQL irql;
        KeAcquireSpinLock(&FixtureLock, &irql);
        Fixture = nullptr;
        KeReleaseSpinLock(&FixtureLock, irql);
        // No device object may remain, or the driver could not unload and its package could not be removed.
        if (Control)
        {
            IoDeleteSymbolicLink(&ControlLink);
            IoDeleteDevice(Control);
            Control = nullptr;
        }
        IoReleaseRemoveLockAndWait(&device->RemoveLock, irp);
        // A timer routine may still be returning after it released the remove lock.
        KeCancelTimer(&device->HoldTimer);
        KeCancelTimer(&device->FailTimer);
        KeFlushQueuedDpcs();
        irp->IoStatus.Status = STATUS_SUCCESS;
        IoSkipCurrentIrpStackLocation(irp);
        const auto status = IoCallDriver(device->Lower, irp);
        IoDetachDevice(device->Lower);
        RtlFreeUnicodeString(&device->Interface);
        ExFreePoolWithTag(device->Bytes, Tag);
        IoDeleteDevice(device->Self);
        InterlockedExchange(&Claimed, 0);
        return status;
    }
    case IRP_MN_QUERY_STOP_DEVICE:
    case IRP_MN_QUERY_REMOVE_DEVICE:
    case IRP_MN_CANCEL_STOP_DEVICE:
    case IRP_MN_CANCEL_REMOVE_DEVICE:
        irp->IoStatus.Status = STATUS_SUCCESS;
        return Forward(device, irp);
    default:
        return Forward(device, irp);
    }
}

// Only device set-power requests change state. System power requests pass down unchanged: the fixture never turns
// sleep or shutdown into a D3 of its own (it exists only during a device-power run and holds only test data).
NTSTATUS Power(Device* device, PIRP irp, const IO_STACK_LOCATION& stack)
{
    if (stack.MinorFunction != IRP_MN_SET_POWER || stack.Parameters.Power.Type != DevicePowerState)
        return Forward(device, irp);
    const auto state = stack.Parameters.Power.State.DeviceState;
    KIRQL irql;
    KeAcquireSpinLock(&device->Lock, &irql);
    auto& info = device->Status;
    if (state == PowerDeviceD0)
        info.D0Arrival = ++info.Sequence;
    else
    {
        info.D3Arrival = ++info.Sequence;
        info.OutstandingAtD3 = device->Outstanding;
        info.PowerState = state;
    }
    KeReleaseSpinLock(&device->Lock, irql);
    if (state != PowerDeviceD0)
    {
        SetReportedPower(device, state);
        return Forward(device, irp);
    }
    IoCopyCurrentIrpStackLocationToNext(irp);
    IoSetCompletionRoutine(irp, PowerUpCompletion, device, TRUE, TRUE, TRUE);
    return IoCallDriver(device->Lower, irp);
}

NTSTATUS Dispatch(PDEVICE_OBJECT self, PIRP irp)
{
    auto stack = IoGetCurrentIrpStackLocation(irp);
    if (*static_cast<ULONG*>(self->DeviceExtension) == ControlKind)
        return ControlDispatch(irp, stack);
    auto device = static_cast<Device*>(self->DeviceExtension);
    auto status = IoAcquireRemoveLock(&device->RemoveLock, irp);
    if (!NT_SUCCESS(status))
        return Complete(irp, status);
    ULONG_PTR bytes = 0;
    switch (stack->MajorFunction)
    {
    case IRP_MJ_PNP:
        return Pnp(device, irp, *stack);
    case IRP_MJ_POWER:
        return Power(device, irp, *stack);
    case IRP_MJ_SYSTEM_CONTROL:
        return Forward(device, irp);
    case IRP_MJ_CREATE:
    case IRP_MJ_CLOSE:
    case IRP_MJ_CLEANUP:
    case IRP_MJ_SHUTDOWN:
        status = STATUS_SUCCESS;
        break;
    case IRP_MJ_READ:
    case IRP_MJ_WRITE:
    case IRP_MJ_FLUSH_BUFFERS:
        status = DataRequest(device, irp, *stack, bytes);
        if (status == STATUS_PENDING)
            return status;
        break;
    case IRP_MJ_DEVICE_CONTROL:
        status = DeviceControl(device, irp, *stack, bytes);
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }
    IoReleaseRemoveLock(&device->RemoveLock, irp);
    return Complete(irp, status, bytes);
}

bool IsFixture(PDEVICE_OBJECT pdo)
{
    WCHAR ids[128]{};
    ULONG bytes = 0;
    if (!NT_SUCCESS(IoGetDeviceProperty(pdo, DevicePropertyHardwareID, sizeof(ids) - sizeof(WCHAR), ids, &bytes)))
        return false;
    UNICODE_STRING actual, expected;
    RtlInitUnicodeString(&actual, ids);
    RtlInitUnicodeString(&expected, HardwareId);
    return RtlEqualUnicodeString(&actual, &expected, TRUE) != FALSE;
}

NTSTATUS CreateControl(PDRIVER_OBJECT driver)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Device\\QueueCachePowerLabControl");
    UNICODE_STRING sddl = RTL_CONSTANT_STRING(L"D:P(A;;GA;;;SY)(A;;GA;;;BA)");
    PDEVICE_OBJECT control = nullptr;
    auto status = IoCreateDeviceSecure(driver, sizeof(ControlExtension), &name, FILE_DEVICE_UNKNOWN,
                                       FILE_DEVICE_SECURE_OPEN, FALSE, &sddl, &ControlClass, &control);
    if (!NT_SUCCESS(status))
        return status;
    static_cast<ControlExtension*>(control->DeviceExtension)->Kind = ControlKind;
    status = IoCreateSymbolicLink(&ControlLink, &name);
    if (!NT_SUCCESS(status))
    {
        IoDeleteDevice(control);
        return status;
    }
    control->Flags &= ~DO_DEVICE_INITIALIZING;
    Control = control;
    return STATUS_SUCCESS;
}

NTSTATUS AddDevice(PDRIVER_OBJECT driver, PDEVICE_OBJECT pdo)
{
    if (!IsFixture(pdo))
        return STATUS_NO_SUCH_DEVICE;
    if (InterlockedCompareExchange(&Claimed, 1, 0) != 0)
        return STATUS_DEVICE_BUSY;
    PDEVICE_OBJECT self = nullptr;
    auto status = IoCreateDevice(driver, sizeof(Device), nullptr, FILE_DEVICE_DISK, FILE_DEVICE_SECURE_OPEN, FALSE, &self);
    if (!NT_SUCCESS(status))
    {
        InterlockedExchange(&Claimed, 0);
        return status;
    }
    auto device = static_cast<Device*>(self->DeviceExtension);
    RtlZeroMemory(device, sizeof(*device));
    device->Kind = FixtureKind;
    device->Self = self;
    device->Pdo = pdo;
    device->HoldOffset = device->FailOffset = -1;
    IoInitializeRemoveLock(&device->RemoveLock, Tag, 0, 0);
    KeInitializeSpinLock(&device->Lock);
    KeInitializeTimer(&device->HoldTimer);
    KeInitializeTimer(&device->FailTimer);
    KeInitializeDpc(&device->HoldDpc, HoldExpired, device);
    KeInitializeDpc(&device->FailDpc, FailExpired, device);
    auto& info = device->Status;
    info.Version = QC_POWER_LAB_ABI_VERSION;
    info.Size = sizeof(QC_POWER_LAB_STATUS);
    info.Instance = KeQueryInterruptTime() | 1;
    info.Capacity = QC_POWER_LAB_CAPACITY;
    info.SectorBytes = QC_POWER_LAB_SECTOR;
    info.HoldOffset = info.FailOffset = MAXULONGLONG;
    device->Bytes = static_cast<UCHAR*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, QC_POWER_LAB_CAPACITY, Tag));
    status = device->Bytes ? IoAttachDeviceToDeviceStackSafe(self, pdo, &device->Lower) : STATUS_INSUFFICIENT_RESOURCES;
    if (NT_SUCCESS(status))
        status = IoRegisterDeviceInterface(pdo, &DataInterface, nullptr, &device->Interface);
    if (NT_SUCCESS(status))
        status = CreateControl(driver);
    if (!NT_SUCCESS(status))
    {
        if (device->Interface.Buffer)
            RtlFreeUnicodeString(&device->Interface);
        if (device->Lower)
            IoDetachDevice(device->Lower);
        if (device->Bytes)
            ExFreePoolWithTag(device->Bytes, Tag);
        IoDeleteDevice(self);
        InterlockedExchange(&Claimed, 0);
        return status;
    }
    // Power requests arrive at PASSIVE_LEVEL, as on a volume stack. QueueCache, attached above, mirrors both flags.
    self->Flags |= DO_DIRECT_IO | DO_POWER_PAGABLE;
    self->Flags &= ~DO_DEVICE_INITIALIZING;
    KIRQL irql;
    KeAcquireSpinLock(&FixtureLock, &irql);
    Fixture = device;
    KeReleaseSpinLock(&FixtureLock, irql);
    return STATUS_SUCCESS;
}

void Unload(PDRIVER_OBJECT)
{
    // Removal deleted the fixture and its control device; nothing is left to free.
}
} // namespace

extern "C" DRIVER_INITIALIZE DriverEntry;
extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driver, PUNICODE_STRING)
{
    KeInitializeSpinLock(&FixtureLock);
    for (auto& dispatch : driver->MajorFunction)
        dispatch = Dispatch;
    driver->DriverExtension->AddDevice = AddDevice;
    driver->DriverUnload = Unload;
    return STATUS_SUCCESS;
}
