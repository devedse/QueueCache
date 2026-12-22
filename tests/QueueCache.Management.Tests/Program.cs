using System.Buffers.Binary;
using QueueCache.Developer.Verification;
using QueueCache.Management;
using QueueCache.Operations;

if (OperatingSystem.IsWindows() && args.Length == 4 && args[0] == "--fake-verification" && args[2] == "--verification-worker")
{
    Environment.ExitCode = await VerificationRunnerTests.FakeWorkerAsync(args[1], args[3]);
    return;
}

// Isolated fake child for runner contract tests; never opens a disk/driver.
if (args.Length > 0 && args[0] == "--runner-child")
{
    if (args[1] == "hang")
        await Task.Delay(Timeout.Infinite);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(args.Skip(1)));
    Console.Error.WriteLine("captured stderr");
    return;
}
if (OperatingSystem.IsWindows()) await VerificationRunnerTests.RunAsync();
CacheExerciseTests.Run();
TelemetryRecorderTests.Run();
await ManagedDiskTests.RunAsync();
ManagedLifecycleTests.Run();

// Dependency-free protocol regression checks. No driver or disk writes required.
var perfWire = new byte[CachePerformance.WireSize];
BinaryPrimitives.WriteUInt32LittleEndian(perfWire, 5);
BinaryPrimitives.WriteUInt32LittleEndian(perfWire.AsSpan(4), CachePerformance.WireSize);
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(8), 10_000_000);
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(8 + 8 * 8), 2);
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(8 + 8 * 50), 101);
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(8 + 8 * 51), 102);
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(8 + 8 * 52), 103);
var perf = CachePerformance.Decode(perfWire);
Check(perf.PhaseName == "Waiting for write capacity" && perf.Milliseconds(10_000) == 1, "performance wire phase and QPC conversion");
Check(perf.DrainSelectionTicks == 101 && perf.DrainCopyTicks == 102 && perf.DrainRetirementTicks == 103, "performance v3 drain phase timings");
for (var i = 0; i < 10; i++) BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(432 + i * 8), (ulong)(201 + i));
var batchPerf = CachePerformance.Decode(perfWire);
Check(batchPerf.DrainEndLimit == 201 && batchPerf.DrainEndGap == 202 && batchPerf.DrainEndInFlight == 203 &&
    batchPerf.DrainEndFilling == 204 && batchPerf.DrainEndPartial == 205 && batchPerf.DrainEndFence == 206 &&
    batchPerf.DrainPartialAnchor == 207 && batchPerf.DrainSizeSmall == 208 && batchPerf.DrainSizeMedium == 209 &&
    batchPerf.DrainSizeLarge == 210, "performance v4 batch reasons and size buckets retain their wire offsets");
var v4PerfWire = perfWire[..CachePerformance.V4WireSize];
BinaryPrimitives.WriteUInt32LittleEndian(v4PerfWire, 4);
BinaryPrimitives.WriteUInt32LittleEndian(v4PerfWire.AsSpan(4), CachePerformance.V4WireSize);
Check(CachePerformance.Decode(v4PerfWire).DrainGatherPolicy is null && CachePerformance.Decode(v4PerfWire).DrainEndGap == 202,
    "V4 callers retain batch counters and distinguish unavailable gather diagnostics");
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(512), 1);
for (var i = 1; i < 13; i++) BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(512 + i * 8), (ulong)(300 + i));
var gatherPerf = CachePerformance.Decode(perfWire);
Check(gatherPerf.DrainGatherPolicy == 1 && gatherPerf.DrainGapCleanFull == 301 && gatherPerf.DrainGapAbsent == 303 &&
    gatherPerf.DrainBackLimit == 304 && gatherPerf.DrainBackAligned == 311 && gatherPerf.DrainGapFilling == 312, "V5 gather/gap/backward counters preserve offsets");
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(512), 2);
Reject(() => CachePerformance.Decode(perfWire), "reject unsupported gather policy");
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(512), 0);
var v3PerfWire = perfWire[..CachePerformance.V3WireSize];
BinaryPrimitives.WriteUInt32LittleEndian(v3PerfWire, 3);
BinaryPrimitives.WriteUInt32LittleEndian(v3PerfWire.AsSpan(4), CachePerformance.V3WireSize);
Check(CachePerformance.Decode(v3PerfWire).DrainEndGap is null && CachePerformance.Decode(v3PerfWire).DrainRetirementTicks == 103,
    "older drivers distinguish unavailable batch evidence from a measured zero");
var v2PerfWire = perfWire[..CachePerformance.V2WireSize];
BinaryPrimitives.WriteUInt32LittleEndian(v2PerfWire, 2);
BinaryPrimitives.WriteUInt32LittleEndian(v2PerfWire.AsSpan(4), CachePerformance.V2WireSize);
Check(CachePerformance.Decode(v2PerfWire).DrainSelectionTicks == 0, "performance v2 compatibility defaults drain phase timings");
var legacyPerfWire = perfWire[..CachePerformance.LegacyWireSize];
BinaryPrimitives.WriteUInt32LittleEndian(legacyPerfWire, 1);
BinaryPrimitives.WriteUInt32LittleEndian(legacyPerfWire.AsSpan(4), CachePerformance.LegacyWireSize);
Check(CachePerformance.Decode(legacyPerfWire).ServiceReadCalls == 0, "performance v1 compatibility defaults appended counters");
Reject(() => CachePerformance.Decode(perfWire[..^1]), "reject truncated performance response");
BinaryPrimitives.WriteUInt64LittleEndian(perfWire.AsSpan(8), 0);
Reject(() => CachePerformance.Decode(perfWire), "reject zero performance frequency");
var data = new byte[184];
BinaryPrimitives.WriteUInt32LittleEndian(data, 184);
data[4] = 1;
BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), unchecked((int)0xC000009A));
BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), 200L << 30);
BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(104), 9L << 30);
BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(136), 3L << 30);
BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(152), 2);
BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(176), 4L << 30);
var s = CacheStatistics.Decode(data);
var alphaDefault = new CacheConfiguration();
alphaDefault.Validate(true);
Check(alphaDefault.Preset == CachePreset.Fast && alphaDefault.Enabled && alphaDefault.Options == new CacheOptions(
    Drain: DrainAlgorithm.Eager, LowPercent: 40, HighPercent: 80, MaxDirtyAgeMs: 5000,
    IdleMs: 250, BatchKiB: 2048, Parallelism: 8), "new task uses explicit Fast/Eager defaults (2048 KiB x 8 drain since plan 164; Idle 1024 KiB x 4 from plan 125)");
foreach (var allocation in Enum.GetValues<CacheAllocation>())
    foreach (var algorithm in Enum.GetValues<DrainAlgorithm>())
        foreach (var share in new[] { 0, 50, 100 })
        {
            var options = new CacheOptions(allocation, share, Drain: algorithm, Parallelism: 4);
            Check(CacheOptions.Decode(options.Encode()) == options, "policy wire roundtrip");
        }
Reject(() => new CacheOptions(WritePercent: 101).Validate(), "invalid share");
Reject(() => new CacheOptions(LowPercent: 90, HighPercent: 80).Validate(), "inverted watermarks");
Reject(() => new CacheOptions(BatchKiB: 7).Validate(), "unaligned batch");
Check(CacheOptions.Decode(new CacheOptions(Drain: DrainAlgorithm.Idle, BatchKiB: 1024, Parallelism: 4).Encode()) ==
    new CacheOptions(Drain: DrainAlgorithm.Idle, BatchKiB: 1024, Parallelism: 4), "earlier Idle 1 MiB / four-drainer default wire roundtrip");
Reject(() => new CacheOptions(Parallelism: 9).Validate(), "unbounded parallelism");
Reject(() => new CacheOptions(BatchKiB: 2052).Validate(), "batch above the 2 MiB ceiling");
Reject(() => new CacheOptions(MaxDirtyAgeMs: 0).Validate(), "invalid age");
var deferredHour = new CacheOptions(Drain: DrainAlgorithm.Deferred, MaxDirtyAgeMs: 3600000);
Check(CacheOptions.Decode(deferredHour.Encode()) == deferredHour, "deferred one-hour wire roundtrip");
Reject(() => new CacheOptions(MaxDirtyAgeMs: 3600001).Validate(), "age above one hour");
var rw = new byte[WriteCacheState.ReadWriteWireSize];
BinaryPrimitives.WriteUInt32LittleEndian(rw, 3);
BinaryPrimitives.WriteUInt32LittleEndian(rw.AsSpan(4), 288);
BinaryPrimitives.WriteUInt32LittleEndian(rw.AsSpan(8), 256 | 512 | 1);
BinaryPrimitives.WriteUInt64LittleEndian(rw.AsSpan(24), 8192UL << 20);
BinaryPrimitives.WriteUInt64LittleEndian(rw.AsSpan(32), 8192UL << 20);
BinaryPrimitives.WriteUInt64LittleEndian(rw.AsSpan(56), 8000UL << 20);
new CacheOptions().Encode().CopyTo(rw, 160);
BinaryPrimitives.WriteUInt64LittleEndian(rw.AsSpan(264), 42);
var confirmed = WriteCacheState.DecodeReadWrite(rw);
Check(confirmed.Operational && confirmed.RuntimeStatus == "Active", "live routing plus allocation confirms Active");
Check(!(confirmed with { Flags = 257 }).Operational, "enabled without routing cannot report Active");
Check(!(confirmed with { ReservedBytes = 0 }).Operational, "enabled without RAM cannot report Active");
Check(!(confirmed with { LastError = -1 }).Operational, "enabled but faulted cannot report Active");
Check((confirmed with { Flags = 256 | 512 }).RuntimeStatus == "Paused" &&
      (confirmed with { Flags = 256 | 512, DirtyBytes = 4096 }).RuntimeStatus == "Paused, writes pending" &&
      (confirmed with { Flags = 256 | 512 | 2, LastError = -1, DirtyBytes = 0 }).RuntimeStatus == "Faulted",
    "a disabled cache that still holds writes is not reported as an empty pause; a faulted one with nothing in RAM is Faulted");
Check(CacheConfiguration.FromState(confirmed).Options == confirmed.Options, "pause/resume preserves policies");
Reject(() => WriteCacheState.DecodeReadWrite(rw.AsSpan(0, 287)), "short read/write state");
BinaryPrimitives.WriteUInt64LittleEndian(rw.AsSpan(208), 9000UL << 20);
Reject(() => WriteCacheState.DecodeReadWrite(rw), "clean plus dirty exceeds payload");
new CacheConfiguration(64, CachePreset.Strict).Validate(false);
Reject(() => new CacheConfiguration().Validate(false), "fast preset requires risk acceptance");
Reject(() => new CacheConfiguration(0).Validate(true), "zero configuration budget");
new CacheConfiguration(8192).Validate(true);
Reject(() => new CacheConfiguration(131073).Validate(true), "oversized configuration budget");
Reject(() => new CacheConfiguration(64, (CachePreset)99).Validate(true), "unknown preset");
new CacheConfiguration(64) { WriteOrdering = true }.Validate(true);
// A disk image's stored cache keeps its write ordering when a change does not name it ("qcache disk cache --budget-mib").
var storedOrdering = new CacheConfiguration(64) { WriteOrdering = true };
Check(new CacheConfiguration(128).KeepingWriteOrdering(storedOrdering) is { BudgetMiB: 128, WriteOrdering: true } &&
    new CacheConfiguration(128) { WriteOrdering = false }.KeepingWriteOrdering(storedOrdering).WriteOrdering == false &&
    new CacheConfiguration(128, CachePreset.Strict).KeepingWriteOrdering(storedOrdering).WriteOrdering is null &&
    new CacheConfiguration(128).KeepingWriteOrdering(null).WriteOrdering is null, "an unnamed write-ordering choice keeps the stored one");
new CacheConfiguration(64, CachePreset.Strict) { WriteOrdering = false }.Validate(false);
Reject(() => new CacheConfiguration(64, CachePreset.Strict) { WriteOrdering = true }.Validate(false), "write ordering is Fast-only");
Check(CacheConfiguration.FromState(confirmed).WriteOrdering is null, "a configuration rebuilt from state alone keeps the driver's ordering");
Check(MemoryBudget.RequiredSystemHeadroom(8UL << 30) == 2UL << 30, "8 GiB host keeps 2 GiB application/OS headroom");
Check(MemoryBudget.RequiredSystemHeadroom(32UL << 30) == 8UL << 30, "larger host keeps 25% application/OS headroom");
const string volumeGuid = "{0e0c7f9e-1c1b-4c7e-8d7a-1f9f2a3b4c5d}";
var profile = new SavedConfiguration(2, "Q:", "test-device-identity", 150L << 30, new(), true, volumeGuid);
var existingProfile = profile with
{
    Configuration = new CacheConfiguration(2048, CachePreset.Strict, false) { Options = new(Drain: DrainAlgorithm.Eager, Parallelism: 4) },
    VolatileFlushAccepted = false
};
var existingJson = System.Text.Json.JsonSerializer.Serialize(existingProfile);
var existingRoundTrip = System.Text.Json.JsonSerializer.Deserialize<SavedConfiguration>(existingJson)!;
existingRoundTrip.Validate();
Check(existingRoundTrip == existingProfile && existingRoundTrip.Configuration.Options.Drain == DrainAlgorithm.Eager,
    "saved Strict/Eager profile survives new defaults exactly");
var orderedProfile = profile with { Configuration = new CacheConfiguration(2048) { WriteOrdering = true } };
var orderedRoundTrip = System.Text.Json.JsonSerializer.Deserialize<SavedConfiguration>(System.Text.Json.JsonSerializer.Serialize(orderedProfile))!;
orderedRoundTrip.Validate();
Check(orderedRoundTrip == orderedProfile && orderedRoundTrip.Configuration.WriteOrdering == true &&
    System.Text.Json.JsonSerializer.Deserialize<SavedConfiguration>(existingJson)!.Configuration.WriteOrdering is null,
    "a saved profile keeps write ordering; an older profile without it leaves the mode unchanged");
var diskLabel = new DiskDescription(1, "Test disk", 200L << 30, "test", ["Q:"], false, false).Display;
var ejectableDisk = new DiskDescription(3, "Removable", 8L << 30, "test-removable", ["R:"], false, false, PartitionCount: 1);
Check(DiskEjection.SafetyReason(ejectableDisk) is null, "one unprotected lettered partition is eligible for an eject capability check");
Check(DiskEjection.SafetyReason(ejectableDisk with { IsPaging = true }) is not null, "paging disk cannot be ejected");
Check(DiskEjection.SafetyReason(ejectableDisk with { IsBoot = true }) is not null, "boot disk cannot be ejected");
Check(DiskEjection.SafetyReason(ejectableDisk with { PartitionCount = 2 }) is not null, "unlettered partition cannot be silently omitted from eject preparation");
Check(DiskEjection.SafetyReason(ejectableDisk with { Volumes = ["R:", "R:"], PartitionCount = 2 }) is not null, "duplicate volume cannot be counted twice");
var ejectVolume = new VolumeDescription("R:", "test", "NTFS", 1L << 30,
    @"\\?\Volume{00000000-0000-0000-0000-000000000001}\", 3, "disk", "test-removable", 8L << 30, false, false, false);
Check(DiskEjection.SameMountedVolume(ejectVolume, ejectVolume), "rollback recognizes unchanged mounted volume");
Check(!DiskEjection.SameMountedVolume(ejectVolume, ejectVolume with { Volume = "S:" }), "rollback refuses a reassigned drive letter");
Check(!DiskEjection.SameMountedVolume(ejectVolume, ejectVolume with { DiskNumber = 4 }), "rollback refuses a remapped disk");
Check(!DiskEjection.SameMountedVolume(ejectVolume, ejectVolume with { VolumePath = @"\\?\Volume{00000000-0000-0000-0000-000000000002}\" }), "rollback refuses a replacement volume");
var confirmedEject = new DiskEjectPreview(3, "test-removable", "disk", ["R:"], true, null,
    8L << 30, new Dictionary<string, string> { ["R:"] = ejectVolume.VolumeId }, "test-removable", ["test-removable"]);
DiskEjection.ValidatePreview(confirmedEject, confirmedEject with
{
    Instance = "TEST-REMOVABLE", Volumes = ["r:"], VolumeIds = new Dictionary<string, string> { ["r:"] = ejectVolume.VolumeId.ToUpperInvariant() }
});
foreach (var changed in new[]
{
    confirmedEject with { DiskNumber = 4 }, confirmedEject with { Instance = "other-disk" },
    confirmedEject with { DiskBytes = 16L << 30 }, confirmedEject with { Volumes = ["R:", "S:"] },
    confirmedEject with { RemovalInstance = "shared-controller" }, confirmedEject with { RemovalMembers = ["test-removable", "other-disk"] },
    confirmedEject with { VolumeIds = null }, confirmedEject with { VolumeIds = new Dictionary<string, string>() },
    confirmedEject with { VolumeIds = new Dictionary<string, string> { ["R:"] = "{00000000-0000-0000-0000-000000000002}" } }
})
    RejectIo(() => DiskEjection.ValidatePreview(confirmedEject, changed), "eject refuses changed confirmation identity");
Check(DeviceRemovalScope.IsDedicatedAdapter("{4d36e97b-e325-11ce-bfc1-08002be10318}", 6, ["DISK-A"], "disk-a"),
    "one ejectable storage adapter child is bound to its disk");
Check(!DeviceRemovalScope.IsDedicatedAdapter("{4d36e97b-e325-11ce-bfc1-08002be10318}", 6, ["disk-a", "disk-b"], "disk-a") &&
      !DeviceRemovalScope.IsDedicatedAdapter("bridge-class", 6, ["disk-a"], "disk-a") &&
      !DeviceRemovalScope.IsDedicatedAdapter("{4d36e97b-e325-11ce-bfc1-08002be10318}", 4, ["disk-a"], "disk-a"),
    "a shared adapter, bridge or non-ejectable parent is never selected");
DeviceRemovalScope.ValidateRelations(new HashSet<string>(["disk-a", "adapter-a"], StringComparer.OrdinalIgnoreCase), ["DISK-A"]);
try
{
    DeviceRemovalScope.ValidateRelations(new HashSet<string>(["disk-a", "adapter-a"], StringComparer.OrdinalIgnoreCase), ["disk-b"]);
    throw new Exception("Unrelated removal relation was accepted.");
}
catch (NotSupportedException) { }
DeviceRemovalScope.ValidateVolumeExtent(3, 8589934592, (3, 17408, 16759808));
foreach (var extent in new[] { (2, 17408L, 16759808L), (3, -1L, 1L), (3, 0L, 0L), (3, 8589934591L, 2L), (3, 1L, long.MaxValue) })
{
    try { DeviceRemovalScope.ValidateVolumeExtent(3, 8589934592, extent); throw new Exception("Unsafe related-volume extent accepted."); }
    catch (NotSupportedException) { }
}
var removalPending = new WriteCacheState(1, 0, 1UL << 30, 256UL << 20, 0, 8UL << 20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0) { Instance = 4 };
var removalDisabled = removalPending with { Flags = 0, DirtyBytes = 0 };
var lowerBefore = new CacheAttribution(0, 10, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
var lowerAfter = lowerBefore with { LowerWriteAttempts = 11, LowerFlushAttempts = 3 };
var preparedEject = new DiskEjectPreparation("R:", ejectVolume.VolumeId, removalPending, removalDisabled, lowerBefore, lowerAfter, true);
DiskRemovalEvidence.ValidatePreparation("R:", ejectVolume.VolumeId, 1L << 30, [preparedEject]);
RejectIo(() => DiskRemovalEvidence.ValidatePreparation("R:", ejectVolume.VolumeId, 1L << 30, null), "missing removal preparation is not evidence of durability");
foreach (var broken in new[]
{
    preparedEject with { BeforeLower = null }, preparedEject with { DisabledLower = null },
    preparedEject with { DisabledLower = lowerBefore },
    preparedEject with { DisabledLower = lowerAfter with { LowerFlushAttempts = 2 } },
    preparedEject with { DisabledLower = lowerAfter with { LowerWriteAttempts = 10 } },
    preparedEject with { DisabledLower = lowerAfter with { LowerFlushAttempts = 1 } },
    preparedEject with { VolumeId = "replacement" }, preparedEject with { FileSystemFlushed = false },
    preparedEject with { Before = removalPending with { DirtyBytes = 0 } },
    preparedEject with { Before = removalPending with { Instance = 0 } },
    preparedEject with { Disabled = removalDisabled with { Errors = 1 } },
    preparedEject with { Disabled = removalDisabled with { BudgetBytes = 0 } },
    preparedEject with { Disabled = removalDisabled with { Flags = 1 } },
    preparedEject with { Disabled = removalDisabled with { Instance = 5 } },
    preparedEject with { Disabled = removalDisabled with { DirtyBytes = 4096 } },
    preparedEject with { Disabled = removalDisabled with { InFlightBytes = 4096 } }
}) RejectIo(() => DiskRemovalEvidence.ValidatePreparation("R:", ejectVolume.VolumeId, 1L << 30, [broken]), "incomplete removal durability evidence is rejected");
if (OperatingSystem.IsWindows())
{
    var selected = new DiskTarget('R', 3, 1L << 30, "test-removable") { DiskBytes = 8L << 30, VolumeId = ejectVolume.VolumeId };
    CacheTasks.ValidateSelection(selected, ejectVolume);
    foreach (var replacement in new[]
    {
        selected with { Number = 4 }, selected with { Instance = "other-disk" },
        selected with { DiskBytes = 16L << 30 }, selected with { Bytes = 2L << 30 },
        selected with { VolumeId = "replacement-guid" }, selected with { Letter = 'S' }
    }) RejectIo(() => CacheTasks.ValidateSelection(replacement, ejectVolume), "desktop mutation rejects stale disk/volume selection");
}
var absentRelation = DeviceRemovalScope.DecodeRelations("disk-a", 4, 0x25, null);
Check(absentRelation.ConfigurationManagerResult == 0x25 && absentRelation.Devices is null,
    "optional absent relation preserves its API result without inventing a count");
Check(DeviceRemovalScope.DecodeRelations("disk-a", 4, 0, ['\0']).Devices is { Length: 0 }, "reported empty relations are distinct from absent properties");
RejectIo(() => DeviceRemovalScope.DecodeRelations("disk-a", 4, 0x0D, null), "missing device cannot be treated as an absent relation property");
RejectIo(() => DeviceRemovalScope.DecodeRelations("disk-a", 4, 0, null), "successful missing relation buffer is rejected");
Check(diskLabel.Contains("Q:") && diskLabel.Contains("PhysicalDrive1") && diskLabel.Contains("200 GiB"), "disk label contains volume, physical drive and human-readable capacity");
Check(new DiskDescription(0, "Boot", 100L << 30, "boot", ["C:"], true, true).Display.Contains("[boot/system]"), "boot disk is labelled, not hidden");
Check(new DiskDescription(0, "Paging", 100L << 30, "paging", ["C:"], false, false, true).Display.Contains("[paging]"), "paging disk is labelled, not hidden");
ActivationSafety.ValidateTarget(0);
ActivationSafety.ValidateTarget(1);
Reject(() => ActivationSafety.ValidateTarget(-1), "invalid usage-path count");
profile.Validate();
Reject(() => (profile with { Version = 1 }).Validate(), "unknown profile version");
Reject(() => (profile with { VolumeId = null! }).Validate(), "profile requires the volume GUID");
Reject(() => (profile with { VolumeId = "0e0c7f9e-1c1b-4c7e-8d7a-1f9f2a3b4c5d" }).Validate(), "volume GUID keeps its braces");
Reject(() => (profile with { Volume = @"Q:\folder" }).Validate(), "profile requires volume not path");
Reject(() => (profile with { Instance = "" }).Validate(), "profile requires disk identity");
Reject(() => (profile with { Bytes = 0 }).Validate(), "profile requires volume size");
Reject(() => (profile with { Configuration = null! }).Validate(), "profile requires configuration");
Reject(() => (profile with { VolatileFlushAccepted = false }).Validate(), "saved fast profile requires acknowledgement");
Check(profile.Matches(volumeGuid.ToUpperInvariant()) && !profile.Matches("{00000000-0000-0000-0000-000000000002}"), "a profile follows its volume GUID, not the letter");
profile.CheckIdentity("test-device-identity", volumeGuid, 150L << 30);
RejectIo(() => profile.CheckIdentity("test-device-identity", volumeGuid, 200L << 30), "restore refuses a changed volume size");
RejectIo(() => profile.CheckIdentity("test-device-identity", "{00000000-0000-0000-0000-000000000002}", 150L << 30), "restore refuses another volume");
RejectIo(() => profile.CheckIdentity("other-disk", volumeGuid, 150L << 30), "restore refuses another disk");
Check(VolumeIds.Parse(@"\\?\Volume{0E0C7F9E-1C1B-4C7E-8D7A-1F9F2A3B4C5D}\") == volumeGuid, "volume GUID parsed from the mount-manager name, lowercase");
foreach (var invalid in new[] { @"\\?\Volume{0e0c7f9e}\", @"\\.\Q:", @"\\?\Volume{0e0c7f9e-1c1b-4c7e-8d7a-1f9f2a3b4c5d}", "" })
    RejectIo(() => VolumeIds.Parse(invalid), "reject malformed volume name " + invalid);
// Native storage inventory: the derivations behind the volume list, the disk list and cache targets.
StorageVolume TestVolume(int n, string? letter, string fs, bool fixedDrive, params StorageExtent[] extents) =>
    new($@"\\?\Volume{{00000000-0000-0000-0000-00000000000{n}}}\", letter, "", fs, fixedDrive, extents);
var qVolume = new StorageVolume($@"\\?\Volume{volumeGuid}\", "Q:", "Games", "NTFS", true, [new(1, 1 << 20, 161061273600)]);
var rVolume = TestVolume(2, "R:", "", true, new StorageExtent(1, 161062322176, 53687091200));
var testDisk = new StorageDisk(1, "Test disk", 214748364800, "test", 2, false, false);
var inventory = VolumeCatalog.Validate(new StorageInventory([testDisk], [rVolume, qVolume], null, null, []).LetteredVolumes());
var windows = TestVolume(3, "C:", "NTFS", true, new StorageExtent(0, 101 << 20, 400L << 30));
var esp = TestVolume(4, null, "FAT32", true, new StorageExtent(0, 1 << 20, 100 << 20));
var machine = new StorageInventory([testDisk, new StorageDisk(0, "Boot disk", 500L << 30, "boot", 4, false, false)],
    [qVolume, rVolume, windows, esp, TestVolume(5, "E:", "UDF", false), TestVolume(6, "S:", "NTFS", true, new StorageExtent(1, 1L << 40, 1 << 30), new StorageExtent(0, 1L << 39, 1 << 30))],
    windows.Path.ToUpperInvariant(), esp.Path, [windows.Path, rVolume.Path]);
var lettered = machine.LetteredVolumes();
Check(string.Join(",", lettered.Select(v => v.Volume)) == "C:,Q:,R:", "the volume list keeps lettered fixed single-range volumes by letter, not CDs, spanned or unlettered volumes");
Check(lettered[0] is { IsBoot: true, IsSystem: false, IsPaging: true, DiskNumber: 0, DiskName: "Boot disk", Instance: "boot" } &&
    lettered[1] is { IsBoot: false, IsSystem: false, IsPaging: false, Bytes: 161061273600, DiskBytes: 214748364800 } && lettered[2].IsPaging,
    "a volume's role flags are its own: it holds Windows, is the system partition or holds a page file");
var diskList = machine.DiskList();
Check(diskList.Select(d => d.Number).SequenceEqual([0, 1]) && diskList[0] is { IsBoot: true, IsSystem: true, IsPaging: true, PartitionCount: 4 } &&
    diskList[0].Volumes.SequenceEqual(["C:"]) && diskList[1] is { IsBoot: false, IsSystem: false, IsPaging: true } &&
    diskList[1].Volumes.SequenceEqual(["Q:", "R:"]), "the disk list orders disks and their lettered volumes, with the roles of every volume on the disk");
Check(machine.DiskOf('q') is ({ Number: 1 }, false, false, true) && machine.DiskOf('C') is ({ Number: 0 }, true, true, true),
    "a cache target carries its disk's role flags");
RejectIo(() => machine.DiskOf('S'), "a cache target on more than one disk range is refused");
RejectIo(() => machine.DiskOf('Z'), "a cache target needs a mounted volume");
RejectIo(() => (machine with { Disks = [testDisk, testDisk] }).LetteredVolumes(), "a disk number listed twice is refused");
Check((machine with { Disks = [testDisk] }).LetteredVolumes().Select(v => v.Volume).SequenceEqual(["Q:", "R:"]), "a volume on an unlisted disk is left out");
var gptLayout = new byte[48 + 144 * 3];
BinaryPrimitives.WriteUInt32LittleEndian(gptLayout, 1);
BinaryPrimitives.WriteUInt32LittleEndian(gptLayout.AsSpan(4), 3);
new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b").TryWriteBytes(gptLayout.AsSpan(48 + 32));
new Guid("e3c9e316-0b5c-4db8-817d-f92df00215ae").TryWriteBytes(gptLayout.AsSpan(48 + 144 + 32));
new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7").TryWriteBytes(gptLayout.AsSpan(48 + 288 + 32));
var mbrLayout = new byte[48 + 144 * 4];
BinaryPrimitives.WriteUInt32LittleEndian(mbrLayout.AsSpan(4), 4);
mbrLayout[48 + 32] = 7;
mbrLayout[48 + 144 * 2 + 32] = 0x0c;
Check(StorageInventory.PartitionCount(gptLayout) == 2 && StorageInventory.PartitionCount(mbrLayout) == 2 && StorageInventory.PartitionCount(null) == 0 &&
    StorageInventory.PartitionCount(gptLayout[..^144]) == 1, "partition counts leave out the GPT reserved partition and unused MBR slots, and stay within the reply");
var extentReply = new byte[8 + 24 * 2];
BinaryPrimitives.WriteUInt32LittleEndian(extentReply, 2);
BinaryPrimitives.WriteInt32LittleEndian(extentReply.AsSpan(8), 3);
BinaryPrimitives.WriteInt64LittleEndian(extentReply.AsSpan(16), 1 << 20);
BinaryPrimitives.WriteInt64LittleEndian(extentReply.AsSpan(24), 5L << 30);
BinaryPrimitives.WriteInt32LittleEndian(extentReply.AsSpan(32), 4);
Check(StorageInventory.Extents(extentReply) is [{ Disk: 3, Start: 1 << 20, Length: 5L << 30 }, { Disk: 4 }] && StorageInventory.Extents(null).Count == 0 &&
    StorageInventory.Extents(extentReply[..32]).Count == 1, "volume disk extents are read within the reply");
Check(StorageInventory.PageFilePath(@"\??\C:\pagefile.sys") == @"C:\pagefile.sys" && StorageInventory.PageFilePath(@"D:\swapfile.sys") == @"D:\swapfile.sys",
    "kernel page file names become Win32 paths");
Check(StorageInventory.DosName(qVolume.Path) == $"Volume{volumeGuid}", "QueryDosDevice gets the volume GUID name");
Check(FileSystems.IsMounted("NTFS") && FileSystems.IsMounted("ReFS") && FileSystems.IsMounted("FAT32") && FileSystems.IsMounted("exFAT") &&
    !FileSystems.IsMounted("RAW") && !FileSystems.IsMounted("") && !FileSystems.IsMounted(null), "any mounted file system can be cached; RAW cannot");
Check(FileSystems.IsJournaled("NTFS") && FileSystems.IsJournaled("refs") && !FileSystems.IsJournaled("FAT32") && !FileSystems.IsJournaled("exFAT"),
    "FAT32 and exFAT are flagged as unjournaled");
Check(inventory.Count == 2 && inventory[0].VolumeId == volumeGuid && inventory[0].HasFileSystem && !inventory[1].HasFileSystem, "volume inventory keeps each volume on a shared disk");
Check(inventory[0].Display.Contains("Q: Games") && inventory[0].Display.Contains("disk 1") && inventory[1].Display.Contains("RAW"), "volume label names the volume, file system and disk");
var validVolume = inventory[0];
RejectIo(() => VolumeCatalog.Validate([validVolume with { Bytes = 300, DiskBytes = 200 }]), "a volume larger than its disk is refused");
RejectIo(() => VolumeCatalog.Validate([validVolume with { Volume = @"Q:\" }]), "a volume must be a letter");
RejectIo(() => VolumeCatalog.Validate([validVolume with { Instance = "" }]), "a volume needs its disk's device instance");
// The supported registration: topmost Volume-class filter, not on the disk class, every volume, no lab switches.
var registration = new FilterRegistration(true, true, ["volsnap", "qcachelab"], ["partmgr"], "unconfigured", 0);
Check(registration.Problems().Count == 0, "topmost volume registration is healthy");
Check((registration with { VolumeClassUpperFilters = ["qcachelab", "volsnap"] }).Problems().Count == 1, "a filter above QueueCache is reported");
Check((registration with { VolumeClassUpperFilters = ["volsnap", "qcachelab", "qcachelab"] }).Problems().Count == 1, "a duplicate registration is reported");
Check((registration with { DiskClassUpperFilters = ["partmgr", "qcachelab"] }).Problems().Count == 1, "a leftover disk-level registration is reported");
Check((registration with { AllVolumes = false }).Problems().Count == 1, "a single-volume lab restriction is reported");
// R9: without class coverage and without a driver key the driver loads but attaches to no volume; say so.
foreach (var unset in new[] { null, "" })
    Check((registration with { AllVolumes = false, RestrictedDriverKey = unset }).Problems().Single().Contains("attaches to no volume"),
        "a lab restriction without a driver key is reported as covering no volume");
Check(!(registration with { AllVolumes = false }).Problems().Single().Contains("no volume"), "a lab restriction to a named driver key covers that volume");
// R9: Configure's ERROR_NOT_READY means the volume was attached without its shutdown notification; other refusals
// (and ERROR_NOT_READY from Enable, a cache without memory) keep the generic text.
Check(CacheControlFailure.CachingUnavailable == 21, "QcCachingUnavailable (STATUS_DEVICE_NOT_READY) reaches management as ERROR_NOT_READY");
Check(CacheControlFailure.Message(WriteCacheAction.Configure, 21).StartsWith("QueueCache cannot cache this volume") &&
    CacheControlFailure.Message(WriteCacheAction.Configure, 21).Contains("restart Windows"), "caching unavailable on a volume names the cause and the remedy");
Check(CacheControlFailure.Message(WriteCacheAction.Enable, 21) == "Cache Enable failed. Inspect cache-status; dirty buffers may be retained." &&
    CacheControlFailure.Message(WriteCacheAction.Configure, 1450) == "Cache Configure failed. Inspect cache-status; dirty buffers may be retained.",
    "other control failures keep their text");
Check((registration with { DiagnosticMode = 8 }).Problems().Count == 1, "a lab diagnostic mode is reported");
// R12: the controls only a Lab build has, the Distribution state flag, and what a refused control means.
Check((uint)WriteCacheAction.LabDelay == 6 && (uint)WriteCacheAction.LabFault == 7 && (uint)WriteCacheAction.LabGate == 13 &&
    (uint)WriteCacheAction.LabResetFreeOrder == 15 && (uint)WriteCacheAction.LabTrimMode == 23 && (uint)WriteCacheAction.FlushOrder == 24,
    "lab-only control numbers stay the driver's reserved values (QcLabOnlyControl)");
var labOnly = new[] { WriteCacheAction.LabDelay, WriteCacheAction.LabFault, WriteCacheAction.LabGate, WriteCacheAction.LabResetFreeOrder };
foreach (var action in Enum.GetValues<WriteCacheAction>())
    foreach (var value in new ulong[] { 0, 1, 2, 3, 4, 7, 2000 })
    {
        var expected = labOnly.Contains(action) || action == WriteCacheAction.LabTrimMode && (value & 4) != 0 ||
            action == WriteCacheAction.FlushOrder && value == 2;
        Check(LabControls.Requires(action, value) == expected, $"{action} {value} needs a Lab build only as the driver says");
    }
Check(!LabControls.Requires(WriteCacheAction.FlushOrder, 1) && !LabControls.Requires(WriteCacheAction.LabTrimMode, 3) &&
    !LabControls.Requires(WriteCacheAction.LabCopyFlags, 15) && !LabControls.Requires(WriteCacheAction.LabMeasureLayout, 0),
    "write ordering, the default TRIM mode, tuning and observation work on both builds");
var labState = new WriteCacheState(256 | 512 | 4096, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
var distributionState = labState with { Flags = labState.Flags | LabControls.DistributionFlag };
Check(LabControls.DistributionFlag == 8192 && !labState.DistributionBuild && distributionState.DistributionBuild &&
    distributionState.RuntimeStatus == labState.RuntimeStatus, "QcStateDistribution reads as a Distribution build and changes no status");
var stateReads = 0;
bool Distribution() { stateReads++; return true; }
bool Lab() { stateReads++; return false; }
Check(LabControls.Resolve(WriteCacheAction.LabFault, 8, 50, Distribution) == LabControls.Outcome.Unavailable &&
    LabControls.Resolve(WriteCacheAction.LabDelay, 100, 50, Distribution) == LabControls.Outcome.Unavailable &&
    LabControls.Resolve(WriteCacheAction.LabGate, 1, 50, Distribution) == LabControls.Outcome.Unavailable &&
    LabControls.Resolve(WriteCacheAction.LabResetFreeOrder, 0, 50, Distribution) == LabControls.Outcome.Unavailable &&
    LabControls.Resolve(WriteCacheAction.LabTrimMode, 7, 50, Distribution) == LabControls.Outcome.Unavailable &&
    LabControls.Resolve(WriteCacheAction.FlushOrder, 2, 50, Distribution) == LabControls.Outcome.Unavailable,
    "a Distribution build's refusal of a lab hook is reported as unavailable, not as a driver error");
Check(LabControls.Resolve(WriteCacheAction.LabDelay, 0, 50, Distribution) == LabControls.Outcome.AlreadyClear &&
    LabControls.Resolve(WriteCacheAction.LabFault, 0, 50, Distribution) == LabControls.Outcome.AlreadyClear &&
    LabControls.Resolve(WriteCacheAction.LabGate, 0, 50, Distribution) == LabControls.Outcome.AlreadyClear,
    "clearing a delay, fault or gate on a Distribution build is already done");
Check(LabControls.Resolve(WriteCacheAction.FlushOrder, 2, 50, Lab) == LabControls.Outcome.Failed &&
    LabControls.Resolve(WriteCacheAction.LabFault, 0, 50, Lab) == LabControls.Outcome.Failed && stateReads == 11,
    "a Lab driver's own refusal (forced-unit-access ordering without write-through) stays an ordinary failure");
Check(LabControls.Resolve(WriteCacheAction.LabFault, 8, 87, Distribution) == LabControls.Outcome.Failed &&
    LabControls.Resolve(WriteCacheAction.Configure, 0, 50, Distribution) == LabControls.Outcome.Failed &&
    LabControls.Resolve(WriteCacheAction.FlushOrder, 1, 50, Distribution) == LabControls.Outcome.Failed &&
    LabControls.Resolve(WriteCacheAction.LabTrimMode, 3, 50, Distribution) == LabControls.Outcome.Failed && stateReads == 11,
    "other errors and supported controls never read the state and keep their failure");
var unavailable = new LabControlsUnavailableException(LabControls.Describe(WriteCacheAction.FlushOrder));
Check(unavailable is NotSupportedException && !typeof(System.ComponentModel.Win32Exception).IsAssignableFrom(unavailable.GetType()) &&
    unavailable.Message.StartsWith("Lab controls are not available in this Distribution build of the QueueCache driver") &&
    unavailable.Message.Contains("lab-flush-order 2") && LabControls.Describe(WriteCacheAction.LabFault) == "LabFault" &&
    LabControls.RunnerNotice.Contains("Distribution build"), "the refusal names the build and the control; Win32 handlers cannot swallow it");
Check(LabControls.VariantOf("QueueCache variant Lab") == "Lab" && LabControls.VariantOf("QueueCache variant Distribution") == "Distribution" &&
    LabControls.VariantOf(null) is null && LabControls.VariantOf("") is null && LabControls.VariantOf("QueueCache variant lab") is null &&
    LabControls.VariantOf("QueueCache variant Lab ") is null, "only the exact version-resource variants are recognized");
var loadedFile = new LoadedDriverFile("qcachelab.sys", "qcachelab.sys", new string('A', 64), "0.4.1.1", null) { Variant = "Distribution" };
var loadedJson = System.Text.Json.JsonSerializer.Serialize(new LoadedDriverObservation(true, null, [loadedFile]));
Check(loadedJson.Contains("\"Variant\":\"Distribution\"") &&
    System.Text.Json.JsonSerializer.Deserialize<LoadedDriverObservation>(loadedJson)!.Modules.Single().Variant == "Distribution" &&
    System.Text.Json.JsonSerializer.Deserialize<LoadedDriverObservation>(loadedJson.Replace(",\"Variant\":\"Distribution\"", ""))!.Modules.Single().Variant is null,
    "loaded-driver evidence records the variant, and older evidence without it still reads");
Check((registration with { ServiceInstalled = false, AllVolumes = false }).Problems().Count == 1, "a missing installation is reported once");
Check(s.Enabled && s.LastError == unchecked((int)0xC000009A), "flags and signed NTSTATUS");
Check(s.DeviceBytes == 200L << 30 && s.WrittenBytes == 9L << 30, "64-bit byte counters");
Check(s.QueueMemoryBytes == 3L << 30 && s.MaxQueueBytes == 4L << 30, "cache budgets above 2 GiB");
Check(s.PagingPathCount == 2, "paging/hibernation/dump path count");
Check((uint)WriteCacheAction.EnablePaging == 12, "legacy paging enable control ABI remains compatible");
Reject(() => CacheStatistics.Decode(data.AsSpan(0, 183)), "short response");
data[0] = 0;
Reject(() => CacheStatistics.Decode(data), "incompatible version");
Check(DevicePath.Normalize("D:") == @"\\.\D:", "volume normalization");
Check(DevicePath.Normalize(@"\\.\PhysicalDrive1") == @"\\.\PhysicalDrive1", "disk normalization");
foreach (var invalid in new[] { @"D:\file.bin", @"\\server\share", "PhysicalDrive-1", "D:\\", "PhysicalDrive1\n" })
    Reject(() => DevicePath.Normalize(invalid), "reject non-device path " + invalid);
Check(DevicePath.NormalizeVolume("q:") == @"\\.\q:" && DevicePath.NormalizeVolume(@"\\.\Q:") == @"\\.\Q:", "management targets are volumes");
Reject(() => DevicePath.NormalizeVolume("PhysicalDrive1"), "management rejects a whole disk");
Console.WriteLine("All protocol/path regression checks passed.");
var cacheData = new byte[WriteCacheState.WireSize];
BinaryPrimitives.WriteUInt32LittleEndian(cacheData, 1);
BinaryPrimitives.WriteUInt32LittleEndian(cacheData.AsSpan(4), 128);
BinaryPrimitives.WriteUInt32LittleEndian(cacheData.AsSpan(8), 3);
BinaryPrimitives.WriteInt32LittleEndian(cacheData.AsSpan(12), unchecked((int)0xC0000185));
ulong[] values = [200UL << 30, 4UL << 30, 3UL << 30, 1UL << 30, 4096, 2UL << 30, 123, 9UL << 30, 8UL << 30, 19, 123456, 2, 7, 1UL << 30];
for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(cacheData.AsSpan(16 + i * 8), values[i]);
var writeState = WriteCacheState.Decode(cacheData);
Check(writeState.Enabled && writeState.Faulted && writeState.LastError == unchecked((int)0xC0000185), "write-cache flags and error ABI");
Check(writeState.BudgetBytes == 4UL << 30 && writeState.AcceptedBytes == 9UL << 30 && writeState.Flushes == 7 && writeState.ThrottleWaits == 19, "write-cache 64-bit offsets");
Reject(() => WriteCacheState.Decode(cacheData.AsSpan(0, 127)), "short write-cache snapshot");
cacheData[0] = 2;
Reject(() => WriteCacheState.Decode(cacheData), "write-cache version");
cacheData[0] = 1;
BinaryPrimitives.WriteUInt64LittleEndian(cacheData.AsSpan(32), 5UL << 30);
Reject(() => WriteCacheState.Decode(cacheData), "cache reserved exceeds budget");
Console.WriteLine("Write-cache ABI and bounds regression checks passed.");
var nextState = writeState with { AcceptedBytes = writeState.AcceptedBytes + (4UL << 20), DrainedBytes = writeState.DrainedBytes + (2UL << 20), ThrottleWaits = writeState.ThrottleWaits + 3 };
var rates = CacheTelemetry.Between(writeState, nextState, TimeSpan.FromSeconds(2));
Check(rates.AcceptedMiBPerSecond == 2 && rates.DrainedMiBPerSecond == 1 && rates.NewThrottleWaits == 3 && rates.FillFraction == 0.5, "telemetry rates and fill");
var resetRates = CacheTelemetry.Between(nextState, writeState, TimeSpan.FromSeconds(1));
Check(resetRates.CountersReset && resetRates.AcceptedMiBPerSecond == 0 && resetRates.DrainedMiBPerSecond == 0, "counter reset avoids unsigned underflow");
Reject(() => CacheTelemetry.Between(writeState, nextState, TimeSpan.Zero), "zero sample interval");
Console.WriteLine("Telemetry regression checks passed.");
var readRates = CacheTelemetry.Between(writeState, writeState with { ReadHitBytes = 3UL << 20, ReadMissBytes = 1UL << 20 }, TimeSpan.FromSeconds(2));
Check(readRates.ReadMiBPerSecond == 2, "read graph includes RAM hits and lower-device misses");
Check(CacheTelemetry.Between(writeState with { ReadHitBytes = 1 }, writeState, TimeSpan.FromSeconds(1)).CountersReset, "read counter reset avoids underflow");
Check(writeState.CoalescedBytes == 0, "legacy accepted/drained/dirty conservation");
Check((writeState with { AcceptedBytes = writeState.AcceptedBytes + (2UL << 30) }).CoalescedBytes == 2UL << 30, "coalesced bytes are not drained bytes");
Check((writeState with { AcceptedBytes = 0 }).CoalescedBytes == 0, "coalesced counter reset avoids underflow");
Check((writeState with { AcceptedBytes = writeState.AcceptedBytes + (2UL << 30), DiscardedBytes = 1UL << 30 }).CoalescedBytes == 1UL << 30, "discarded bytes are not coalesced bytes");
var extendedData = new byte[WriteCacheState.ExtendedWireSize];
data = new byte[WriteCacheState.WireSize];
BinaryPrimitives.WriteUInt32LittleEndian(extendedData, 2);
BinaryPrimitives.WriteUInt32LittleEndian(extendedData.AsSpan(4), 160);
BinaryPrimitives.WriteUInt64LittleEndian(extendedData.AsSpan(128), 4096);
var extendedState = WriteCacheState.DecodeExtended(extendedData);
Check(extendedState.ExtendedCountersAvailable && extendedState.DiscardedBytes == 4096, "extended snapshot counters");
Reject(() => WriteCacheState.DecodeExtended(extendedData.AsSpan(0, 159)), "short extended snapshot");
Check(!(writeState with { Flags = 0 }).UnsafeDefer && (writeState with { Flags = 32 }).FlushPolicy == "UNSAFE-DEFER", "flush policy flag");
var diagnosticsBytes = new byte[CacheDiagnostics.WireSize];
BinaryPrimitives.WriteUInt32LittleEndian(diagnosticsBytes, 1);
BinaryPrimitives.WriteUInt32LittleEndian(diagnosticsBytes.AsSpan(4), CacheDiagnostics.WireSize);
ulong[] diagnosticValues = [9, 4, 7, 3, 2, 8, 1, 6, 0x2d4804];
for (var i = 0; i < diagnosticValues.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(diagnosticsBytes.AsSpan(8 + i * 8), diagnosticValues[i]);
var diagnostics = CacheDiagnostics.Decode(diagnosticsBytes);
Check(diagnostics.DeferredFlushes == 4 && diagnostics.DeferredWriteThroughWrites == 3 && diagnostics.LastBarrierCode == 0x2d4804, "diagnostics ABI offsets");
Check(diagnostics.Attribution is null, "V1 attribution is unavailable, not zero");
var attributionBytes = new byte[CacheDiagnostics.AttributionWireSize];
diagnosticsBytes.CopyTo(attributionBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(attributionBytes, 2);
BinaryPrimitives.WriteUInt32LittleEndian(attributionBytes.AsSpan(4), CacheDiagnostics.AttributionWireSize);
ulong[] attributionValues = [11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 4, 4, 0, 512, 1536];
for (var index = 0; index < attributionValues.Length; index++)
    BinaryPrimitives.WriteUInt64LittleEndian(attributionBytes.AsSpan(CacheDiagnostics.WireSize + index * 8), attributionValues[index]);
Check(CacheDiagnostics.Decode(attributionBytes).Attribution ==
    new CacheAttribution(11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 4, 4, 0, 512, 1536), "V2 attribution offsets");
var usageBytes = new byte[CacheDiagnostics.UsageWireSize];
attributionBytes.CopyTo(usageBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(usageBytes, 3);
BinaryPrimitives.WriteUInt32LittleEndian(usageBytes.AsSpan(4), CacheDiagnostics.UsageWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(usageBytes.AsSpan(216), 2);
BinaryPrimitives.WriteUInt64LittleEndian(usageBytes.AsSpan(224), 3);
BinaryPrimitives.WriteUInt64LittleEndian(usageBytes.AsSpan(232), 4);
Check(CacheDiagnostics.Decode(usageBytes).UsagePaths == new CacheUsagePaths(2, 3, 4),
    "V3 paging/hibernation/dump usage-path offsets");
Check(CacheDiagnostics.Decode(usageBytes).UsageActivity is null,
    "V3 usage lifecycle is unavailable, not zero");
var activityBytes = new byte[CacheDiagnostics.UsageActivityWireSize];
usageBytes.CopyTo(activityBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(activityBytes, 4);
BinaryPrimitives.WriteUInt32LittleEndian(activityBytes.AsSpan(4), CacheDiagnostics.UsageActivityWireSize);
for (var group = 0; group < 7; group++)
for (var type = 0; type < 3; type++)
    BinaryPrimitives.WriteUInt64LittleEndian(activityBytes.AsSpan(240 + group * 24 + type * 8),
        (ulong)(group * 10 + type + 1));
var activity = CacheDiagnostics.Decode(activityBytes);
Check(activity.UsagePaths == new CacheUsagePaths(2, 3, 4) && activity.UsageActivity?.Paging ==
    new CacheUsageActivity(1, 11, 21, 31, 41, 51, 61) && activity.UsageActivity.Dump ==
    new CacheUsageActivity(3, 13, 23, 33, 43, 53, 63),
    "V4 usage lifecycle offsets and V3 prefix");
Check(activity.PagingIo is null, "V4 paging I/O activity is unavailable, not zero");
var pagingIoBytes = new byte[CacheDiagnostics.PagingIoWireSize];
activityBytes.CopyTo(pagingIoBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(pagingIoBytes, 5);
BinaryPrimitives.WriteUInt32LittleEndian(pagingIoBytes.AsSpan(4), CacheDiagnostics.PagingIoWireSize);
ulong[] pagingIoValues = [71, 72, 73, 74, 4, 0x43, 77, 78, 79];
for (var index = 0; index < pagingIoValues.Length; index++)
    BinaryPrimitives.WriteUInt64LittleEndian(pagingIoBytes.AsSpan(CacheDiagnostics.UsageActivityWireSize + index * 8),
        pagingIoValues[index]);
var pagingIo = CacheDiagnostics.Decode(pagingIoBytes);
Check(pagingIo.UsageActivity == activity.UsageActivity && pagingIo.PagingIo ==
    new CachePagingIo(71, 72, 73, 74, 4, 0x43, 77, 78, 79),
    "V5 paging I/O offsets and V4 prefix");
Check(pagingIo.PagingProgress is null, "V5 paging progress is unavailable, not zero");
var pagingProgressBytes = new byte[CacheDiagnostics.PagingProgressWireSize];
pagingIoBytes.CopyTo(pagingProgressBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(pagingProgressBytes, 6);
BinaryPrimitives.WriteUInt32LittleEndian(pagingProgressBytes.AsSpan(4), CacheDiagnostics.PagingProgressWireSize);
ulong[] pagingProgressValues = [81, 82, 83, 84, 85, 86];
for (var index = 0; index < pagingProgressValues.Length; index++)
    BinaryPrimitives.WriteUInt64LittleEndian(pagingProgressBytes.AsSpan(CacheDiagnostics.PagingIoWireSize + index * 8),
        pagingProgressValues[index]);
var pagingProgress = CacheDiagnostics.Decode(pagingProgressBytes);
Check(pagingProgress.PagingIo == pagingIo.PagingIo && pagingProgress.PagingProgress ==
    new CachePagingProgress(81, 82, 83, 84, 85, 86),
    "V6 paging progress offsets and V5 prefix");
var pagingRouteBytes = new byte[CacheDiagnostics.PagingRouteWireSize];
pagingProgressBytes.CopyTo(pagingRouteBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(pagingRouteBytes, 7);
BinaryPrimitives.WriteUInt32LittleEndian(pagingRouteBytes.AsSpan(4), CacheDiagnostics.PagingRouteWireSize);
ulong[] pagingRouteValues = [11, 10, 1, 22, 21, 1, 3];
for (var index = 0; index < pagingRouteValues.Length; index++)
    BinaryPrimitives.WriteUInt64LittleEndian(pagingRouteBytes.AsSpan(CacheDiagnostics.PagingProgressWireSize + index * 8),
        pagingRouteValues[index]);
var pagingRoute = CacheDiagnostics.Decode(pagingRouteBytes);
Check(pagingRoute.PagingProgress == pagingProgress.PagingProgress && pagingRoute.PagingRoute ==
    new CachePagingRoute(11, 10, 1, 22, 21, 1, 3), "V7 routed paging offsets and V6 prefix");
Check(pagingRoute.PagingOffload is null, "V7 offloaded paging reads are unavailable, not zero");
var pagingOffloadBytes = new byte[CacheDiagnostics.PagingOffloadWireSize];
pagingRouteBytes.CopyTo(pagingOffloadBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(pagingOffloadBytes, 8);
BinaryPrimitives.WriteUInt32LittleEndian(pagingOffloadBytes.AsSpan(4), CacheDiagnostics.PagingOffloadWireSize);
// V2 prefix above: lower read/write attempts are 11/12.
ulong[] pagingOffloadValues = [9, 7, 2, 4, 5, 3, 5, 3, 2, 6, 4];
for (var index = 0; index < pagingOffloadValues.Length; index++)
    BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + index * 8),
        pagingOffloadValues[index]);
var pagingOffload = CacheDiagnostics.Decode(pagingOffloadBytes);
Check(pagingOffload.PagingRoute == pagingRoute.PagingRoute &&
    pagingOffload.PagingOffload == new CachePagingOffload(9, 7, 2, 4, 5, 3) &&
    pagingOffload.LowerSources == new CacheLowerSources(5, 3, 2, 6, 4), "V8 offload/source offsets and V7 prefix");
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 48), 8);
Reject(() => CacheDiagnostics.Decode(pagingOffloadBytes), "attributed lower writes exceed total writes");
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 48), 5);
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 80), 6);
Reject(() => CacheDiagnostics.Decode(pagingOffloadBytes), "attributed lower reads exceed total reads");
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 80), 4);
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 8), 8);
Reject(() => CacheDiagnostics.Decode(pagingOffloadBytes), "offloaded outcomes exceed offloaded reads");
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 8), 7);
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 40), 65);
Reject(() => CacheDiagnostics.Decode(pagingOffloadBytes), "offload queue exceeds driver table");
Reject(() => CacheDiagnostics.Decode(pagingOffloadBytes.AsSpan(0, CacheDiagnostics.PagingOffloadWireSize - 1)),
    "short offloaded paging diagnostics");
BinaryPrimitives.WriteUInt64LittleEndian(pagingOffloadBytes.AsSpan(CacheDiagnostics.PagingRouteWireSize + 40), 3);
Check(CacheDiagnostics.Decode(pagingOffloadBytes).LabGate is null, "V8 lab gate is unavailable, not zero");
var labGateBytes = new byte[CacheDiagnostics.LabGateWireSize];
pagingOffloadBytes.CopyTo(labGateBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(labGateBytes, 9);
BinaryPrimitives.WriteUInt32LittleEndian(labGateBytes.AsSpan(4), CacheDiagnostics.LabGateWireSize);
ulong[] labGateValues = [3, 1, 21, 22, 24, 23, 25, 26];
for (var index = 0; index < labGateValues.Length; index++)
    BinaryPrimitives.WriteUInt64LittleEndian(labGateBytes.AsSpan(CacheDiagnostics.PagingOffloadWireSize + index * 8),
        labGateValues[index]);
var labGate = CacheDiagnostics.Decode(labGateBytes);
Check(labGate.LowerSources == new CacheLowerSources(5, 3, 2, 6, 4) &&
    labGate.LabGate == new CacheLabGate(3, 1, 21, 22, 24, 23, 25, 26), "V9 lab gate offsets and V8 prefix");
BinaryPrimitives.WriteUInt64LittleEndian(labGateBytes.AsSpan(CacheDiagnostics.PagingOffloadWireSize), 4);
Reject(() => CacheDiagnostics.Decode(labGateBytes), "unknown lab gate state");
BinaryPrimitives.WriteUInt64LittleEndian(labGateBytes.AsSpan(CacheDiagnostics.PagingOffloadWireSize), 3);
Check(CacheDiagnostics.Decode(labGateBytes).PagingAdmission is null, "V9 paging admission is unavailable, not zero");
var admissionBytes = new byte[CacheDiagnostics.PagingAdmissionWireSize];
labGateBytes.CopyTo(admissionBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(admissionBytes, 10);
BinaryPrimitives.WriteUInt32LittleEndian(admissionBytes.AsSpan(4), CacheDiagnostics.PagingAdmissionWireSize);
ulong[] admissionValues = [31, 32, 33, 34, 35, 36, 0, 2, 5];
for (var index = 0; index < admissionValues.Length; index++)
    BinaryPrimitives.WriteUInt64LittleEndian(admissionBytes.AsSpan(CacheDiagnostics.LabGateWireSize + index * 8), admissionValues[index]);
Check(CacheDiagnostics.Decode(admissionBytes).PagingAdmission == new CachePagingAdmission(31, 32, 33, 34, 35, 36, 0, 2, 5) &&
    CacheDiagnostics.Decode(admissionBytes).LabGate == labGate.LabGate, "V10 paging admission offsets and V9 prefix");
BinaryPrimitives.WriteUInt64LittleEndian(admissionBytes.AsSpan(CacheDiagnostics.LabGateWireSize + 64), 257);
Reject(() => CacheDiagnostics.Decode(admissionBytes), "range set larger than the driver table");
BinaryPrimitives.WriteUInt64LittleEndian(admissionBytes.AsSpan(CacheDiagnostics.LabGateWireSize + 64), 5);
Check(CacheDiagnostics.Decode(admissionBytes).LowerAllocationRetries is null, "V10 allocation retries are unavailable, not zero");
var retryBytes = new byte[CacheDiagnostics.AllocationRetryWireSize];
admissionBytes.CopyTo(retryBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(retryBytes, 11);
BinaryPrimitives.WriteUInt32LittleEndian(retryBytes.AsSpan(4), CacheDiagnostics.AllocationRetryWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(retryBytes.AsSpan(CacheDiagnostics.PagingAdmissionWireSize), 3);
var retries = CacheDiagnostics.Decode(retryBytes);
Check(retries.LowerAllocationRetries == 3 &&
    retries.PagingAdmission == new CachePagingAdmission(31, 32, 33, 34, 35, 36, 0, 2, 5), "V11 allocation retries and V10 prefix");
Check(retries.PagingFileBypasses is null, "V11 paging-file bypasses are unavailable, not zero");
var bypassBytes = new byte[CacheDiagnostics.PagingBypassWireSize];
retryBytes.CopyTo(bypassBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(bypassBytes, 12);
BinaryPrimitives.WriteUInt32LittleEndian(bypassBytes.AsSpan(4), CacheDiagnostics.PagingBypassWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(bypassBytes.AsSpan(CacheDiagnostics.AllocationRetryWireSize), 42);
var bypass = CacheDiagnostics.Decode(bypassBytes);
Check(bypass.PagingFileBypasses == 42 && bypass.LowerAllocationRetries == 3, "V12 paging-file bypasses and V11 prefix");
Check(bypass.ReadFills is null && bypass.PagingReadFills is null, "V12 read fills are unavailable, not zero");
var fillBytes = new byte[CacheDiagnostics.ReadFillWireSize];
bypassBytes.CopyTo(fillBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(fillBytes, 13);
BinaryPrimitives.WriteUInt32LittleEndian(fillBytes.AsSpan(4), CacheDiagnostics.ReadFillWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(fillBytes.AsSpan(CacheDiagnostics.PagingBypassWireSize), 7);
BinaryPrimitives.WriteUInt64LittleEndian(fillBytes.AsSpan(CacheDiagnostics.PagingBypassWireSize + 8), 5);
var fills = CacheDiagnostics.Decode(fillBytes);
Check(fills.ReadFills == 7 && fills.PagingReadFills == 5 && fills.PagingFileBypasses == 42, "V13 read fills and V12 prefix");
Check(fills.CallerPath is null, "V13 caller-path counters are unavailable, not zero");
var callerBytes = new byte[CacheDiagnostics.CallerPathWireSize];
fillBytes.CopyTo(callerBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(callerBytes, 14);
BinaryPrimitives.WriteUInt32LittleEndian(callerBytes.AsSpan(4), CacheDiagnostics.CallerPathWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(callerBytes.AsSpan(CacheDiagnostics.ReadFillWireSize), 11);
BinaryPrimitives.WriteUInt64LittleEndian(callerBytes.AsSpan(CacheDiagnostics.ReadFillWireSize + 8), 12);
BinaryPrimitives.WriteUInt64LittleEndian(callerBytes.AsSpan(CacheDiagnostics.ReadFillWireSize + 16), 13);
var caller = CacheDiagnostics.Decode(callerBytes);
Check(caller.CallerPath == new CacheCallerPath(11, 12, 13) && caller.ReadFills == 7, "V14 caller-path counters and V13 prefix");
Check(caller.CopyOffloadReads is null, "V14 copy offloads are unavailable, not zero");
var copyBytes = new byte[CacheDiagnostics.CopyOffloadWireSize];
callerBytes.CopyTo(copyBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(copyBytes, 15);
BinaryPrimitives.WriteUInt32LittleEndian(copyBytes.AsSpan(4), CacheDiagnostics.CopyOffloadWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(copyBytes.AsSpan(CacheDiagnostics.CallerPathWireSize), 21);
var copies = CacheDiagnostics.Decode(copyBytes);
Check(copies.CopyOffloadReads == 21 && copies.CallerPath == new CacheCallerPath(11, 12, 13), "V15 copy offloads and V14 prefix");
Check(copies.CopyOffloadWrites is null, "V15 write copy offloads are unavailable, not zero");
var writeCopyBytes = new byte[CacheDiagnostics.WriteOffloadWireSize];
copyBytes.CopyTo(writeCopyBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(writeCopyBytes, 16);
BinaryPrimitives.WriteUInt32LittleEndian(writeCopyBytes.AsSpan(4), CacheDiagnostics.WriteOffloadWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(writeCopyBytes.AsSpan(CacheDiagnostics.CopyOffloadWireSize), 22);
var writeCopies = CacheDiagnostics.Decode(writeCopyBytes);
Check(writeCopies.CopyOffloadWrites == 22 && writeCopies.CopyOffloadReads == 21, "V16 write copy offloads and V15 prefix");
Check(writeCopies.PagingReadsRepeatedPages is null, "V16 repeated-page counters are unavailable, not zero");
var repeatedBytes = new byte[CacheDiagnostics.RepeatedPageWireSize];
writeCopyBytes.CopyTo(repeatedBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(repeatedBytes, 17);
BinaryPrimitives.WriteUInt32LittleEndian(repeatedBytes.AsSpan(4), CacheDiagnostics.RepeatedPageWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(repeatedBytes.AsSpan(CacheDiagnostics.WriteOffloadWireSize), 31);
BinaryPrimitives.WriteUInt64LittleEndian(repeatedBytes.AsSpan(CacheDiagnostics.WriteOffloadWireSize + 8), 32);
var repeated = CacheDiagnostics.Decode(repeatedBytes);
Check(repeated.PagingReadsRepeatedPages == 31 && repeated.ReadFillsSkippedRepeatedPages == 32 && repeated.CopyOffloadWrites == 22,
    "V17 repeated-page counters and V16 prefix");
Check(repeated.Layout is null, "V17 has no layout measurement, not a zero one");
var layoutBytes = new byte[CacheDiagnostics.LayoutWireSize];
repeatedBytes.CopyTo(layoutBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(layoutBytes, 18);
BinaryPrimitives.WriteUInt32LittleEndian(layoutBytes.AsSpan(4), CacheDiagnostics.LayoutWireSize);
for (var i = 0; i < 6; i++)
    BinaryPrimitives.WriteUInt64LittleEndian(layoutBytes.AsSpan(CacheDiagnostics.RepeatedPageWireSize + i * 8), (ulong)(41 + i));
var layoutDiagnostics = CacheDiagnostics.Decode(layoutBytes);
Check(layoutDiagnostics.Layout == new CacheLayout(41, 42, 43, 44, 45, 46) && layoutDiagnostics.ReadFillsSkippedRepeatedPages == 32,
    "V18 layout measurement and V17 prefix");
Check(layoutDiagnostics.CopyFlags is null, "V18 has no copy flags, not zero ones");
var copyFlagBytes = new byte[CacheDiagnostics.CopyFlagsWireSize];
layoutBytes.CopyTo(copyFlagBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(copyFlagBytes, 19);
BinaryPrimitives.WriteUInt32LittleEndian(copyFlagBytes.AsSpan(4), CacheDiagnostics.CopyFlagsWireSize);
BinaryPrimitives.WriteUInt64LittleEndian(copyFlagBytes.AsSpan(CacheDiagnostics.LayoutWireSize), 3);
var copyFlagDiagnostics = CacheDiagnostics.Decode(copyFlagBytes);
Check(copyFlagDiagnostics.CopyFlags == 3 && copyFlagDiagnostics.Layout == layoutDiagnostics.Layout, "V19 copy flags and V18 prefix");
Check(copyFlagDiagnostics.ReadRecall is null, "V19 has no read-recall mode, not mode 0");
var recallBytes = new byte[CacheDiagnostics.ReadRecallWireSize];
copyFlagBytes.CopyTo(recallBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(recallBytes, 20);
BinaryPrimitives.WriteUInt32LittleEndian(recallBytes.AsSpan(4), CacheDiagnostics.ReadRecallWireSize);
for (var i = 0; i < 3; i++)
    BinaryPrimitives.WriteUInt64LittleEndian(recallBytes.AsSpan(CacheDiagnostics.CopyFlagsWireSize + i * 8), (ulong)(1 + 50 * i));
var recallDiagnostics = CacheDiagnostics.Decode(recallBytes);
Check(recallDiagnostics.ReadRecall == new CacheReadRecall(1, 51, 101) && recallDiagnostics.CopyFlags == 3, "V20 read recall and V19 prefix");
Check(recallDiagnostics.StagedReads is null, "V20 staged-read accounting is unavailable, not zero");
var stagedReadBytes = new byte[CacheDiagnostics.StagedReadWireSize];
recallBytes.CopyTo(stagedReadBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(stagedReadBytes, 21);
BinaryPrimitives.WriteUInt32LittleEndian(stagedReadBytes.AsSpan(4), CacheDiagnostics.StagedReadWireSize);
ulong[] stagedValues = [17, 9UL << 20, 11, (3UL << 20) + 512];
for (var i = 0; i < stagedValues.Length; i++)
    BinaryPrimitives.WriteUInt64LittleEndian(stagedReadBytes.AsSpan(CacheDiagnostics.ReadRecallWireSize + 8 * i), stagedValues[i]);
var stagedDiagnostics = CacheDiagnostics.Decode(stagedReadBytes);
Check(stagedDiagnostics.StagedReads == new CacheStagedReads(17, 9UL << 20, 11, (3UL << 20) + 512) &&
      stagedDiagnostics.ReadRecall == recallDiagnostics.ReadRecall, "V21 staged-read offsets preserve V20 prefix");
Reject(() => CacheDiagnostics.Decode(stagedReadBytes.AsSpan(0, CacheDiagnostics.StagedReadWireSize - 1)), "short V21 staged-read diagnostics");
BinaryPrimitives.WriteUInt32LittleEndian(stagedReadBytes, 20);
Reject(() => CacheDiagnostics.Decode(stagedReadBytes), "V21 size with V20 version rejected");
BinaryPrimitives.WriteUInt32LittleEndian(stagedReadBytes, 21);
BinaryPrimitives.WriteUInt64LittleEndian(stagedReadBytes.AsSpan(CacheDiagnostics.ReadRecallWireSize + 24), 10UL << 20);
Check(CacheDiagnostics.Decode(stagedReadBytes).StagedReads?.CachedBytes == 10UL << 20,
    "live independently atomic fields may straddle an update; relational checks belong at quiescent boundaries");
Check(stagedDiagnostics.RamReadQueue is null, "V21 does not synthesize RAM scheduling fields");
var ramQueueBytes = new byte[CacheDiagnostics.RamReadQueueWireSize];
stagedReadBytes.CopyTo(ramQueueBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(ramQueueBytes, 22);
BinaryPrimitives.WriteUInt32LittleEndian(ramQueueBytes.AsSpan(4), CacheDiagnostics.RamReadQueueWireSize);
ulong[] ramQueueValues = [2, 17, 15, 1, 4, 0, 0];
for (var i = 0; i < ramQueueValues.Length; i++)
    BinaryPrimitives.WriteUInt64LittleEndian(ramQueueBytes.AsSpan(CacheDiagnostics.StagedReadWireSize + 8 * i), ramQueueValues[i]);
var ramQueueDiagnostics = CacheDiagnostics.Decode(ramQueueBytes);
Check(ramQueueDiagnostics.RamReadQueue == new CacheRamReadQueue(2, 17, 15, 1, 4, 0, 0) &&
      ramQueueDiagnostics.StagedReads == CacheDiagnostics.Decode(stagedReadBytes).StagedReads,
      "V22 RAM scheduling offsets preserve staged-read and earlier prefixes");
Reject(() => CacheDiagnostics.Decode(ramQueueBytes.AsSpan(0, CacheDiagnostics.RamReadQueueWireSize - 1)), "short V22 diagnostics");
BinaryPrimitives.WriteUInt64LittleEndian(ramQueueBytes.AsSpan(CacheDiagnostics.StagedReadWireSize), 3);
Reject(() => CacheDiagnostics.Decode(ramQueueBytes), "unsupported RAM queue mode");
BinaryPrimitives.WriteUInt64LittleEndian(ramQueueBytes.AsSpan(CacheDiagnostics.StagedReadWireSize), 2);
Check(ramQueueDiagnostics.CallerRouting is null, "V22 has no caller routing attribution");
var callerRoutingBytes = new byte[CacheDiagnostics.CallerRoutingWireSize];
ramQueueBytes.CopyTo(callerRoutingBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(callerRoutingBytes, 23);
BinaryPrimitives.WriteUInt32LittleEndian(callerRoutingBytes.AsSpan(4), CacheDiagnostics.CallerRoutingWireSize);
ulong[] callerValues = [256, 200, 1, 2, 3, 4, 5, 60, 7];
for (var i = 0; i < callerValues.Length; i++)
    BinaryPrimitives.WriteUInt64LittleEndian(callerRoutingBytes.AsSpan(CacheDiagnostics.RamReadQueueWireSize + 8 * i), callerValues[i]);
var callerDiagnostics = CacheDiagnostics.Decode(callerRoutingBytes);
Check(callerDiagnostics.CallerRouting == new CacheCallerRouting(256, 200, 1, 2, 3, 4, 5, 60, 7) &&
      callerDiagnostics.RamReadQueue == ramQueueDiagnostics.RamReadQueue, "V23 appends caller counters without changing V22");
Reject(() => CacheDiagnostics.Decode(callerRoutingBytes.AsSpan(0, callerRoutingBytes.Length - 1)), "short V23 diagnostics");
BinaryPrimitives.WriteUInt32LittleEndian(callerRoutingBytes, 22);
Reject(() => CacheDiagnostics.Decode(callerRoutingBytes), "V23 size requires V23 version");
BinaryPrimitives.WriteUInt32LittleEndian(callerRoutingBytes, 23);
BinaryPrimitives.WriteUInt64LittleEndian(callerRoutingBytes.AsSpan(CacheDiagnostics.RamReadQueueWireSize), 257);
Reject(() => CacheDiagnostics.Decode(callerRoutingBytes), "caller backoff above 256 rejected");
BinaryPrimitives.WriteUInt64LittleEndian(callerRoutingBytes.AsSpan(CacheDiagnostics.RamReadQueueWireSize), 0);
BinaryPrimitives.WriteUInt64LittleEndian(callerRoutingBytes.AsSpan(CacheDiagnostics.RamReadQueueWireSize + 8), 1);
Check(CacheDiagnostics.Decode(callerRoutingBytes).CallerRouting?.Controls == 1,
    "live caller counters may straddle updates; only quiescent deltas enforce accounting");
var callerBefore = new CacheCallerRouting(16, 10, 1, 1, 1, 1, 1, 1, 1);
var callerAfter = new CacheCallerRouting(16, 30, 2, 3, 4, 5, 6, 2, 2);
Check(callerAfter.Since(callerBefore) == new CacheCallerRouting(16, 20, 1, 2, 3, 4, 5, 1, 1),
    "caller delta preserves first-reason attribution");
Reject(() => (callerAfter with { Backoff = 0 }).Since(callerBefore), "caller delta requires unchanged backoff");
Reject(() => (callerAfter with { Controls = 0 }).Since(callerBefore), "caller counter reset rejected");
Reject(() => (callerAfter with { Candidates = 11 }).Since(callerBefore), "quiescent declines cannot exceed candidates");
var drainPriorityBytes = new byte[CacheDiagnostics.DrainPriorityWireSize];
BinaryPrimitives.WriteUInt32LittleEndian(drainPriorityBytes, 24);
BinaryPrimitives.WriteUInt32LittleEndian(drainPriorityBytes.AsSpan(4), CacheDiagnostics.DrainPriorityWireSize);
foreach (var (offset, value) in new[] { (0, 2UL), (8, 41UL), (16, 3UL), (24, 200UL), (32, 198UL), (40, 2UL) })
    BinaryPrimitives.WriteUInt64LittleEndian(drainPriorityBytes.AsSpan(CacheDiagnostics.CallerRoutingWireSize + offset), value);
Check(CacheDiagnostics.Decode(drainPriorityBytes).DrainPriority == new CacheDrainPriority(2, 41, 3, 200, 198, 2) &&
    CacheDiagnostics.Decode(callerRoutingBytes).DrainPriority is null,
    "V24 diagnostics report the read-aware limit, TRIM mode and their counters; V23 reports none");
var strictBytes = new byte[CacheDiagnostics.StrictBacklogWireSize];
BinaryPrimitives.WriteUInt32LittleEndian(strictBytes, 25);
BinaryPrimitives.WriteUInt32LittleEndian(strictBytes.AsSpan(4), CacheDiagnostics.StrictBacklogWireSize);
foreach (var (offset, value) in new[] { (0, 300UL), (8, 4000UL), (16, 17UL) })
    BinaryPrimitives.WriteUInt64LittleEndian(strictBytes.AsSpan(CacheDiagnostics.DrainPriorityWireSize + offset), value);
Check(CacheDiagnostics.Decode(strictBytes).StrictBacklog == new CacheStrictBacklog(300, 4000, 17) &&
    CacheDiagnostics.Decode(drainPriorityBytes).StrictBacklog is null && CacheDiagnostics.CurrentWireSize == 1792,
    "V25 diagnostics report Strict's backlog pieces, limit and waits (#16); V24 reports none");
BinaryPrimitives.WriteUInt64LittleEndian(strictBytes.AsSpan(CacheDiagnostics.DrainPriorityWireSize + 8), 100);
Reject(() => CacheDiagnostics.Decode(strictBytes), "Strict backlog limit below its 256-piece floor rejected");
BinaryPrimitives.WriteUInt64LittleEndian(strictBytes.AsSpan(CacheDiagnostics.DrainPriorityWireSize + 8), 0);
Check(CacheDiagnostics.Decode(strictBytes).StrictBacklog?.Limit == 0, "Fast mode reports no Strict backlog limit");
BinaryPrimitives.WriteUInt64LittleEndian(drainPriorityBytes.AsSpan(CacheDiagnostics.CallerRoutingWireSize), 9);
Reject(() => CacheDiagnostics.Decode(drainPriorityBytes), "read-aware limit above eight drainers rejected");
BinaryPrimitives.WriteUInt64LittleEndian(drainPriorityBytes.AsSpan(CacheDiagnostics.CallerRoutingWireSize), 2);
BinaryPrimitives.WriteUInt64LittleEndian(drainPriorityBytes.AsSpan(CacheDiagnostics.CallerRoutingWireSize + 16), 8);
Reject(() => CacheDiagnostics.Decode(drainPriorityBytes), "unknown TRIM mode bits rejected");
// V26 appends ordering evidence; older drivers must never fabricate that capability.
var orderedBytes = new byte[CacheDiagnostics.FlushOrderWireSize];
strictBytes.CopyTo(orderedBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(orderedBytes, 26);
BinaryPrimitives.WriteUInt32LittleEndian(orderedBytes.AsSpan(4), CacheDiagnostics.FlushOrderWireSize);
ulong[] orderedValues = [1, 7, 3, 6, 2, 11, 5, 1, 3];
for (var i = 0; i < orderedValues.Length; i++)
    BinaryPrimitives.WriteUInt64LittleEndian(orderedBytes.AsSpan(CacheDiagnostics.StrictBacklogWireSize + 8 * i), orderedValues[i]);
Check(CacheDiagnostics.Decode(orderedBytes).FlushOrder == new CacheFlushOrder(1, 7, 3, 6, 2, 11, 5, 1, 3) &&
    CacheDiagnostics.Decode(strictBytes).FlushOrder is null, "V26 decodes ordering without inventing evidence on V25");
Reject(() => CacheDiagnostics.Decode(orderedBytes.AsSpan(0, orderedBytes.Length - 1)), "short ordering diagnostics rejected");
BinaryPrimitives.WriteUInt32LittleEndian(orderedBytes, 25);
Reject(() => CacheDiagnostics.Decode(orderedBytes), "ordering size requires V26 version");
BinaryPrimitives.WriteUInt32LittleEndian(orderedBytes, 26);
BinaryPrimitives.WriteUInt64LittleEndian(orderedBytes.AsSpan(CacheDiagnostics.StrictBacklogWireSize), 2);
Check(CacheDiagnostics.Decode(orderedBytes).FlushOrder?.Mode == 2 && CacheDiagnostics.Decode(orderedBytes).WriteThroughGroups is null,
    "V26 reports lab mode 2 without inventing V27 write-through counters");
BinaryPrimitives.WriteUInt64LittleEndian(orderedBytes.AsSpan(CacheDiagnostics.StrictBacklogWireSize), 1);
foreach (var (offset, value) in new[] { (0, 3UL), (0, 4UL), (8, 0UL), (16, 0UL), (16, 8UL) })
{
    var original = BinaryPrimitives.ReadUInt64LittleEndian(orderedBytes.AsSpan(CacheDiagnostics.StrictBacklogWireSize + offset));
    BinaryPrimitives.WriteUInt64LittleEndian(orderedBytes.AsSpan(CacheDiagnostics.StrictBacklogWireSize + offset), value);
    Reject(() => CacheDiagnostics.Decode(orderedBytes), "invalid ordering mode or frontier rejected");
    BinaryPrimitives.WriteUInt64LittleEndian(orderedBytes.AsSpan(CacheDiagnostics.StrictBacklogWireSize + offset), original);
}
// V27 (#31) appends lab mode 2's forced-unit-access group counters and group-flush time.
var throughBytes = new byte[CacheDiagnostics.WriteThroughGroupsWireSize];
orderedBytes.CopyTo(throughBytes, 0);
BinaryPrimitives.WriteUInt32LittleEndian(throughBytes, 27);
BinaryPrimitives.WriteUInt32LittleEndian(throughBytes.AsSpan(4), CacheDiagnostics.WriteThroughGroupsWireSize);
ulong[] throughValues = [40, 41, 1, 123456];
for (var i = 0; i < throughValues.Length; i++)
    BinaryPrimitives.WriteUInt64LittleEndian(throughBytes.AsSpan(CacheDiagnostics.FlushOrderWireSize + 8 * i), throughValues[i]);
Check(CacheDiagnostics.Decode(throughBytes).WriteThroughGroups == new CacheWriteThroughGroups(40, 41, 1, 123456) &&
    CacheDiagnostics.Decode(orderedBytes).WriteThroughGroups is null, "V27 decodes write-through groups only when present");
BinaryPrimitives.WriteUInt64LittleEndian(throughBytes.AsSpan(CacheDiagnostics.FlushOrderWireSize + 16), 0);
Check(CacheDiagnostics.Decode(throughBytes).WriteThroughGroups?.Groups == 40, "lifetime counts survive a later mode without write-through");
BinaryPrimitives.WriteUInt64LittleEndian(throughBytes.AsSpan(CacheDiagnostics.FlushOrderWireSize + 16), 2);
Reject(() => CacheDiagnostics.Decode(throughBytes), "invalid write-through availability rejected");
BinaryPrimitives.WriteUInt32LittleEndian(throughBytes, 26);
Reject(() => CacheDiagnostics.Decode(throughBytes), "write-through size requires V27 version");
// The buffer offered to the driver must be the newest size: 0.4.469.1 asked for V19 and got no V20 fields.
Check(CacheDiagnostics.CurrentWireSize == typeof(CacheDiagnostics).GetFields()
        .Where(f => f.IsLiteral && f.Name.EndsWith("WireSize") && f.Name != nameof(CacheDiagnostics.CurrentWireSize))
        .Max(f => (int)f.GetRawConstantValue()!), "diagnostics requests the newest wire size");
var mapBytes = new byte[CacheLayoutMap.HeaderSize + 8];
BinaryPrimitives.WriteUInt32LittleEndian(mapBytes, 1);
BinaryPrimitives.WriteUInt32LittleEndian(mapBytes.AsSpan(4), (uint)mapBytes.Length);
BinaryPrimitives.WriteUInt32LittleEndian(mapBytes.AsSpan(8), 3);
BinaryPrimitives.WriteUInt32LittleEndian(mapBytes.AsSpan(12), 2);
BinaryPrimitives.WriteUInt64LittleEndian(mapBytes.AsSpan(16), 256 * 1024);
new byte[] { 64, 0, 64, 63, 0, 0, 0, 0 }.CopyTo(mapBytes, CacheLayoutMap.HeaderSize);
var cacheMap = CacheLayoutMap.Decode(mapBytes);
Check(cacheMap.Chunks == 2 && cacheMap.TotalChunks == 3 && cacheMap.FreeChunks == 1 && cacheMap.InOrder == 1, "layout map V1 decodes chunks and in-order share");
mapBytes[CacheLayoutMap.HeaderSize + 3] = 64;
Reject(() => CacheLayoutMap.Decode(mapBytes), "layout map entries with more in-order pairs than possible are rejected");
var physicalBytes = new byte[RamPhysicalMap.WireSize];
BinaryPrimitives.WriteUInt64LittleEndian(physicalBytes, 4096);
BinaryPrimitives.WriteUInt64LittleEndian(physicalBytes.AsSpan(8), 300);
BinaryPrimitives.WriteUInt64LittleEndian(physicalBytes.AsSpan(16), 2);
BinaryPrimitives.WriteUInt32LittleEndian(physicalBytes.AsSpan(24), RamPhysicalMap.Bins);
BinaryPrimitives.WriteUInt32LittleEndian(physicalBytes.AsSpan(32 + 4 * 10), 200);
BinaryPrimitives.WriteUInt32LittleEndian(physicalBytes.AsSpan(32 + 4 * 11), 100);
var physical = RamPhysicalMap.Decode(physicalBytes);
Check(physical.SpanPages == 4096 && physical.Pages == 300 && physical.Runs == 2 && physical.Counts[10] == 200, "RAM physical map decodes");
BinaryPrimitives.WriteUInt64LittleEndian(physicalBytes.AsSpan(8), 301);
Reject(() => RamPhysicalMap.Decode(physicalBytes), "RAM physical map counts must add up to its pages");
var between = new byte[CacheDiagnostics.ReadFillWireSize + 8];
fillBytes.CopyTo(between, 0);
BinaryPrimitives.WriteUInt32LittleEndian(between.AsSpan(4), (uint)between.Length);
Reject(() => CacheDiagnostics.Decode(between), "Diagnostics between V13 and V14 are rejected");
BinaryPrimitives.WriteUInt32LittleEndian(retryBytes, 10);
Reject(() => CacheDiagnostics.Decode(retryBytes), "V10 cannot claim V11 length");
var normalized = SpecialRangeMap.Normalize([new DiskRange(8192 + 100, 50), new DiskRange(4096, 4096), new DiskRange(1 << 20, 1)]);
Check(normalized.SequenceEqual([new DiskRange(4096, 8192), new DiskRange(1 << 20, 4096)]),
    "special ranges round outward to cache blocks and merge adjacent ranges");
var encoded = SpecialRangeMap.Encode(normalized, SpecialRangeKind.Reference);
Check(encoded.Length == 24 + 2 * 16 && BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(8)) == 2 &&
    BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(12)) == 2 &&
    BinaryPrimitives.ReadInt64LittleEndian(encoded.AsSpan(24)) == 4096 &&
    BinaryPrimitives.ReadInt64LittleEndian(encoded.AsSpan(32)) == 8192, "special range wire layout");
Check(SpecialRangeMap.Encode([], SpecialRangeKind.ForceDirect).Length == 24, "an empty set clears it");
Check(SpecialRangeMap.IsFixedPagingFileEntry(@"C:\pagefile.sys 512 512", 'C', out var onC) && onC &&
    !SpecialRangeMap.IsFixedPagingFileEntry(@"C:\pagefile.sys 0 0", 'C', out _) &&
    !SpecialRangeMap.IsFixedPagingFileEntry(@"?:\pagefile.sys", 'D', out var anyVolume) && anyVolume &&
    !SpecialRangeMap.IsFixedPagingFileEntry(@"D:\pagefile.sys 512 1024", 'D', out _), "paging-file registry entries");
Reject(() => CacheDiagnostics.Decode(pagingProgressBytes.AsSpan(0, 527)), "short paging progress diagnostics");
Reject(() => CacheDiagnostics.Decode(pagingIoBytes.AsSpan(0, 479)), "short paging I/O diagnostics");
Reject(() => CacheDiagnostics.Decode(activityBytes.AsSpan(0, 407)), "short usage lifecycle");
Reject(() => CacheDiagnostics.Decode(attributionBytes.AsSpan(0, 215)), "short attribution");
attributionBytes[0] = 1;
Reject(() => CacheDiagnostics.Decode(attributionBytes), "V1 cannot claim V2 length");
attributionBytes[0] = 2;
BinaryPrimitives.WriteUInt64LittleEndian(attributionBytes.AsSpan(176), 10);
Reject(() => CacheDiagnostics.Decode(attributionBytes), "unknown attribution reason");
Reject(() => CacheDiagnostics.Decode(diagnosticsBytes.AsSpan(0, 79)), "short diagnostics");
diagnosticsBytes[0] = 2;
Reject(() => CacheDiagnostics.Decode(diagnosticsBytes), "diagnostics version");
diagnosticsBytes[0] = 1;
BinaryPrimitives.WriteUInt64LittleEndian(diagnosticsBytes.AsSpan(16), 10);
Reject(() => CacheDiagnostics.Decode(diagnosticsBytes), "deferred count exceeds requests");
Console.WriteLine("Flush-policy/diagnostics protocol regression checks passed.");
static void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); }
static void RejectIo(Action action, string label)
{
    try
    {
        action();
    }
    catch (IOException) { return; }
    throw new Exception("FAIL: " + label);
}
static void Reject(Action action, string label)
{
    try
    {
        action();
    }
    catch (Exception e) when (e is InvalidDataException or ArgumentException) { return; }
    throw new Exception("FAIL: " + label);
}
