using System.ComponentModel;
using System.Runtime.Versioning;
using QueueCache.Management;
using QueueCache.Operations;
using QueueCache.Operations.ManagedDisks;

namespace QueueCache.Desktop.Services;

// The view depends on task operations, never on a CLI process. This also lets
// headless UI tests exercise real screens without opening physical disks.
public sealed record CacheOrderingStatus(bool Enabled, bool SupportsSystemVolume);

public interface ICacheTaskService
{
    // One cache per volume; several volumes can share a disk.
    Task<IReadOnlyList<VolumeDescription>> ListAsync();
    Task<BrokerStartup> ReadStartupAsync() => Task.FromResult(BrokerStartup.Unknown);
    Task<IReadOnlyList<SavedConfiguration>> ListSavedAsync() => Task.FromResult<IReadOnlyList<SavedConfiguration>>([]);
    /// <summary>What this startup's restore did with each saved profile (waiting for RAM, not restored).</summary>
    Task<IReadOnlyList<ProfileRestoreStatus>> ListRestoreStatusAsync() => Task.FromResult<IReadOnlyList<ProfileRestoreStatus>>([]);
    Task<WriteCacheState> ReadAsync(VolumeDescription volume);
    /// <summary>How the cache's RAM is used, per 256 KiB chunk; null when the driver cannot report it.</summary>
    Task<CacheLayoutMap?> ReadLayoutMapAsync(VolumeDescription volume) => Task.FromResult<CacheLayoutMap?>(null);
    /// <summary>Whether the cache's write ordering is on; false when the driver cannot report it.</summary>
    Task<bool> ReadWriteOrderingAsync(VolumeDescription volume) => Task.FromResult(false);
    Task<CacheOrderingStatus> ReadOrderingStatusAsync(VolumeDescription volume) => ReadLegacyOrderingStatusAsync(volume);
    private async Task<CacheOrderingStatus> ReadLegacyOrderingStatusAsync(VolumeDescription volume) => new(await ReadWriteOrderingAsync(volume), false);
    bool IsPersistent(VolumeDescription volume);
    Task SaveAsync(VolumeDescription volume, CacheConfiguration configuration, bool persistent, IProgress<string> progress, bool addOnly);
    Task SetEnabledAsync(VolumeDescription volume, bool enabled, bool persistent);
    Task FlushAsync(VolumeDescription volume);
    Task DropCleanAsync(VolumeDescription volume);
    Task RemoveAsync(VolumeDescription volume);
    /// <summary>Retries the disk writes of a faulted cache after the disk problem is fixed.</summary>
    Task RetryAsync(VolumeDescription volume) => throw new NotSupportedException("Retry is unavailable in this service.");
    /// <summary>Detailed driver timing for this cache (runtime only; off after a restart).</summary>
    Task SetTimingAsync(VolumeDescription volume, bool enabled) => throw new NotSupportedException("Driver timing is unavailable in this service.");
    /// <summary>Serve cache hits on the calling thread (runtime only; on after a restart).</summary>
    Task SetCallerPathAsync(VolumeDescription volume, bool enabled) => throw new NotSupportedException("The caller path is unavailable in this service.");
    Task<DiskEjectPreview> PreviewEjectAsync(string volume) => throw new NotSupportedException("Disk eject is unavailable in this service.");
    Task<DiskEjectResult> EjectAsync(string volume, IProgress<string> progress, DiskEjectPreview? expected = null) => throw new NotSupportedException("Disk eject is unavailable in this service.");
    Task<WorkloadReport> TestAsync(string volume, bool benchmark, IProgress<string> progress, CancellationToken token);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsCacheTaskService : ICacheTaskService
{
    public Task<BrokerStartup> ReadStartupAsync() => Task.Run(() =>
    {
        try { return WindowsManagedBrokerService.ReadStartup(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1060) { return BrokerStartup.Stopped; }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException)
        {
            return BrokerStartup.Unknown; // A service query must not hide live volumes.
        }
    });
    public async Task<IReadOnlyList<VolumeDescription>> ListAsync() => await VolumeCatalog.ListAsync();
    public Task<IReadOnlyList<SavedConfiguration>> ListSavedAsync() => Task.Run<IReadOnlyList<SavedConfiguration>>(SavedConfigurations.List);
    public Task<IReadOnlyList<ProfileRestoreStatus>> ListRestoreStatusAsync() => Task.Run<IReadOnlyList<ProfileRestoreStatus>>(SavedConfigurations.ReadRestoreStatus);
    public Task<WriteCacheState> ReadAsync(VolumeDescription volume) => Task.Run(() =>
    {
        ValidateVolume(volume);
        using var device = new CacheDevice(volume.Volume);
        var state = device.GetWriteCacheState();
        var sampled = state.SupportsPerformance ? state with
        {
            Performance = device.GetPerformance()
        } : state;
        ValidateVolume(volume);
        return sampled;
    });
    public async Task<bool> ReadWriteOrderingAsync(VolumeDescription volume) => (await ReadOrderingStatusAsync(volume)).Enabled;
    public Task<CacheOrderingStatus> ReadOrderingStatusAsync(VolumeDescription volume) => Task.Run(() =>
    {
        ValidateVolume(volume);
        using var device = new CacheDevice(volume.Volume);
        var diagnostics = device.GetDiagnostics();
        return new CacheOrderingStatus(diagnostics.FlushOrder?.Mode is > 0, diagnostics.PagingOrder is not null);
    });
    public Task<CacheLayoutMap?> ReadLayoutMapAsync(VolumeDescription volume) => Task.Run<CacheLayoutMap?>(() =>
    {
        ValidateVolume(volume);
        using var device = new CacheDevice(volume.Volume);
        var capacity = device.GetWriteCacheState().PayloadCapacity;
        if (capacity == 0)
            return null;
        try
        {
            var before = device.GetWriteCacheState();
            var map = device.GetLayoutMap((int)(capacity / (256 * 1024)));
            var after = device.GetWriteCacheState();
            ValidateVolume(volume);
            return map.IsComplete && before.Instance == after.Instance && before.Generation == after.Generation &&
                map.Generation == after.Generation && after.PayloadCapacity == capacity ? map : null;
        }
        catch (Win32Exception) { return null; } // Older driver without the map.
    });
    private static void ValidateVolume(VolumeDescription volume)
    {
        if (!DiskTarget.ReadVolumeId(volume.Volume[0]).Equals(volume.VolumeId, StringComparison.OrdinalIgnoreCase))
            throw new IOException("This drive letter now identifies a different volume. Refresh the volume list.");
    }
    public bool IsPersistent(VolumeDescription volume) => SavedConfigurations.IsSaved(volume.VolumeId);
    public async Task SaveAsync(VolumeDescription volume, CacheConfiguration configuration, bool persistent, IProgress<string> progress, bool addOnly) =>
        // Choosing Fast in the editor is the desktop's explicit volatility acknowledgement.
        await CacheTasks.SaveAsync(volume.Volume, configuration, persistent, configuration.Preset == CachePreset.Fast, progress, expected: volume, addOnly: addOnly);
    public Task SetEnabledAsync(VolumeDescription volume, bool enabled, bool persistent) => CacheTasks.SetEnabledAsync(volume.Volume, enabled, persistent, expected: volume);
    public async Task FlushAsync(VolumeDescription volume) =>
        await CacheTasks.ControlAsync(volume.Volume, WriteCacheAction.Flush, expected: volume);
    // Clean blocks only: no drain, no effect on pending writes.
    public async Task DropCleanAsync(VolumeDescription volume) =>
        await CacheTasks.ControlAsync(volume.Volume, WriteCacheAction.DropClean, expected: volume);
    public Task RemoveAsync(VolumeDescription volume) => CacheTasks.RemoveAsync(volume.Volume, expected: volume);
    public async Task RetryAsync(VolumeDescription volume) =>
        await CacheTasks.ControlAsync(volume.Volume, WriteCacheAction.Retry, expected: volume);
    public async Task SetTimingAsync(VolumeDescription volume, bool enabled) =>
        await CacheTasks.ControlAsync(volume.Volume, WriteCacheAction.PerformanceTiming, value: enabled ? 1UL : 0UL, expected: volume);
    public async Task SetCallerPathAsync(VolumeDescription volume, bool enabled) =>
        await CacheTasks.ControlAsync(volume.Volume, WriteCacheAction.CallerPath, value: enabled ? 1UL : 0UL, expected: volume);
    public Task<DiskEjectPreview> PreviewEjectAsync(string volume) => DiskEjection.PreviewAsync(volume);
    public Task<DiskEjectResult> EjectAsync(string volume, IProgress<string> progress, DiskEjectPreview? expected = null) => DiskEjection.EjectAsync(volume, progress, expected: expected);
    public async Task<WorkloadReport> TestAsync(string volume, bool benchmark, IProgress<string> progress, CancellationToken token)
    {
        var target = await DiskTarget.InspectAsync(volume, token);
        return benchmark ? await DiskWorkloads.BenchmarkAsync(target, progress: progress, cancellationToken: token)
            : await DiskWorkloads.TestAsync(target, progress, token);
    }
}
