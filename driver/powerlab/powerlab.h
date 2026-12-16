#pragma once

// Private ABI between qcpowerlab.sys (Lab builds only) and `qcache developer verify --suite device-power`.
// Include <ntddk.h> in kernel mode. The runner mirrors these values in DevicePowerPlan.cs.
//
// The fixture is a 1 MiB RAM device whose stack carries the QueueCache filter above it. Its data interface opens the
// top of that stack, so reads, writes and flushes pass through QueueCache. The control device is outside the stack: it
// answers while a power request or a held write keeps QueueCache's request worker busy, and asks the power manager
// for D3 and D0 on the fixture's own device (PoRequestPowerIrp), as its power policy owner.

#define QC_POWER_LAB_DATA_INTERFACE_GUID \
    {0x302a0ff8, 0xfe7e, 0x4ef9, {0x99, 0x03, 0x11, 0x95, 0x00, 0xba, 0x0d, 0xa1}}
#define QC_POWER_LAB_ABI_VERSION 1ULL
#define QC_POWER_LAB_CAPACITY 0x100000
#define QC_POWER_LAB_SECTOR 512
// The longest a held or waiting write stays pending. The runner releases it long before.
#define QC_POWER_LAB_WAIT_MS 10000

// QUERY: no input; output QC_POWER_LAB_STATUS.
#define IOCTL_QC_POWER_LAB_QUERY CTL_CODE(FILE_DEVICE_UNKNOWN, 0x880, METHOD_BUFFERED, FILE_READ_ACCESS)
// REQUEST: input one ULONG, PowerDeviceD0 (1) or PowerDeviceD3 (4); no output. Success means the power manager took
// the request. Poll QUERY until Pending is 0, then read CompletedState and CompletionStatus.
#define IOCTL_QC_POWER_LAB_REQUEST CTL_CODE(FILE_DEVICE_UNKNOWN, 0x881, METHOD_BUFFERED, FILE_WRITE_ACCESS)
// ARM: input QC_POWER_LAB_ARM; no output. Each offset is one-shot and matches the first byte of a write.
// - Hold: the write stays pending until RELEASE (or QC_POWER_LAB_WAIT_MS), then lands and completes successfully.
// - Fail: the write completes with STATUS_IO_DEVICE_ERROR and changes nothing. While a hold is still armed, it first
//   waits for the held write to arrive (at most QC_POWER_LAB_WAIT_MS), so it always fails while that write is held.
#define IOCTL_QC_POWER_LAB_ARM CTL_CODE(FILE_DEVICE_UNKNOWN, 0x882, METHOD_BUFFERED, FILE_WRITE_ACCESS)
// RELEASE: no input or output. Lands and completes the held write; STATUS_NOT_FOUND when none is held.
#define IOCTL_QC_POWER_LAB_RELEASE CTL_CODE(FILE_DEVICE_UNKNOWN, 0x883, METHOD_BUFFERED, FILE_WRITE_ACCESS)

// -1 disables an offset. Enabled offsets are sector-aligned, inside the device and different.
struct QC_POWER_LAB_ARM
{
    LONGLONG HoldOffset;
    LONGLONG FailOffset;
};

// Each "...Arrival"/"...Completed"/"Last..." field is a value of the device's Sequence counter, 0 until it happened.
// Counters cover one device lifetime (Instance). Offsets read as all ones when disarmed.
struct QC_POWER_LAB_STATUS
{
    ULONGLONG Version, Size, Instance, Capacity, SectorBytes;
    ULONGLONG Sequence, LastWrite, LastFlush, D3Arrival, D0Arrival;
    // WritesWhileD3/FlushesWhileD3: arrived below D0. OutstandingAtD3: writes still pending here when D3 arrived.
    ULONGLONG WriteAttempts, FlushAttempts, WritesWhileD3, FlushesWhileD3, OutstandingAtD3;
    // States are DEVICE_POWER_STATE values; CompletionStatus is the power IRP's NTSTATUS, zero-extended.
    ULONGLONG RequestedState, CompletedState, CompletionStatus, PowerState, Pending, CompletionSequence;
    ULONGLONG HoldOffset, FailOffset, HoldArrival, HoldActive, HoldCompleted, FailArrival, FailCompleted;
    ULONGLONG HoldTimeouts, FailWaitTimeouts;
    // The byte offset and length of the write LastWrite numbers.
    ULONGLONG LastWriteOffset, LastWriteLength;
};
static_assert(sizeof(QC_POWER_LAB_STATUS) == 32 * sizeof(ULONGLONG), "Every status field is 64 bits, with no padding.");
