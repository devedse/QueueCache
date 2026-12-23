using System.Runtime.Versioning;
using QueueCache.Management;
using QueueCache.Operations;
using QueueCache.Operations.ManagedDisks;

namespace QueueCache.Developer.Verification;

/// <summary>Product broker fixtures, owned by a maintained worker with retained transaction/cleanup evidence.</summary>
[SupportedOSPlatform("windows")]
internal static class ManagedDiskScenarios
{
    public static async Task<IReadOnlyList<CheckResult>> RunAsync(string operation, CacheDevice hostCache, string work, string evidence)
    {
        var service = new ManagedDiskBrokerClient(); var checks = new List<CheckResult>(); var trace = new List<object>();
        var mode = operation switch { "ram-disk" => ManagedDiskMode.EphemeralRam, "vhdx-backed" => ManagedDiskMode.CachedVhdx, "image-in-ram" => ManagedDiskMode.ImageInRam, _ => throw new ArgumentException("Unknown managed product scenario.") };
        var originalBudget = hostCache.GetWriteCacheState().GlobalReservedBytes;
        // RAM-backed modes run with Direct access (the product default) and once on the Standard path.
        var variants = mode == ManagedDiskMode.CachedVhdx
            ? new[] { (ImageAllocation.Dynamic, false, RamAccess.Standard), (ImageAllocation.Fixed, false, RamAccess.Standard), (ImageAllocation.Dynamic, true, RamAccess.Standard) }
            : mode == ManagedDiskMode.ImageInRam
                ? [(ImageAllocation.Dynamic, false, RamAccess.Direct), (ImageAllocation.Dynamic, true, RamAccess.Direct), (ImageAllocation.Dynamic, false, RamAccess.Standard)]
                : [(ImageAllocation.Dynamic, false, RamAccess.Standard), (ImageAllocation.Dynamic, false, RamAccess.Direct)];
        foreach (var sectorBytes in VerificationPlan.ManagedSectorSizes)
        foreach (var (allocation, initializeRaw, access) in variants)
        {
            var direct = access == RamAccess.Direct && mode != ManagedDiskMode.CachedVhdx;
            var tag = (initializeRaw ? "-raw" : "") + (mode != ManagedDiskMode.CachedVhdx && !direct ? "-standard" : "");
            var id = Guid.NewGuid(); var directory = Path.Combine(work, id.ToString("N"));
            var definition = ManagedDiskDefinition.New(mode) with { ResourceId = id, CapacityBytes = 64UL << 20,
                SectorBytes = sectorBytes,
                PreferredLetter = FreeLetter(), Label = "QC-Managed", Allocation = allocation,
                ImagePath = mode == ManagedDiskMode.EphemeralRam ? null : Path.Combine(directory, "source.vhdx"),
                CheckpointDirectory = mode == ManagedDiskMode.ImageInRam ? Path.Combine(directory, "Checkpoints") : null,
                Cache = mode == ManagedDiskMode.CachedVhdx ? new CacheConfiguration(64, CachePreset.Strict) : null, Access = access };
            var created = false; string? movedSource = null; Exception? primaryFailure = null;
            try
            {
                if (mode == ManagedDiskMode.EphemeralRam && !direct) await RequireFailedCreateRetiredAsync();
                if (initializeRaw)
                {
                    ManagedDiskHostProtection.CreateProtectedDirectory(directory);
                    using (WindowsVirtualDisk.CreateNew(definition.ImagePath!, definition.CapacityBytes, definition.SectorBytes, allocation)) { }
                    var identity = await service.InspectAsync(definition.ImagePath!);
                    definition = definition with { Source = ManagedDiskSource.OpenExisting, InitializeBlankImage = true, ExpectedBlankImage = identity };
                }
                await service.CreateAsync(definition, new ProgressLog()); created = true;
                var ready = await RecordAsync(); trace.Add(new { Stage = "Created", Record = ready });
                if (ready.Runtime?.State != ManagedDiskState.Ready || ready.PhysicalDiskNumber is null || ready.VolumePath is null)
                    throw new IOException("Product creation returned without a ready owned disk/volume.");
                var file = definition.PreferredLetter + @":\managed-sentinel.bin";
                // Every rewrite has new bytes in every sector, so a lost, old or misplaced sector always shows.
                var epoch = 0;
                byte[] NewContents() => ConcurrentCacheOracle.Pattern(3301 + (int)mode, epoch++, 4 << 20);
                var bytes = NewContents();
                Write(file, bytes);
                if (direct)
                {
                    var root = definition.PreferredLetter + @":\";
                    RamDirectChecks.RequireActive(ready);
                    Pass("direct-coherence" + tag, await RamDirectChecks.Coherence(ready, root));
                    if (mode == ManagedDiskMode.EphemeralRam)
                    {
                        Pass("direct-unrecognized-control", RamDirectChecks.UnrecognizedControlFallback(ready, root, file, bytes));
                        Pass("direct-snapshot-writes", RamDirectChecks.SnapshotFallback(ready, root));
                    }
                    trace.Add(new { Stage = "DirectChecked", State = RamDirectChecks.State(ready.VolumePath!) });
                }
                else if (mode != ManagedDiskMode.CachedVhdx && RamDirectChecks.State(ready.VolumePath!).Access != RamDirectAccess.None)
                    throw new IOException("A Standard-access RAM disk was served by Direct access.");
                using (var open = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (mode == ManagedDiskMode.ImageInRam)
                    {
                        var saveBefore = await RecordAsync(); var vetoed = false;
                        try { await ActAsync(ManagedDiskAction.Save); }
                        catch (IOException ex) { vetoed = true; trace.Add(new { Stage = "SaveOpenFileVeto", Error = ex.ToString() }); }
                        if (!vetoed) throw new IOException("Product Save bypassed a Windows open-file veto.");
                        var saveAfter = await RecordAsync(); ManagedCheckpointEvidence.RequireRetained(saveBefore, saveAfter);
                        if (!File.ReadAllBytes(file).SequenceEqual(bytes)) throw new IOException("Save veto changed live filesystem bytes.");
                        trace.Add(new { Stage = "SaveVetoRetained", Before = saveBefore, After = saveAfter });
                        Pass("save-open-file-veto" + tag, "Save refuses the open filesystem and retains the prior checkpoint, exact live RAM and dirty bytes.");
                    }
                    var preview = await RecordAsync();
                    try
                    {
                        await service.ExecuteAsync(new(id, ManagedDiskAction.Stop, ManagedDiskExpected.From(preview.Runtime!),
                            mode == ManagedDiskMode.CachedVhdx ? ManagedDiskStopIntent.DrainThenDetach : ManagedDiskStopIntent.DiscardThenStop, AcceptDiscard: mode != ManagedDiskMode.CachedVhdx));
                        throw new InvalidDataException("Product Stop bypassed a Windows open-file veto.");
                    }
                    catch (IOException ex)
                    {
                        var retained = await RecordAsync(); trace.Add(new { Stage = "StopVeto", Error = ex.Message, Record = retained });
                        // Any other refusal (identity, catalog) must not pass as the Windows lock veto.
                        if (retained.LastError?.Contains("Windows vetoed", StringComparison.Ordinal) != true)
                            throw new IOException("Stop failed for a reason other than the Windows open-file veto: " + ex.Message, ex);
                        if (retained.Runtime?.State != ManagedDiskState.Ready || !File.ReadAllBytes(file).SequenceEqual(bytes))
                            throw new IOException("Stop veto did not retain the live contents/binding.");
                    }
                }
                Pass("managed-open-file-veto-" + allocation + tag, "Product Stop honours Windows locks and preserves the owned live disk.");
                await ActAsync(ManagedDiskAction.Flush);
                if (mode == ManagedDiskMode.ImageInRam)
                {
                    var before = await RecordAsync();
                    if (!before.Runtime!.HasUnsavedChanges) throw new IOException("RAM writes/flush were incorrectly marked saved.");
                    var exportPath = Path.Combine(directory, "standalone-export.vhdx");
                    var export = await ActAsync(ManagedDiskAction.Export, exportPath);
                    if (export.Record.CommittedImage != before.CommittedImage || export.Record.Runtime!.SavedGeneration != before.Runtime.SavedGeneration)
                        throw new IOException("Export unexpectedly changed startup source/saved generation.");
                    var exportBefore = await RecordAsync();
                    var existingHash = HashFile(exportPath); var refused = false;
                    try { await ActAsync(ManagedDiskAction.Export, exportPath); }
                    catch (IOException ex) { refused = true; trace.Add(new { Stage = "ExportDestinationCollision", Error = ex.ToString() }); }
                    if (!refused) throw new IOException("Export overwrote an existing image destination.");
                    var exportAfter = await RecordAsync(); ManagedCheckpointEvidence.RequireRetained(exportBefore, exportAfter);
                    if (HashFile(exportPath) != existingHash || !File.ReadAllBytes(file).SequenceEqual(bytes))
                        throw new IOException("Refused export changed the existing image or live RAM bytes.");
                    // A real write after failure proves cleanup restored the writable filesystem.
                    var probe = definition.PreferredLetter + @":\save-failure-probe.bin";
                    Write(probe, bytes); if (!File.ReadAllBytes(probe).SequenceEqual(bytes)) throw new IOException("Failed export left RAM writes blocked.");
                    File.Delete(probe);
                    trace.Add(new { Stage = "ExportCollisionRetained", Before = exportBefore, After = exportAfter, ExistingImageSha256 = existingHash });
                    Pass("save-destination-collision" + tag, "Existing export bytes, preceding checkpoint and live dirty RAM survive; filesystem remains writable.");
                    var saved = await ActAsync(ManagedDiskAction.Save);
                    if (saved.Record.CommittedImage?.Digest is null || saved.Record.PreviousImage != before.CommittedImage)
                        throw new IOException("Save did not verify the full image and retain the preceding checkpoint.");
                    var runtimeStart = await RecordAsync();
                    movedSource = definition.ImagePath + ".runtime-unavailable"; File.Move(definition.ImagePath!, movedSource);
                    var committed = bytes; bytes = NewContents(); Write(file, bytes); await ActAsync(ManagedDiskAction.Flush);
                    if (!File.ReadAllBytes(file).SequenceEqual(bytes)) throw new IOException("Whole-image RAM runtime depends on the unavailable source file.");
                    var runtimeEnd = await RecordAsync();
                    if (runtimeStart.ImageIo is null || runtimeEnd.ImageIo is null || runtimeStart.ImageIo.ObservationEpoch != runtimeEnd.ImageIo.ObservationEpoch ||
                        runtimeStart.ImageIo != runtimeEnd.ImageIo)
                        throw new IOException("RAM runtime image-I/O attempt evidence is missing, has changed epoch, or shows image access.");
                    if (!runtimeEnd.Runtime!.HasUnsavedChanges || runtimeEnd.ImageTransferAttempts != runtimeStart.ImageTransferAttempts ||
                        runtimeEnd.ImageTransferredBytes != runtimeStart.ImageTransferredBytes)
                        throw new IOException("Runtime I/O triggered an image transfer or lost its changed generation.");
                    trace.Add(new { Stage = "SourceUnavailableRuntime", Start = runtimeStart, End = runtimeEnd });
                    File.Move(movedSource, definition.ImagePath!); movedSource = null;
                    await ActAsync(ManagedDiskAction.Stop, discard: true);
                    await ActAsync(ManagedDiskAction.Start);
                    bytes = committed;
                    if (!File.ReadAllBytes(file).SequenceEqual(bytes)) throw new IOException("Restarted image did not load the committed checkpoint, excluding discarded RAM changes.");
                    if (direct) RamDirectChecks.RequireActive(await RecordAsync()); // Re-enabled after save, stop and reload.
                    Pass("whole-image-save-export-runtime" + tag, "Full verified save, unchanged-source export, RAM-only runtime with unavailable source and unchanged image-I/O attempts, dirty generation and committed reload match bytes.");
                }
                else if (mode == ManagedDiskMode.CachedVhdx)
                {
                    await ActAsync(ManagedDiskAction.Stop); await ActAsync(ManagedDiskAction.Start);
                    if (!File.ReadAllBytes(file).SequenceEqual(bytes)) throw new IOException("Backed VHDX detach/reopen lost the Strict byte oracle.");
                    var current = await RecordAsync();
                    await service.ExecuteAsync(new(id, ManagedDiskAction.ChangeCache, ManagedDiskExpected.From(current.Runtime!),
                        Cache: new(64, CachePreset.Fast), AcceptVolatileWrites: true));
                    bytes = NewContents(); Write(file, bytes); await ActAsync(ManagedDiskAction.Flush);
                    await ActAsync(ManagedDiskAction.Stop); await ActAsync(ManagedDiskAction.Start);
                    if (!File.ReadAllBytes(file).SequenceEqual(bytes)) throw new IOException("Fast backed VHDX explicit flush/detach/reopen differs.");
                    Pass("backed-vhdx-persistence-" + allocation + tag, "Independent shared cache, Strict and explicit Fast flush/detach/reopen preserve the owned byte oracle.");
                    if (allocation == ImageAllocation.Dynamic && !initializeRaw)
                    {
                        // The cache is applied after the volume is published, so this start fails with everything attached.
                        await ActAsync(ManagedDiskAction.Stop); await ChangeCacheAsync(MemoryBudget.MaximumMiB);
                        var refused = false;
                        try { await ActAsync(ManagedDiskAction.Start); }
                        catch (IOException ex) { refused = true; trace.Add(new { Stage = "OversizedCacheRefused", Error = ex.Message }); }
                        var undone = await RecordAsync(); trace.Add(new { Stage = "FailedStartUndone", Record = undone });
                        if (!refused || undone.Runtime?.State != ManagedDiskState.Stopped || undone.PhysicalDiskNumber is not null ||
                            hostCache.GetWriteCacheState().GlobalReservedBytes != originalBudget)
                            throw new IOException($"A start whose cache does not fit in RAM was not undone: refused {refused}, {undone.Runtime?.State}, {undone.LastError}");
                        await ChangeCacheAsync(64); await ActAsync(ManagedDiskAction.Start);
                        if (!File.ReadAllBytes(file).SequenceEqual(bytes)) throw new IOException("The disk image differs after a failed start.");
                        Pass("backed-vhdx-failed-start-undone", "A start whose cache does not fit in RAM detaches the image and returns its RAM; the next start has every byte.");
                    }
                }
                else
                {
                    await ActAsync(ManagedDiskAction.Stop, discard: true); await ActAsync(ManagedDiskAction.Start);
                    if (File.Exists(file)) throw new IOException("A new pure RAM creation reused the preceding filesystem contents.");
                    if (direct) RamDirectChecks.RequireActive(await RecordAsync());
                    Pass("pure-ram-fresh-creation" + tag, "Product format/write/flush/explicit discard/recreate produces a fresh NTFS disk.");
                }
            }
            catch (Exception ex) { primaryFailure = ex; throw; }
            finally
            {
                Exception? cleanup = null;
                try
                {
                    if (movedSource is not null) File.Move(movedSource, definition.ImagePath!);
                    var record = (await service.ListAsync()).SingleOrDefault(r => r.ResourceId == id);
                    if (record is not null)
                    {
                        if (record.Runtime is { State: not ManagedDiskState.Stopped }) await ActAsync(ManagedDiskAction.Stop, discard: mode != ManagedDiskMode.CachedVhdx);
                        await ActAsync(ManagedDiskAction.RemoveDefinition);
                    }
                    if (hostCache.GetWriteCacheState().GlobalReservedBytes != originalBudget) throw new IOException("Managed teardown did not restore the exact shared RAM reservation.");
                }
                catch (Exception ex) { cleanup = ex; }
                trace.Add(new { Stage = "Cleanup", ResourceId = id, Created = created, PrimaryFailure = primaryFailure?.ToString(), Error = cleanup?.ToString(), FilesRetained = directory });
                RunStorage.AtomicJson(evidence, trace);
                if (cleanup is not null) throw new IOException("Managed product fixture cleanup failed; preserve the recorded owned resource and images.",
                    primaryFailure is null ? cleanup : new AggregateException(primaryFailure, cleanup));
            }
            async Task ChangeCacheAsync(int budgetMiB)
            {
                var record = await RecordAsync();
                await service.ExecuteAsync(new(id, ManagedDiskAction.ChangeCache, ManagedDiskExpected.From(record.Runtime!),
                    Cache: new(budgetMiB, CachePreset.Fast), AcceptVolatileWrites: true));
            }
            async Task<ManagedDiskRecord> RecordAsync() => (await service.ListAsync()).Single(r => r.ResourceId == id);
            void Pass(string name, string detail) { name += "-" + sectorBytes; checks.Add(new(name, "PASS", detail)); Console.WriteLine(name + ": " + detail); }
            async Task<ManagedDiskOperationResult> ActAsync(ManagedDiskAction action, string? path = null, bool discard = false)
            {
                var record = await RecordAsync();
                var result = await service.ExecuteAsync(new(id, action, record.Runtime is null ? null : ManagedDiskExpected.From(record.Runtime),
                    discard ? ManagedDiskStopIntent.DiscardThenStop : null, Path: path, AcceptDiscard: discard), new ProgressLog());
                trace.Add(new { Stage = action.ToString(), Result = result }); RunStorage.AtomicJson(evidence, trace); return result;
            }
            async Task RequireFailedCreateRetiredAsync()
            {
                // An occupied letter is only refused at publication, after allocation and formatting.
                var occupied = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).First(c => c is >= 'D' and <= 'Z');
                var refusedId = Guid.NewGuid(); var refused = false;
                try { await service.CreateAsync(definition with { ResourceId = refusedId, PreferredLetter = occupied }, new ProgressLog()); }
                catch (IOException ex) { refused = true; trace.Add(new { Stage = "OccupiedLetterRefused", Letter = occupied, Error = ex.Message }); }
                if (!refused) throw new IOException($"Creating a RAM disk on occupied drive {occupied}: was not refused.");
                if ((await service.ListAsync()).Any(r => r.ResourceId == refusedId)) throw new IOException("A create that failed after allocation left its definition behind.");
                if (hostCache.GetWriteCacheState().GlobalReservedBytes != originalBudget) throw new IOException("A create that failed after allocation did not restore the exact shared RAM reservation.");
                RunStorage.AtomicJson(evidence, trace);
                Pass("failed-create-retired", $"A create refused at publication (occupied {occupied}:) rolls back, leaves no definition and restores the exact reservation.");
            }
        }
        return checks;
    }
    private static char FreeLetter() => Enumerable.Range('D', 'Z' - 'D' + 1).Select(i => (char)i)
        .First(c => !DriveInfo.GetDrives().Any(d => d.Name.StartsWith(c + ":", StringComparison.OrdinalIgnoreCase)));
    private static void Write(string file, byte[] bytes)
    { using var stream = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough); stream.Write(bytes); stream.Flush(true); }
    private static string HashFile(string path)
    { using var file = File.OpenRead(path); return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)); }
    private sealed class ProgressLog : IProgress<ManagedDiskProgress>
    { public void Report(ManagedDiskProgress value) => Console.WriteLine($"{value.Stage}: {value.Message} {value.CompletedBytes}/{value.TotalBytes}"); }
}
