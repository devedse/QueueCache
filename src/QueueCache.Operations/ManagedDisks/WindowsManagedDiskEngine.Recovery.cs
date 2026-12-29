using System.ComponentModel;
using System.Runtime.Versioning;
using QueueCache.Management;

namespace QueueCache.Operations.ManagedDisks;

[SupportedOSPlatform("windows")]
public sealed partial class WindowsManagedDiskEngine
{
    /// <summary>How long startup keeps retrying what was refused only because RAM was short (#12) or because Windows
    /// did not have the volume or image yet.</summary>
    internal static readonly TimeSpan StartupRetry = TimeSpan.FromMinutes(10);
    private readonly HashSet<string> waitingProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> missingVolumes = new(StringComparer.OrdinalIgnoreCase); // With the last reason.
    private readonly HashSet<Guid> waitingDisks = [], missingImages = [];
    private DateTime retryUntilUtc;
    private bool shuttingDown; // Under the mutation lock: a save may end the handles of a program that keeps a file open.

    public async Task InitializeAsync(IProgress<ManagedDiskProgress>? progress = null, CancellationToken token = default)
    {
        await mutation.WaitAsync(token);
        retryUntilUtc = DateTime.UtcNow + StartupRetry;
        try
        {
            foreach (var entry in entries.Values)
            {
                var reconciled = false;
                try
                {
                    var newStartup = entry.Record.StartupSession != startupSession;
                    await ReconcileAsync(entry, token);
                    reconciled = true;
                    if (ManagedDiskStartup.ShouldStartAfterReconcile(entry.Record.Definition, newStartup, entry.Record.Runtime))
                        await StartCoreAsync(entry, progress, token);
                }
                catch (InsufficientMemoryForCacheException ex) when (WaitsForMemory(entry))
                {
                    // Refused before anything was allocated: it stays Stopped and RetryStartupAsync tries again.
                    WindowsManagedBrokerService.Log($"Managed disk {entry.Record.ResourceId}: {ex.Message} {MemoryBudget.DescribeAvailable()}. Retrying until {retryUntilUtc:u}.");
                    Update(entry, entry.Record with { LastError = WaitingForMemoryText(ex) });
                    waitingDisks.Add(entry.Record.ResourceId);
                }
                catch (Exception ex) when (reconciled && WaitsForMemory(entry) && MissingPath(entry) is not null)
                {
                    // The service starts with Windows, possibly before the drive that holds the image is there.
                    WindowsManagedBrokerService.Log($"Managed disk {entry.Record.ResourceId}: {ex.Message} Retrying until {retryUntilUtc:u}.");
                    Update(entry, entry.Record with { LastError = $"{WaitingForImage} {MissingPath(entry)}. QueueCache retries until {retryUntilUtc.ToLocalTime():HH:mm}." });
                    missingImages.Add(entry.Record.ResourceId);
                }
                catch (Exception ex) when (reconciled && WaitsForMemory(entry))
                {
                    // Nothing of it is open or in RAM, for example because its image was replaced: a normal Start, Recover or Forget works.
                    WindowsManagedBrokerService.Log($"Managed disk {entry.Record.ResourceId}: not started with Windows: {ex}");
                    Update(entry, entry.Record with { LastError = "Not started with Windows: " + ex.Message });
                }
                catch (Exception ex)
                {
                    var record = entry.Record;
                    var runtime = record.Runtime ?? new(record.ResourceId, startupSession, 1, record.Definition.Mode, ManagedDiskState.Blocked, 0, null);
                    Update(entry, record with { Runtime = runtime with { State = entry.Disk is null ? ManagedDiskState.Blocked : ManagedDiskState.RecoveryRequired }, LastError = ex.Message });
                }
            }
            using var provider = WindowsRamDisk.Connect();
            var unknown = provider.Enumerate().Where(n => !entries.ContainsKey(n.ResourceId)).ToArray();
            // Retain them untouched, but keep serving cataloged disks and restoring ordinary
            // saved profiles: an unrelated native object must not disable the whole broker.
            if (unknown.Length != 0)
                WindowsManagedBrokerService.Log("Uncataloged owned RAM objects are retained for recovery: " + string.Join(", ", unknown.Select(n => n.ResourceId)));
            // Managed resources own their image-volume profiles. Regular disks retain strict saved identities.
            var completed = store.ReadStartupSession(out var uncertain);
            if (uncertain)
                WindowsManagedBrokerService.Log("The startup record is damaged, for example by a power loss. Saved caches are restored where the volume has no cache yet, and the record is written again.");
            if (completed != startupSession)
            {
                try { SavedConfigurations.ClearRestoreStatus(); }
                catch (Exception ex) { WindowsManagedBrokerService.Log("Could not clear the previous startup restore results: " + ex.Message); }
                // After a damaged record this may be a service restart: a cache that exists keeps its current settings.
                var restored = await SavedConfigurations.RestoreAsync(token: token, keepExisting: uncertain, unreadable: LogUnreadableProfile);
                foreach (var result in restored)
                {
                    WindowsManagedBrokerService.Log($"Saved profile {result.Volume}: {result.Detail}" +
                        (result.MemoryShort ? $" {MemoryBudget.DescribeAvailable()}." : "") + (result.MemoryShort || result.VolumeMissing ? $" Retrying until {retryUntilUtc:u}." : ""));
                    TrackRestore(result);
                }
            }
            if (completed != startupSession || uncertain)
            {
                // The caches are restored: failing to record that must not stop the service.
                try { store.SaveStartupSession(startupSession); }
                catch (Exception ex) { WindowsManagedBrokerService.Log("Could not record the completed startup restore: " + ex.Message); }
            }
        }
        finally { mutation.Release(); }
    }
    private static void LogUnreadableProfile(string name, Exception ex) =>
        WindowsManagedBrokerService.Log($"Saved cache settings {name} are damaged and were skipped; other saved caches continue: {ex.Message}");
    private async Task ReconcileAsync(Entry entry, CancellationToken token)
    {
        using var measured = MeasureImages(entry);
        token.ThrowIfCancellationRequested(); var record = store.Read(entry.Record.ResourceId);
        var journal = store.ReadJournal(record.ResourceId, out var damaged);
        record = ManagedCheckpointReuse.ExcludeInterruptedCandidate(record, journal);
        if (damaged is not null)
        {
            // What the last operation did is unknown, so its possible target, the previous image, is never written again.
            WindowsManagedBrokerService.Log($"Managed disk {record.ResourceId}: its operation journal is damaged and starts again: {damaged.Message}");
            record = record with { PreviousImage = null };
            if (record.Runtime is null or { State: ManagedDiskState.Stopped })
                store.SaveJournal(new(Guid.NewGuid(), record.ResourceId, ManagedDiskJournalStage.Stopped, record.Runtime?.BootEpoch ?? startupSession, record.Runtime?.CreationGeneration ?? 1));
        }
        entry.Record = record;
        if (record.Definition.Mode != ManagedDiskMode.CachedVhdx)
        {
            entry.Provider ??= WindowsRamDisk.Connect();
            var native = entry.Provider.Enumerate().SingleOrDefault(n => n.ResourceId == record.ResourceId);
            if (native is null)
            {
                entry.Disk?.Dispose(); entry.Disk = null; entry.Provider.Dispose(); entry.Provider = null; entry.Published = false;
                var runtime = record.Runtime ?? new(record.ResourceId, startupSession, 1, record.Definition.Mode, ManagedDiskState.Stopped, 0, null);
                var precedingCreation = record.Native is not null || record.PhysicalDiskNumber is not null || runtime.State != ManagedDiskState.Stopped;
                Update(entry, record with { Native = null, PhysicalDiskNumber = null, VolumePath = null, StartupSession = startupSession,
                    Runtime = runtime with { State = ManagedDiskState.Stopped, Volume = null },
                    LastError = precedingCreation ? "The preceding RAM creation is no longer present. Volatile contents/changes since the last save may be unavailable; any committed image is retained. No save was inferred from its disappearance." : null });
                return;
            }
            if (record.Native is null || record.Runtime is null) throw new IOException("Live RAM has no durable creation identity. Restore its matching catalog before mutating it.");
            native.RequireSameCreation(record.Native);
            if ((native.Flags & RamDiskFlags.Frozen) != 0)
            {
                if (journal is null || native.FreezeOwner != journal.OperationId || native.BootEpoch != journal.BootEpoch || native.CreationGeneration != journal.CreationGeneration)
                    throw new IOException("A native stable-view owner does not match the durable journal. RAM is retained and mutation is blocked.");
                if (journal.Candidate?.Digest is not null)
                {
                    var candidate = await VerifyCandidateAsync(journal.Candidate.Identity.Path, journal.Candidate.Digest, token);
                    if (!candidate.SameImage(journal.Candidate.Identity)) throw new IOException("The journal candidate identity changed.");
                    // A verified candidate alone never changes the committed startup source.
                    if (record.CommittedImage?.Identity.SameImage(candidate) == true && record.CommittedImage.Digest != journal.Candidate.Digest)
                        throw new IOException("Catalog and candidate digests disagree; pointer recovery is blocked.");
                }
                native = entry.Provider.Thaw(native, journal.OperationId);
            }
            entry.Disk?.Dispose(); entry.Disk = null;
            entry.Published = (native.Flags & RamDiskFlags.Published) != 0;
            if (!entry.Published)
                throw new IOException("An interrupted unpublished creation is retained. Explicitly discard that owned creation before retrying; it cannot be adopted as Ready.");
            entry.Disk = await WindowsDiskStorage.ResolveRamAsync(entry.Provider, native, token);
            if (ManagedDiskStartup.IsIncompleteCreation(record))
            {
                Update(entry, record with { Native = native, PhysicalDiskNumber = entry.Disk.Number,
                    Runtime = record.Runtime with { State = ManagedDiskState.RecoveryRequired },
                    LastError = "The published RAM creation has no completed filesystem binding. Explicitly discard this owned creation; no format or load was performed." });
                return;
            }
            var volume = await entry.Disk.WaitVolumeAsync(token);
            if (record.GptDiskId is null || entry.Disk.Layout().DiskId != record.GptDiskId ||
                record.VolumePath is null || !volume.Equals(record.VolumePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The live RAM layout/volume differs from its catalog. No format or reload was performed.");
            ManagedDiskHostProtection.RegisterVolume(record.ResourceId, volume);
            if (!ManagedDiskStartup.CanAdoptReady(record, journal))
            {
                Update(entry, record with { Native = native, PhysicalDiskNumber = entry.Disk.Number,
                    Runtime = record.Runtime with { State = ManagedDiskState.RecoveryRequired },
                    LastError = "An interrupted creation/format lacks a completed Ready boundary. The owned disk is retained; explicitly stop it or reformat with fresh erase consent." });
                return;
            }
            Update(entry, record with { Native = native, PhysicalDiskNumber = entry.Disk.Number,
                Runtime = record.Runtime with { State = ManagedDiskState.Ready, WriteGeneration = native.WriteGeneration, Volume = record.Definition.PreferredLetter + ":" }, LastError = null });
            if (record.StartupSession != startupSession)
            {
                // This is a proven new Windows startup, including Fast Startup. Same-session
                // sleep/hibernate and broker restarts retain the original startup classifier.
                await StopCoreAsync(entry, ManagedDiskStopIntent.DiscardThenStop, acceptDiscard: true, null, token);
                Update(entry, entry.Record with { StartupSession = startupSession });
            }
            else
            {
                WindowsDiskStorage.AssignLetter(volume, record.Definition.PreferredLetter);
                RamDirectBinding.Enable(record.Definition, volume);
            }
        }
        else
        {
            if (record.OriginalSource is null)
            {
                var runtime = record.Runtime ?? new(record.ResourceId, startupSession, 1, record.Definition.Mode, ManagedDiskState.Stopped, 0, null);
                Update(entry, record with { Runtime = runtime with { State = ManagedDiskState.Stopped, Volume = null }, StartupSession = startupSession }); return;
            }
            if (entry.Image is null && ManagedDiskPaths.IsMissing(record.OriginalSource.Path))
            {
                // Windows never keeps a disk attached without its file, so nothing is open: it can be started once the file is back, or forgotten.
                entry.Dispose(); entry.Disk = null; entry.Paths = null;
                var runtime = record.Runtime ?? new(record.ResourceId, startupSession, 1, record.Definition.Mode, ManagedDiskState.Stopped, 0, null);
                Update(entry, record with { PhysicalDiskNumber = null, VolumePath = null, StartupSession = startupSession,
                    Runtime = runtime with { State = ManagedDiskState.Stopped, Volume = null },
                    LastError = $"Its image file is missing: {record.OriginalSource.Path}. Connect its drive or put the file back, then start the disk." });
                return;
            }
            entry.Paths ??= ManagedDiskHostProtection.Pin(Path.GetDirectoryName(record.OriginalSource.Path)!, true);
            entry.Image ??= WindowsVirtualDisk.Open(record.OriginalSource.Path, false, false);
            string physicalPath;
            try { physicalPath = entry.Image.PhysicalPath(); }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 55 or 1167 or 2)
            {
                entry.Dispose(); entry.Image = null; entry.Disk = null; entry.Paths = null;
                Update(entry, record with { PhysicalDiskNumber = null, VolumePath = null, StartupSession = startupSession,
                    Runtime = record.Runtime! with { State = ManagedDiskState.Stopped, Volume = null } }); return;
            }
            if (record.Runtime is null || record.PhysicalDiskNumber is null)
                throw new IOException("An attached image lacks durable ownership evidence. It was not detached or adopted.");
            if (record.StartupSession != startupSession && !ManagedDiskStartup.IsPreviousHybridStartup(record.StartupSession, startupSession, hybridTransitions))
                throw new IOException("The attached image is not from the immediately preceding native hybrid startup. It was not detached or adopted.");
            entry.Image.AdoptAttached(); entry.Disk?.Dispose(); entry.Disk = WindowsDiskStorage.Open(physicalPath, true);
            ManagedDiskStartup.RequireAttachedImageIdentity(record, WindowsVirtualDisk.Inspect(record.OriginalSource.Path, true),
                entry.Disk.Number, entry.Disk.CapacityBytes, entry.Disk.SectorBytes);
            if (ManagedDiskStartup.IsIncompleteCreation(record))
            {
                Update(entry, record with { Runtime = record.Runtime with { State = ManagedDiskState.RecoveryRequired },
                    LastError = "The owned image has an incomplete filesystem binding. Explicitly stop/detach it; image bytes are retained and no format was performed." });
                return;
            }
            if (entry.Disk.Layout().DiskId != record.GptDiskId) throw new IOException("The attached image layout changed.");
            var volume = await entry.Disk.WaitVolumeAsync(token);
            if (!volume.Equals(record.VolumePath, StringComparison.OrdinalIgnoreCase)) throw new IOException("The attached image volume changed.");
            ManagedDiskHostProtection.RegisterVolume(record.ResourceId, volume);
            if (!ManagedDiskStartup.CanAdoptReady(record, journal))
            {
                Update(entry, record with { Runtime = record.Runtime with { State = ManagedDiskState.RecoveryRequired },
                    LastError = "An interrupted creation/format is retained without being declared Ready. Stop the owned image or explicitly reformat it." });
                return;
            }
            if (record.StartupSession != startupSession)
            {
                // Fast Startup may preserve a permanent VHDX attachment. After exact
                // image/physical/GPT/volume/Ready-journal validation, stop/drain that
                // owned attachment before reopening the remembered startup recipe.
                Update(entry, record with { Runtime = record.Runtime with { State = ManagedDiskState.Ready }, LastError = null });
                await StopCoreAsync(entry, ManagedDiskStopIntent.DrainThenDetach, acceptDiscard: false, null, token);
                Update(entry, entry.Record with { StartupSession = startupSession });
            }
            else
            {
                WindowsDiskStorage.AssignLetter(volume, record.Definition.PreferredLetter);
                await CacheTasks.SaveAsync(record.Definition.PreferredLetter + ":", record.Definition.Cache!, false, record.Definition.AcceptVolatileWrites, token: token, managedOwner: record.ResourceId);
                Update(entry, record with { Runtime = record.Runtime with { State = ManagedDiskState.Ready }, LastError = null });
            }
        }
        var current = entry.Record.Runtime!;
        store.SaveJournal(new(Guid.NewGuid(), record.ResourceId, current.State == ManagedDiskState.Stopped ? ManagedDiskJournalStage.Stopped : ManagedDiskJournalStage.Ready,
            current.BootEpoch, current.CreationGeneration));
    }
    /// <summary>A RAM disk refused before allocating anything stays Stopped, so it can simply be started again.</summary>
    private static bool WaitsForMemory(Entry entry) =>
        entry.Provider is null && entry.Image is null && entry.Disk is null && entry.Record.Runtime?.State == ManagedDiskState.Stopped;
    private string WaitingForMemoryText(Exception refusal) =>
        $"Waiting for free RAM to start; QueueCache retries until {retryUntilUtc.ToLocalTime():HH:mm}. {refusal.Message}";
    private const string WaitingForImage = "Waiting for its drive before this disk can start:";
    private static string? MissingPath(Entry entry) => ManagedDiskStartup.MissingPath(entry.Record, ManagedDiskPaths.IsMissing);
    /// <summary>Records a result and remembers what to retry. Says whether it differs from what the profile waited for.</summary>
    private bool TrackRestore(RestoreResult result)
    {
        if (result.VolumeId is not { } id)
            return true;
        var waited = waitingProfiles.Remove(id) ? ProfileRestoreState.WaitingForMemory
            : missingVolumes.Remove(id) ? ProfileRestoreState.WaitingForVolume : (ProfileRestoreState?)null;
        if (result.MemoryShort)
            waitingProfiles.Add(id);
        else if (result.VolumeMissing)
            missingVolumes[id] = result.Detail;
        var state = result.MemoryShort ? ProfileRestoreState.WaitingForMemory : result.VolumeMissing ? ProfileRestoreState.WaitingForVolume : (ProfileRestoreState?)null;
        if (state is not null && state == waited)
            return false;
        RecordRestore(result, state is null ? null : retryUntilUtc);
        return true;
    }
    private static void RecordRestore(RestoreResult result, DateTime? retryUntil)
    {
        if (result.VolumeId is null)
            return;
        var state = result.Applied ? ProfileRestoreState.Restored : retryUntil is null ? ProfileRestoreState.NotRestored
            : result.VolumeMissing ? ProfileRestoreState.WaitingForVolume : ProfileRestoreState.WaitingForMemory;
        try { SavedConfigurations.RecordRestore(new(result.Volume, result.VolumeId, state, result.Detail, DateTime.UtcNow, retryUntil)); }
        catch (Exception ex) { WindowsManagedBrokerService.Log($"Could not record the startup restore result of {result.Volume}: {ex.Message}"); }
    }

    /// <summary>Retries what startup refused only because RAM was short at that moment (#12) or because Windows did
    /// not have its volume or image yet, for 10 minutes. Anything else that changes them meanwhile (a new
    /// setting, a manual start or stop) ends the retry for that one. Stops with <paramref name="token"/>.</summary>
    public async Task RetryStartupAsync(CancellationToken token)
    {
        bool Missing() => missingVolumes.Count + missingImages.Count != 0;
        bool Waiting() => Missing() || waitingProfiles.Count + waitingDisks.Count != 0;
        var lastDetail = "";
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var memoryRetry = TimeSpan.Zero;
        try
        {
            while (Waiting() && DateTime.UtcNow < retryUntilUtc)
            {
                await Task.Delay(ManagedDiskStartup.RetryDelay(Missing(), waited.Elapsed), token);
                // Looking for a volume is cheap; what waits for RAM keeps its slower pace.
                var retryMemory = waited.Elapsed >= memoryRetry;
                if (retryMemory)
                    memoryRetry = waited.Elapsed + ManagedDiskStartup.RetryDelay(false, waited.Elapsed) - TimeSpan.FromSeconds(1);
                await mutation.WaitAsync(token);
                try { lastDetail = await RetryStartupOnceAsync(retryMemory, token) ?? lastDetail; }
                finally { mutation.Release(); }
            }
            if (Waiting())
                await GiveUpAsync($"RAM stayed short for {StartupRetry.TotalMinutes:0} minutes after startup. {lastDetail}".TrimEnd());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (Waiting())
                await GiveUpAsync("The QueueCache service stopped while it waited for free RAM.");
        }
        catch (Exception ex)
        {
            WindowsManagedBrokerService.Log("Retrying the startup restore failed: " + ex);
            await GiveUpAsync("Retrying failed: " + ex.Message);
        }
    }
    /// <summary>One retry pass under the mutation lock. Returns the latest RAM refusal, if any.</summary>
    private async Task<string?> RetryStartupOnceAsync(bool retryMemory, CancellationToken token)
    {
        string? refusal = null;
        if (missingVolumes.Count != 0 || retryMemory && waitingProfiles.Count != 0)
        {
            var saved = SavedConfigurations.List().Select(p => p.VolumeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            waitingProfiles.IntersectWith(saved); // Removed meanwhile.
            foreach (var id in missingVolumes.Keys.Where(id => !saved.Contains(id)).ToArray())
                missingVolumes.Remove(id);
            var due = missingVolumes.Keys.Concat(retryMemory ? waitingProfiles : []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var result in await SavedConfigurations.RestoreAsync(token: token, include: p => due.Contains(p.VolumeId), onlyIfNoCache: true))
            {
                if (result.MemoryShort)
                    refusal = $"{result.Detail} {MemoryBudget.DescribeAvailable()}.";
                if (TrackRestore(result))
                    WindowsManagedBrokerService.Log($"Saved profile {result.Volume}, retried: {result.Detail}");
            }
        }
        foreach (var id in missingImages.Concat(retryMemory ? waitingDisks : []).ToArray())
        {
            if (!entries.TryGetValue(id, out var entry) || !WaitsForMemory(entry) || entry.Record.LastError?.StartsWith("Waiting for ", StringComparison.Ordinal) != true)
            {
                waitingDisks.Remove(id); missingImages.Remove(id); // Started, stopped or removed by its owner meanwhile.
                continue;
            }
            if (missingImages.Contains(id) && MissingPath(entry) is not null)
                continue;
            try
            {
                await StartCoreAsync(entry, null, token);
                waitingDisks.Remove(id); missingImages.Remove(id);
                WindowsManagedBrokerService.Log($"Managed disk {id}: started after waiting.");
            }
            catch (InsufficientMemoryForCacheException ex) when (WaitsForMemory(entry))
            {
                missingImages.Remove(id); waitingDisks.Add(id);
                refusal = $"{ex.Message} {MemoryBudget.DescribeAvailable()}.";
                Update(entry, entry.Record with { LastError = WaitingForMemoryText(ex) });
            }
            catch (Exception ex)
            {
                // StartCoreAsync recorded the outcome (Stopped or RecoveryRequired) and its error, unless it was refused before starting.
                waitingDisks.Remove(id); missingImages.Remove(id);
                if (WaitsForMemory(entry))
                    Update(entry, entry.Record with { LastError = "Not started with Windows: " + ex.Message });
                WindowsManagedBrokerService.Log($"Managed disk {id}: starting after waiting failed: {ex.Message}");
            }
        }
        return refusal;
    }
    private async Task GiveUpAsync(string memoryDetail)
    {
        foreach (var (volumeId, detail) in waitingProfiles.Select(id => (id, memoryDetail)).Concat(missingVolumes.Select(m => (m.Key, m.Value))).ToArray())
        {
            var profile = SavedConfigurations.List().FirstOrDefault(p => p.Matches(volumeId));
            if (profile is not null)
                RecordRestore(new(profile.Volume, false, detail, volumeId), null);
            WindowsManagedBrokerService.Log($"Saved profile {profile?.Volume ?? volumeId}: not restored. {detail}");
        }
        waitingProfiles.Clear(); missingVolumes.Clear();
        if (waitingDisks.Count + missingImages.Count == 0)
            return;
        // Shutdown may hold the lock for its saves; the record then keeps its waiting text until the next start.
        if (!await mutation.WaitAsync(TimeSpan.FromSeconds(10)))
            return;
        try
        {
            foreach (var id in waitingDisks.Concat(missingImages))
                if (entries.TryGetValue(id, out var entry) && WaitsForMemory(entry))
                {
                    var detail = missingImages.Contains(id) ? $"Not started with Windows: {MissingPath(entry) ?? "its image"} was not available. Connect its drive or put the file back, then start the disk."
                        : $"Not started: {memoryDetail} Start it once RAM is free.";
                    Update(entry, entry.Record with { LastError = detail });
                    WindowsManagedBrokerService.Log($"Managed disk {id}: {detail}");
                }
            waitingDisks.Clear(); missingImages.Clear();
        }
        finally { mutation.Release(); }
    }

    /// <summary>Windows is shutting down: save each image in RAM that saves at shutdown and has changes since
    /// its last save, for at most an hour (#22): <paramref name="token"/> is cancelled when a save stops making
    /// progress or the hour is up (the broker's watchdog reads <paramref name="progress"/>; <paramref name="stopReason"/>
    /// says which). An unfinished save is never used; the image then starts from its previous save. Each
    /// outcome is kept as LastShutdownSave.</summary>
    public async Task AttemptShutdownSavesAsync(IProgress<ManagedDiskProgress>? progress, CancellationToken token, Func<string?>? stopReason = null)
    {
        await mutation.WaitAsync(token);
        shuttingDown = true;
        try
        {
            foreach (var entry in entries.Values.Where(e => e.Record.Definition.Mode == ManagedDiskMode.ImageInRam && e.Record.Definition.SaveDuringShutdown && e.Record.Runtime?.State == ManagedDiskState.Ready))
            {
                var id = entry.Record.ResourceId;
                if (!ChangedSinceSave(entry))
                {
                    WindowsManagedBrokerService.Log($"Managed disk {id}: no changes since its last save; nothing to save at shutdown.");
                    continue;
                }
                var started = System.Diagnostics.Stopwatch.StartNew();
                WindowsManagedBrokerService.Log($"Managed disk {id}: saving {entry.Record.Definition.CapacityBytes >> 20} MiB at shutdown.");
                try
                {
                    await SaveCoreAsync(entry, null, true, progress, token);
                    Update(entry, entry.Record with { LastShutdownSave = new(DateTimeOffset.UtcNow, true, started.Elapsed, entry.Record.LastSave?.Bytes ?? 0, null) });
                    WindowsManagedBrokerService.Log($"Managed disk {id}: saved at shutdown in {started.Elapsed.TotalSeconds:0} s.");
                }
                catch (Exception ex)
                {
                    var detail = (token.IsCancellationRequested ? (stopReason?.Invoke() ?? "The save stopped making progress") + ", so Windows shut down without it. " : "") + ex.Message;
                    Update(entry, entry.Record with { LastError = "Shutdown save attempt failed; last committed image retained: " + detail,
                        LastShutdownSave = new(DateTimeOffset.UtcNow, false, started.Elapsed, 0, detail) });
                    WindowsManagedBrokerService.Log($"Managed disk {id}: shutdown save failed after {started.Elapsed.TotalSeconds:0} s: {detail}");
                }
                if (token.IsCancellationRequested) break;
            }
        }
        finally { mutation.Release(); }
    }
    /// <summary>False only when the RAM disk's live write generation equals the one its last save froze.</summary>
    private static bool ChangedSinceSave(Entry entry)
    {
        var saved = entry.Record.Runtime?.SavedGeneration;
        if (saved is null || entry.Provider is null || entry.Record.Native is null)
            return true;
        try { return entry.Provider.Query(entry.Record.Native).WriteGeneration != saved; }
        catch (Exception) { return true; } // Unknown: save.
    }
}
