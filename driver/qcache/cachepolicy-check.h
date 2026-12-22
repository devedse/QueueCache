// SPDX-License-Identifier: MIT
#pragma once
#include "cachepolicy.h"
// Compile-time regression tests exercise the exact scheduling code used by the
// driver, in every Debug/Release build. No duplicate managed scheduling model.
constexpr bool PolicyChecks()
{
    auto o = QcDefaultOptions();
    bool pressure = false;
    if (!QcValidOptions(o) || QcWriteLimit(o, 1000) != 1000)
        return false;
    if (o.Drain != QcEager || o.MaxAgeMs != 5000 || o.IdleMs != 250 || o.LowPercent != 40 ||
        o.HighPercent != 80 || o.BatchKiB != 2048 || o.Parallelism != 8 ||
        !QcShouldDrain(o, 1, 100, 0, 0, false, pressure) || pressure)
        return false;
    // Idle (the default from plan 125 to 163) waits for a write-idle interval.
    o.Drain = QcIdle;
    if (QcShouldDrain(o, 1, 100, 0, 0, false, pressure) || pressure ||
        !QcShouldDrain(o, 1, 100, 0, o.IdleMs, false, pressure))
        return false;
    o.Drain = QcEager;
    o.Allocation = QcFixed;
    o.WritePercent = 40;
    if (QcWriteLimit(o, 1000) != 400)
        return false;
    o.WritePercent = 0;
    if (QcWriteLimit(o, 1000) != 0)
        return false;
    o.WritePercent = 100;
    if (QcWriteLimit(o, 1000) != 1000)
        return false;
    // Strict backlog (#16): 1024 pieces before a measurement, two seconds of the measured rate, at least 256.
    if (QcStrictPieceLimit(0) != 1024 || QcStrictPieceLimit(2000) != 4000 || QcStrictPieceLimit(50) != 256 ||
        QcStrictPieceLimit(0x200000000ULL) != 0xFFFFFFFFUL)
        return false;
    if (!QcEpochMayDrain(true, 3, 3) || QcEpochMayDrain(true, 4, 3) ||
        !QcEpochMayDrain(false, 4, 3) || !QcEpochNeedsVersion(true, true, 3, 4) ||
        QcEpochNeedsVersion(true, false, 3, 4) || QcEpochNeedsVersion(true, true, 4, 4) ||
        QcEpochNeedsVersion(false, true, 3, 4))
        return false;
    if (!QcMaySelectFlushOrder(0, 3) || !QcMaySelectFlushOrder(1, 0) ||
        !QcMaySelectFlushOrder(1, 1) || !QcMaySelectFlushOrder(1, 100) || QcMaySelectFlushOrder(1, -1) ||
        !QcMaySelectFlushOrder(2, 0) || QcMaySelectFlushOrder(2, 1) || QcMaySelectFlushOrder(3, 0) ||
        !QcMayRegisterUsage(0) || !QcMayRegisterUsage(1) || QcMayRegisterUsage(2) || QcMayRegisterUsage(-1))
        return false;
    // R5: optional threads only with memory or with ordering selected (modes 1 and 2).
    if (QcCacheNeedsWorkers(false, 0) || !QcCacheNeedsWorkers(true, 0) || !QcCacheNeedsWorkers(false, 1) ||
        !QcCacheNeedsWorkers(false, 2) || !QcCacheNeedsWorkers(true, 1))
        return false;
    // R9: class coverage attaches to every volume whatever the legacy selector (valid, missing or malformed);
    // without it only to the volume a valid selector names, and a missing or malformed selector to none.
    if (!QcShouldAttach(true, true, true) || !QcShouldAttach(true, true, false) || !QcShouldAttach(true, false, false) ||
        !QcShouldAttach(false, true, true) || QcShouldAttach(false, true, false) || QcShouldAttach(false, false, false) ||
        QcShouldAttach(false, false, true))
        return false;
    // #13: only frontier work wakes ordered drainers; unordered writes keep their policy wake-up.
    if (!QcSealWakes(4, 5, 0) || QcSealWakes(4, 5, 4096) || QcSealWakes(3, 5, 0) ||
        !QcWriteWakes(false, false, 5, 4) || !QcWriteWakes(true, false, 4, 4) ||
        QcWriteWakes(true, false, 5, 4) || !QcWriteWakes(true, true, 5, 4))
        return false;
    // Lab mode 2 (#31): only a small sealed group that sent no ordinary write, on a FUA-capable disk.
    if (!QcWriteThroughGroup(2, true, true, false, 4096) || !QcWriteThroughGroup(2, true, true, false, 1 << 20) ||
        QcWriteThroughGroup(2, true, true, false, (1 << 20) + 4096) || QcWriteThroughGroup(1, true, true, false, 4096) ||
        QcWriteThroughGroup(2, false, true, false, 4096) || QcWriteThroughGroup(2, true, false, false, 4096) ||
        QcWriteThroughGroup(2, true, true, true, 4096))
        return false;
    // Next group, skipped empty groups, and a barrier (4/4) or Release (1/1) during the flush.
    if (QcNextFrontier(3, 3, 5) != 4 || QcNextFrontier(3, 5, 6) != 5 || QcNextFrontier(3, 6, 6) != 6 ||
        QcNextFrontier(4, 4, 4) != 4 || QcNextFrontier(1, 1, 1) != 1)
        return false;
    if (QcAdmissionWriteLimit(1000, false, false) != 1000 ||
        QcAdmissionWriteLimit(1000, true, false) != 1000 ||
        QcAdmissionWriteLimit(1000, true, true) != 1000 ||
        !QcShouldCacheDataIo(false, false) || QcShouldCacheDataIo(true, false) || !QcShouldCacheDataIo(true, true) ||
        !QcResumeAfterPower(true, true, true, false) ||
        QcResumeAfterPower(false, true, true, false) ||
        QcResumeAfterPower(true, false, true, false) ||
        QcResumeAfterPower(true, true, false, false) ||
        QcResumeAfterPower(true, true, true, true))
        return false;
    o.Drain = QcBalanced;
    if (QcShouldDrain(o, 10, 100, 0, 0, false, pressure))
        return false;
    if (!QcShouldDrain(o, 80, 100, 0, 0, false, pressure) || !pressure)
        return false;
    if (!QcShouldDrain(o, 60, 100, 0, 0, false, pressure))
        return false;
    if (QcShouldDrain(o, 40, 100, 0, 0, false, pressure) || pressure)
        return false;
    if (!QcShouldDrain(o, 10, 100, o.MaxAgeMs, 0, false, pressure))
        return false;
    if (!QcShouldDrain(o, 10, 100, 0, 0, true, pressure))
        return false;
    o.Drain = QcIdle;
    pressure = false;
    if (QcShouldDrain(o, 10, 100, 0, 0, false, pressure) || pressure)
        return false;
    if (!QcShouldDrain(o, 80, 100, 0, 0, false, pressure) || !pressure ||
        !QcShouldDrain(o, 60, 100, 0, 0, false, pressure))
        return false;
    if (QcShouldDrain(o, 40, 100, 0, 0, false, pressure) || pressure)
        return false;
    if (!QcShouldDrain(o, 10, 100, o.MaxAgeMs, 0, false, pressure) ||
        !QcShouldDrain(o, 10, 100, 0, 0, true, pressure))
        return false;
    if (!QcShouldDrain(o, 10, 100, 0, o.IdleMs, false, pressure))
        return false;
    if (QcShouldDrain(o, 0, 100, 0, 0, true, pressure))
        return false;
    o.Drain = QcDeferred;
    o.MaxAgeMs = 3600000;
    pressure = true; // switching policy cannot inherit pressure early draining
    if (!QcValidOptions(o) || QcShouldDrain(o, 99, 100, 3599999, 3600000, false, pressure) || pressure)
        return false;
    if (!QcShouldDrain(o, 1, 100, 3600000, 0, false, pressure) ||
        !QcShouldDrain(o, 1, 100, 0, 0, true, pressure) ||
        QcShouldDrain(o, 0, 100, 3600000, 0, true, pressure))
        return false;
    o.MaxAgeMs = 3600001;
    if (QcValidOptions(o))
        return false;
    o.MaxAgeMs = 3600000;
    o.BatchKiB = 2048;
    o.Parallelism = 8;
    if (!QcValidOptions(o))
        return false;
    o.BatchKiB = 2052;
    if (QcValidOptions(o))
        return false;
    o.BatchKiB = 1024;
    o.Parallelism = 9;
    if (QcValidOptions(o))
        return false;
    o.Parallelism = 4;
    o.LowPercent = o.HighPercent;
    if (QcValidOptions(o))
        return false;
    return true;
}
static_assert(PolicyChecks(), "Cache scheduling/allocation regression");

// R3a. Step the driver's barrier predicate at the ownership transitions.
constexpr bool PowerBarrierChecks()
{
    struct Cache
    {
        struct { ULONGLONG InFlightBytes; } State;
        bool EpochFlushInFlight;
        ULONG OrderedFlushes, SnapshotPreparations;
        struct { bool Sending; } TrimFences[2];
        ULONG ControlsInFlight;
    } cache{};
    // Two drainers selected. B fails before A submits or between A's two
    // sparse runs. Neither a pause nor the first run retires A's batch.
    for (unsigned beforeFault = 0; beforeFault < 2; ++beforeFault)
    {
        cache.State.InFlightBytes = 4096 + 1024;
        unsigned attempts = 0;
        bool healthy = true;
        for (unsigned step = 0; step < 5; ++step)
        {
            if (!QcBarrierMustWait(cache, true, healthy, true))
                break;
            if (healthy && attempts == beforeFault)
            {
                healthy = false;
                cache.State.InFlightBytes -= 4096;
            }
            else if (attempts < 2)
                ++attempts;
            else
                cache.State.InFlightBytes = 0;
        }
        // Only B's dirty data remains. Waiting for Retry would deadlock.
        if (healthy || attempts != 2 || cache.State.InFlightBytes ||
            QcBarrierMustWait(cache, true, false, true))
            return false;
    }
    cache.EpochFlushInFlight = true;
    if (!QcBarrierMustWait(cache, true, false, true))
        return false;
    cache.EpochFlushInFlight = false;
    cache.TrimFences[1].Sending = true;
    if (!QcBarrierMustWait(cache, true, false, true))
        return false;
    cache.TrimFences[1].Sending = false;
    // The last ordered flush can be the first failure, even with no backlog.
    cache.OrderedFlushes = 1;
    if (!QcBarrierMustWait(cache, false, true, true) ||
        !QcBarrierMustWait(cache, false, false, true) ||
        QcBarrierMustWait(cache, false, true, false))
        return false;
    cache.OrderedFlushes = 0;
    cache.SnapshotPreparations = 1;
    if (!QcBarrierMustWait(cache, false, false, true))
        return false;
    cache.SnapshotPreparations = 0;
    cache.ControlsInFlight = 1; // The original control may itself need the worker.
    return !QcBarrierMustWait(cache, false, false, true) &&
           !QcBarrierMustWait(cache, false, true, true) &&
           QcBarrierMustWait(cache, true, true, true);
}
static_assert(PowerBarrierChecks(), "Power-down must wait for selected cache work even after a fault");

constexpr bool WriteWakeChecks()
{
    auto options = QcDefaultOptions();
    for (ULONG policy = QcEager; policy <= QcDeferred; ++policy)
    {
        options.Drain = policy;
        for (ULONG parallelism = 1; parallelism <= 8; ++parallelism)
        {
            options.Parallelism = parallelism;
            bool pressure = false;
            if (QcShouldWakeAfterWrite(options, 0, 100, options.MaxAgeMs, 0, true, pressure) ||
                !QcShouldWakeAfterWrite(options, 10, 100, options.MaxAgeMs, 0, false, pressure) ||
                !QcShouldWakeAfterWrite(options, 10, 100, 0, 0, true, pressure))
                return false;
            if (QcShouldWakeAfterWrite(options, 10, 100, options.MaxAgeMs, 512, false, pressure) != (parallelism > 1) ||
                QcShouldWakeAfterWrite(options, 10, 100, 0, 512, true, pressure) != (parallelism > 1))
                return false;
            if (QcShouldWakeAfterWrite(options, 10, 100, 0, 0, false, pressure) != (policy == QcEager))
                return false;
        }
    }
    options.Drain = QcIdle;
    options.Parallelism = 1;
    bool pressure = false;
    if (QcShouldWakeAfterWrite(options, 80, 100, 0, 512, false, pressure) || !pressure ||
        !QcShouldWakeAfterWrite(options, 60, 100, 0, 0, false, pressure) || !pressure ||
        QcShouldWakeAfterWrite(options, 40, 100, 0, 0, false, pressure) || pressure)
        return false;
    return true;
}
static_assert(WriteWakeChecks(), "Foreground drain wake regression");

static_assert(QcServiceReadsDuringLowerWait(IRP_MJ_READ, false) && QcServiceReadsDuringLowerWait(IRP_MJ_PNP, false) &&
                  QcServiceReadsDuringLowerWait(IRP_MJ_SHUTDOWN, false) && QcServiceReadsDuringLowerWait(IRP_MJ_WRITE, true) &&
                  !QcServiceReadsDuringLowerWait(IRP_MJ_WRITE, false) && !QcServiceReadsDuringLowerWait(IRP_MJ_POWER, false) &&
                  !QcServiceReadsDuringLowerWait(IRP_MJ_FLUSH_BUFFERS, false) &&
                  QcServiceReadsDuringLowerWait(IRP_MJ_DEVICE_CONTROL, false),
              "Paging reads must progress while the worker forwards a range-less PnP/shutdown/control request");
static_assert(QcForwardOffWorker(IRP_MJ_PNP) && QcForwardOffWorker(IRP_MJ_SHUTDOWN) &&
                  QcForwardOffWorker(IRP_MJ_DEVICE_CONTROL) && QcForwardOffWorker(IRP_MJ_INTERNAL_DEVICE_CONTROL) &&
                  !QcForwardOffWorker(IRP_MJ_POWER) && !QcForwardOffWorker(IRP_MJ_READ) &&
                  !QcForwardOffWorker(IRP_MJ_WRITE) && !QcForwardOffWorker(IRP_MJ_FLUSH_BUFFERS),
              "Only range-less PnP/shutdown/control requests are called from the lower-call work item");

// The eviction shortfall of a write (QcWriteShortfall): one eviction frees one slot, and with a fixed allocation also
// one block of the write pool, so the larger of the two is enough and zero means the preflight needs none.
constexpr bool WriteShortfallChecks()
{
    auto automatic = QcDefaultOptions(), fixed = QcDefaultOptions();
    fixed.Allocation = QcFixed;
    return QcWriteShortfall(automatic, 256, 256, 900, 100) == 0 && QcWriteShortfall(automatic, 256, 0, 0, 100) == 256 &&
        QcWriteShortfall(automatic, 256, 255, 900, 100) == 1 && QcWriteShortfall(fixed, 1, 1, 100, 100) == 0 &&
        QcWriteShortfall(fixed, 1, 1, 101, 100) == 1 && QcWriteShortfall(fixed, 8, 2, 103, 100) == 6 &&
        QcWriteShortfall(fixed, 8, 6, 109, 100) == 9;
}
static_assert(WriteShortfallChecks(), "Write eviction shortfall regression");
