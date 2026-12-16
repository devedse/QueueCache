using System.Buffers.Binary;
using QueueCache.Developer.Verification;
using QueueCache.Management;
using QueueCache.Operations;

/// <summary>R4 (plan 232): the ram-reset plan, slot layout, reset requests, byte oracle, witness arithmetic and check
/// verdicts, on every host. The scenario itself needs the RAM disk provider on Windows.</summary>
internal static class RamResetContracts
{
    public static void Run(Action<bool, string> check, Action<Action> reject)
    {
        const string suite = RamResetPlan.Suite;
        var options = new VerificationOptions("Q:", suite);
        VerificationPlan.Validate(options);
        foreach (var invalid in new[] { options with { DiskSpd = Environment.ProcessPath }, options with { CaseFilter = "reset" } })
        {
            try { VerificationPlan.Validate(invalid); throw new Exception("Accepted ram-reset with DiskSpd or a case filter."); }
            catch (ArgumentException) { }
        }
        var cases = VerificationPlan.Integrity(options);
        check(VerificationPlan.Suites.Contains(suite) && cases is [{ Id: "ram-reset-v232", Operation: "ram-reset", CacheEnabled: null }] &&
            !new[] { "quick", "full", "managed-provider", "ram-disk", "ram-read-async-lifecycle" }.Any(other =>
                VerificationPlan.Integrity(options with { Suite = other }).Any(c => c.Operation == RamResetPlan.Operation)),
            "plan 232: one immutable standalone ram-reset case; no other suite runs it");

        // Provider enumeration includes private disks, even before Windows can see them.
        var created = new RamDiskSnapshot(Guid.NewGuid(), Guid.NewGuid(), 7, RamResetPlan.CapacityBytes, 0,
            RamResetPlan.CapacityBytes + (2UL << 20), Guid.Empty, RamResetPlan.SectorBytes, RamDiskFlags.None, 0, 0, 0, 0, 0, 0, 0);
        var live = created with { Flags = RamDiskFlags.Published, WriteGeneration = 11, WriteBytes = 11UL << 20, Transfers = 22 };
        byte[] address = [8, 0, 0, 0, 3, 0, 0, 0];
        RamResetPlan.RequireEmptyAdapter([]);
        RamResetPlan.RequireExclusiveDisk([live], created, 3, address);
        reject(() => RamResetPlan.RequireExclusiveDisk([], created, 3, address));
        reject(() => RamResetPlan.RequireExclusiveDisk([live, live], created, 3, address));
        foreach (var candidate in new[] { created, live, live with { Flags = RamDiskFlags.Published | RamDiskFlags.DirectRegistered },
            live with { Flags = RamDiskFlags.Published | RamDiskFlags.Frozen, FreezeOwner = Guid.NewGuid() },
            live with { Flags = RamDiskFlags.Published | RamDiskFlags.ReadOnly } })
        {
            reject(() => RamResetPlan.RequireEmptyAdapter([candidate]));
            reject(() => RamResetPlan.RequireExclusiveDisk([live, candidate with { ResourceId = Guid.NewGuid(), Slot = 1 }], created, 3, address));
            if (candidate != live) reject(() => RamResetPlan.RequireExclusiveDisk([candidate], created, 3, address));
        }
        foreach (var replacement in new[] { live with { ResourceId = Guid.NewGuid() }, live with { BootEpoch = Guid.NewGuid() },
            live with { CreationGeneration = 8 }, live with { Slot = 1 }, live with { SectorBytes = 4096 } })
        {
            try { RamResetPlan.RequireExclusiveDisk([replacement], created, 3, address); throw new Exception("Accepted a replaced reset fixture."); }
            catch (IOException) { }
        }
        reject(() => RamResetPlan.RequireExclusiveDisk([live], created, 3, address[..7]));
        foreach (var index in new[] { 0, 4, 5, 6, 7 })
        {
            var changed = address.ToArray(); changed[index]++;
            reject(() => RamResetPlan.RequireExclusiveDisk([live], created, 3, changed));
        }

        // Geometry: four writers per provider worker (at most 16 workers), every slot a whole 1 MiB inside the disk,
        // clear of its first and last MiB.
        check(RamResetPlan.Writers(0) == 4 && RamResetPlan.Writers(1) == 4 && RamResetPlan.Writers(4) == 16 &&
            RamResetPlan.Writers(16) == 64 && RamResetPlan.Writers(128) == 64, "four writers per worker, one worker per processor up to 16");
        var last = RamResetPlan.Writers(int.MaxValue) - 1;
        check(RamResetPlan.SlotOffset(0) == 1 << 20 && RamResetPlan.SlotOffset(last) + RamResetPlan.SlotBytes <= (long)RamResetPlan.CapacityBytes - (1 << 20) &&
            Enumerable.Range(0, last + 1).Select(RamResetPlan.SlotOffset).Distinct().Count() == last + 1 &&
            RamResetPlan.SlotBytes == 1 << 20 && RamResetPlan.SlotBytes > 128 * 1024 && RamResetPlan.CapacityBytes % (1 << 20) == 0 &&
            RamResetPlan.CapacityBytes % RamResetPlan.SectorBytes == 0,
            "every writer's 1 MiB slot is distinct, above the provider's 128 KiB worker minimum and clear of the first and last MiB");
        foreach (var slot in new[] { -1, (int)(RamResetPlan.CapacityBytes >> 20) - 2 })
        {
            try { RamResetPlan.SlotOffset(slot); throw new Exception("Accepted a slot outside the guarded disk."); }
            catch (ArgumentOutOfRangeException) { }
        }

        // Reset controls: the documented codes (CTL_CODE(IOCTL_STORAGE_BASE, 0x400/0x405, METHOD_BUFFERED, FILE_READ_ACCESS))
        // and request layouts, reset bus first.
        static uint Code(uint function) => (0x2Du << 16) | (1u << 14) | (function << 2);
        check(RamResetPlan.Code(RamResetControl.StorageResetBus) == Code(0x400) && RamResetPlan.Code(RamResetControl.BreakReservation) == Code(0x405) &&
            RamResetPlan.Controls.SequenceEqual([RamResetControl.StorageResetBus, RamResetControl.BreakReservation]) &&
            RamResetPlan.Tag(RamResetControl.StorageResetBus) is not (RamResetPlan.ControlTag or RamResetPlan.AfterTag) &&
            RamResetPlan.Tag(RamResetControl.BreakReservation) is not (RamResetPlan.ControlTag or RamResetPlan.AfterTag) &&
            RamResetPlan.Tag(RamResetControl.StorageResetBus) != RamResetPlan.Tag(RamResetControl.BreakReservation),
            "IOCTL_STORAGE_RESET_BUS then IOCTL_STORAGE_BREAK_RESERVATION, each phase with its own pattern tag");
        var bus = RamResetPlan.Request(RamResetControl.StorageResetBus, 2, 0, 7);
        var reservation = RamResetPlan.Request(RamResetControl.BreakReservation, 2, 3, 7);
        check(bus.SequenceEqual(new byte[] { 2 }) && reservation.Length == 8 && BinaryPrimitives.ReadUInt32LittleEndian(reservation) == 8 &&
            reservation[4] == 0 && reservation[5] == 2 && reservation[6] == 3 && reservation[7] == 7,
            "STORAGE_BUS_RESET_REQUEST carries the path; STORAGE_BREAK_RESERVATION_REQUEST its length and the disk's address");

        // Byte oracle: every word names its tag, slot, generation and index, so a stale or misplaced write is named.
        var expected = new byte[RamResetPlan.SlotBytes]; var older = new byte[RamResetPlan.SlotBytes]; var other = new byte[RamResetPlan.SlotBytes];
        RamResetPlan.Fill(expected, 2, 5, 42); RamResetPlan.Fill(older, 2, 5, 41); RamResetPlan.Fill(other, 2, 6, 42);
        var words = Enumerable.Range(0, RamResetPlan.SlotBytes / 8).Select(i => BinaryPrimitives.ReadUInt64LittleEndian(expected.AsSpan(i * 8))).ToArray();
        check(words.Distinct().Count() == words.Length && words[0] == RamResetPlan.Word(2, 5, 42, 0) &&
            RamResetPlan.Mismatch(expected, expected.ToArray()) is null &&
            RamResetPlan.Mismatch(expected, older) is { } stale && stale.Contains("generation 41") && stale.Contains("generation 42") &&
            RamResetPlan.Mismatch(expected, other) is { } misplaced && misplaced.Contains("slot 6") &&
            RamResetPlan.Mismatch(expected, expected.AsSpan(0, 4096)) is not null,
            "the byte oracle detects an older generation, another slot's data and a short read, and names them");
        var torn = expected.ToArray(); torn[RamResetPlan.SlotBytes - 1] ^= 1;
        check(RamResetPlan.Mismatch(expected, torn) is { } tail && tail.Contains($"byte {RamResetPlan.SlotBytes - 1}"), "a change in the last byte is found");
        foreach (var bad in new Action[]
        {
            () => RamResetPlan.Fill(expected, 2, 5, 0), () => RamResetPlan.Fill(expected, 2, 5, 0x1000000),
            () => RamResetPlan.Fill(expected, 0, 5, 1), () => RamResetPlan.Fill(new byte[4096], 2, 5, 1)
        })
        {
            try { bad(); throw new Exception("Accepted an invalid RAM reset pattern."); }
            catch (ArgumentException) { }
        }

        var armed = new RamResetProbe(RamResetState.Armed, 0, 0, 4, 0, 0);
        var held = armed with { State = RamResetState.Held, ActiveWrites = 1, Outstanding = 1 };
        var inspect = held with { State = RamResetState.Inspect, Interrupted = 1, Epoch = 6 };
        var finished = inspect with { State = RamResetState.Released, ActiveWrites = 0, Outstanding = 0 };
        var probe = new RamResetOverlap(armed, held, held with { Epoch = 6 }, inspect, finished,
            new(0, 0, 0, 0), new(132 * 1024, 0, 2, 0), new(260 * 1024, 0, 3, 0), null);
        check(RamResetPlan.OverlapCheck(probe).Result == "PASS", "worker cancellation and separate retry");
        foreach (var bad in new[] { probe with { BeforeRelease = held }, probe with { Mismatch = "old bytes" },
            probe with { Inspect = finished }, probe with { AtInspection = probe.After }, probe with { After = probe.AtInspection },
            probe with { Finished = finished with { Outstanding = 1 } }, probe with { Inspect = inspect with { Interrupted = 0 } } })
            check(RamResetPlan.OverlapCheck(bad).Result == "FAIL", "worker reset requires ordering, counters, bytes and balanced ownership");
        var wire = new byte[40];
        wire[0] = 6; wire[4] = 1; wire[8] = 1; wire[16] = 6; wire[32] = 1;
        check(RamResetProbe.Decode(wire) == inspect, "reset probe wire layout");
        reject(() => RamResetProbe.Decode(wire[..39]));
        foreach (var offset in new[] { 0, 7, 11, 12, 23, 31, 39 })
        {
            var broken = wire.ToArray(); broken[offset] = 255;
            reject(() => RamResetProbe.Decode(broken));
        }

        // Witness arithmetic: the provider counts admitted write bytes, so resent requests show as bytes above the
        // written ones; the control phase must show none.
        const ulong mib = 1 << 20;
        RamResetPhase Phase(string name, RamResetControl? kind, long writes, ulong bytes, ulong? requests = null, ulong errors = 0,
            int accepted = 4, string? failure = null) =>
            new(name, kind, 16, writes, 3, kind is null ? 0 : 4, kind is null ? 0 : accepted,
                kind is null || accepted == 4 ? [] : [.. Enumerable.Repeat(1, 4 - accepted)], kind is null ? [] : [1.5, 2.5, 3, 4],
                new(1000 * mib, 7, requests is null ? null : 1000, 0), new(1000 * mib + bytes, 7 + errors, requests is null ? null : 1000 + requests, (long)(bytes / mib) - writes), failure);
        var control = Phase("control", null, 100, 100 * mib, 100);
        var resetBus = Phase("storage-reset-bus", RamResetControl.StorageResetBus, 200, 203 * mib, 203);
        var breakReservation = Phase("break-reservation", RamResetControl.BreakReservation, 150, 150 * mib, 150);
        check(RamResetPlan.ResetCompletedBytes(control) == 0 && RamResetPlan.ResetCompletedBytes(resetBus) == 3 * mib &&
            RamResetPlan.ResetCompletedRequests(resetBus, control) == 3 && RamResetPlan.ResetCompletedRequests(breakReservation, control) == 0 &&
            RamResetPlan.ResetCompletedRequests(resetBus, control with { After = control.After with { WriteRequests = 1150 } }) is null &&
            RamResetPlan.ResetCompletedRequests(Phase("storage-reset-bus", RamResetControl.StorageResetBus, 200, 203 * mib), control) is null,
            "resent bytes and requests are the admitted surplus; unknown without statistics or a whole number of requests per write");
        reject(() => RamResetPlan.ResetCompletedBytes(resetBus with { After = resetBus.After with { WriteBytes = 1000 * mib + 199 * mib } }));
        reject(() => RamResetPlan.ResetCompletedBytes(resetBus with { After = resetBus.After with { Errors = 8 } }));
        reject(() => RamResetPlan.ResetCompletedBytes(resetBus with { After = resetBus.After with { WriteBytes = 999 * mib } }));

        // Verdicts.
        check(RamResetPlan.ControlCheck(control) is { Result: "PASS", Name: "ram-reset/control" } &&
            RamResetPlan.ControlCheck(control with { After = control.After with { WriteBytes = control.After.WriteBytes + mib } }).Result == "FAIL" &&
            RamResetPlan.ControlCheck(control with { Writes = 0, After = control.Before }).Result == "FAIL" &&
            RamResetPlan.ControlCheck(control with { Failure = "slot 3: generation 9: mismatch" }) is { Result: "FAIL", Detail: "slot 3: generation 9: mismatch" },
            "the control phase requires completed, verified writes and exactly the written bytes");
        check(RamResetPlan.ResetsCheck([resetBus, breakReservation], control) is { Result: "PASS", Name: "ram-reset/resets-under-load" } passed &&
            passed.Detail.Contains("3145728 write bytes (3 requests) above completed writes") &&
            RamResetPlan.ResetsCheck([resetBus with { ResetsAccepted = 0 }, breakReservation], control).Result == "PASS" &&
            RamResetPlan.ResetsCheck([Phase("storage-reset-bus", RamResetControl.StorageResetBus, 200, 200 * mib, accepted: 0),
                Phase("break-reservation", RamResetControl.BreakReservation, 150, 150 * mib, accepted: 0)], control) is { Result: "FAIL" } refused &&
            refused.Detail.Contains("refused every reset control") &&
            RamResetPlan.ResetsCheck([resetBus with { Failure = "slot 1: write of generation 3 failed (Win32 1117)" }, breakReservation], control).Result == "FAIL" &&
            RamResetPlan.ResetsCheck([breakReservation, resetBus], control).Result == "FAIL" &&
            RamResetPlan.ResetsCheck([resetBus], control).Result == "FAIL" &&
            RamResetPlan.ResetsCheck([resetBus with { After = resetBus.After with { Errors = 9 } }, breakReservation], control).Result == "FAIL",
            "reset phases require every write verified, consistent counters and at least one accepted reset, in order");
        check(RamResetPlan.QueuedWritesCheck([resetBus, breakReservation]) is { Result: "PASS", Name: "ram-reset/queued-writes-reset" } witness &&
            witness.Detail.Contains("storage-reset-bus") && !witness.Detail.Contains("break-reservation") &&
            RamResetPlan.QueuedWritesCheck([resetBus with { After = resetBus.After with { WriteBytes = 1200 * mib, Detached = 0 } }, breakReservation]) is
                { Result: "FAIL" } unexercised && unexercised.Detail.Contains("not exercised"),
            "the witness passes only when a reset completed queued writes (an older provider, which leaves them to its workers, fails)");

        var complete = RamResetPlan.CheckNames.Select(name => new CheckResult(name, "PASS", "fixture")).ToArray();
        RamResetPlan.ValidateChecks(complete);
        check(RamResetPlan.CheckNames.SequenceEqual(["ram-reset/executing-write", "ram-reset/control", "ram-reset/resets-under-load", "ram-reset/queued-writes-reset",
            "ram-reset/after-reset", "ram-reset/teardown"]), "six checks in order");
        foreach (var broken in new[]
        {
            complete[..^1], Enumerable.Reverse(complete).ToArray(), complete.Append(complete[0]).ToArray(),
            complete.Select(c => c.Name.EndsWith("/queued-writes-reset", StringComparison.Ordinal) ? c with { Result = "FAIL" } : c).ToArray(),
            complete.Select(c => c.Name.EndsWith("/resets-under-load", StringComparison.Ordinal) ? c with { Result = "SKIP" } : c).ToArray()
        })
            reject(() => RamResetPlan.ValidateChecks(broken));
    }
}
