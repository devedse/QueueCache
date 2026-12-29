using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using QueueCache.Management;

namespace QueueCache.Operations;

/// <summary>A saved cache task for one volume, named by its GUID (<see cref="VolumeId"/>) so it follows the volume
/// rather than its letter. <see cref="Bytes"/> is the volume size; <see cref="Instance"/> is the PnP identity of
/// the disk that holds it.</summary>
public sealed record SavedConfiguration(int Version, string Volume, string Instance, long Bytes,
    CacheConfiguration Configuration, bool VolatileFlushAccepted, string VolumeId)
{
    public const int CurrentVersion = 2;

    /// <summary>
    /// Validates the persisted schema and its self-contained values. Matching the
    /// saved identity to the volume currently mounted at this letter happens during restore.
    /// </summary>
    public void Validate()
    {
        if (Version != CurrentVersion || Volume is null || Volume.Length != 2 || !char.IsAsciiLetter(Volume[0]) || Volume[1] != ':' ||
            string.IsNullOrWhiteSpace(Instance) || Instance.Length > 4096 || Bytes <= 0 || Configuration is null ||
            VolumeId is null || !Guid.TryParseExact(VolumeId, "B", out _))
            throw new InvalidDataException("Invalid or unsupported saved configuration.");
        Configuration.Validate(VolatileFlushAccepted);
    }

    /// <summary>True when this profile belongs to the volume with this GUID.</summary>
    public bool Matches(string volumeId) => string.Equals(VolumeId, volumeId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Restore-time identity check against the volume now mounted at <see cref="Volume"/>: its GUID and
    /// its disk's PnP instance. Not its size: Windows itself shrinks C: when an update needs a larger recovery
    /// partition, and a cache starts empty at every startup.</summary>
    public void CheckIdentity(string instance, string volumeId)
    {
        if (!Matches(volumeId))
            throw new IOException($"{Volume} is now a different volume from the one these settings were saved for.");
        if (!string.Equals(instance, Instance, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Windows now reports this volume on a different disk. To use a cache here, add it again.");
    }
}
/// <param name="MemoryShort">Refused only because too little RAM was available at that moment; trying again later can succeed.</param>
/// <param name="VolumeMissing">Windows has not made the volume available (yet), for example a slow or locked disk.</param>
public sealed record RestoreResult(string Volume, bool Applied, string Detail, string? VolumeId = null, bool MemoryShort = false, bool VolumeMissing = false);

public enum ProfileRestoreState { Restored, WaitingForMemory, NotRestored, WaitingForVolume }
/// <summary>What the broker's startup restore did with one saved profile in this Windows session
/// (#12). <see cref="RetryUntilUtc"/> is set while it waits for RAM or for the volume.</summary>
public sealed record ProfileRestoreStatus(string Volume, string VolumeId, ProfileRestoreState State, string Detail,
    DateTime UpdatedUtc, DateTime? RetryUntilUtc = null)
{
    /// <summary>Text for a volume list: null once the profile was restored.</summary>
    public string? Describe() => State switch
    {
        ProfileRestoreState.WaitingForMemory => $"waiting for free RAM, retrying until {RetryUntilUtc?.ToLocalTime():HH:mm}",
        ProfileRestoreState.WaitingForVolume => $"waiting for the volume, retrying until {RetryUntilUtc?.ToLocalTime():HH:mm}",
        ProfileRestoreState.NotRestored => "not restored at startup: " + Detail,
        _ => null
    };
}

/// <summary>Machine profiles use HKLM (administrator-writable), never user-writable startup scripts.
/// One value per volume, named by a hash of the volume GUID.</summary>
[SupportedOSPlatform("windows")]
public static class SavedConfigurations
{
    private const string KeyPath = @"SOFTWARE\QueueCache\Profiles";
    private const string RestoreKeyPath = @"SOFTWARE\QueueCache\ProfileRestore";

    internal static string ValueName(string volumeId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("VOLUME|" + volumeId.ToUpperInvariant())));

    public static void Remove(DiskTarget target)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(ValueName(target.VolumeId), throwOnMissingValue: false);
        ForgetRestore(target.VolumeId);
    }

    public static void Save(DiskTarget target, CacheConfiguration configuration, bool acceptVolatileFlush)
    {
        using var ownershipGate = ManagedDisks.ManagedDiskHostProtection.EnterPolicyGate();
        if (ManagedDisks.ManagedDiskHostProtection.OwnerOfVolume(target.VolumeId) is not null)
            throw new IOException("This volume belongs to a managed disk. Use disk cache/startup settings; a second generic startup profile is refused.");
        configuration.Validate(acceptVolatileFlush);
        if (target.VolumeId.Length == 0)
            throw new InvalidOperationException("The volume GUID is required to save a profile.");
        Write(new(SavedConfiguration.CurrentVersion, $"{target.Letter}:", target.Instance, target.Bytes,
            configuration, acceptVolatileFlush, target.VolumeId));
        ForgetRestore(target.VolumeId); // A startup result describes the profile that was replaced.
    }
    private static void Write(SavedConfiguration profile)
    {
        profile.Validate();
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.CreateSubKey(KeyPath, writable: true);
        key.SetValue(ValueName(profile.VolumeId), JsonSerializer.Serialize(profile), RegistryValueKind.String);
        key.Flush();
    }

    /// <summary>Every valid saved profile. One damaged registry value never hides the others: it is passed to
    /// <paramref name="unreadable"/> with its name, or skipped, and stays where it is.</summary>
    public static IReadOnlyList<SavedConfiguration> List(Action<string, Exception>? unreadable = null)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(KeyPath);
        if (key is null)
            return [];
        var profiles = new List<SavedConfiguration>();
        foreach (var name in key.GetValueNames())
        {
            if (TryParse(key.GetValueKind(name) == RegistryValueKind.String ? key.GetValue(name) as string : null, out var error) is { } profile)
                profiles.Add(profile);
            else
                unreadable?.Invoke(name, error!);
        }
        return profiles;
    }
    /// <summary>One stored profile, or null with the reason it cannot be used.</summary>
    internal static SavedConfiguration? TryParse(string? json, out Exception? error)
    {
        error = null;
        try
        {
            if (json is null || json.Length > 16384)
                throw new InvalidDataException("Invalid saved configuration.");
            var profile = JsonSerializer.Deserialize<SavedConfiguration>(json) ?? throw new InvalidDataException("Missing profile.");
            profile.Validate();
            return profile;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) // Parsing and value checks only: any failure means damaged.
        {
            error = ex;
            return null;
        }
    }

    public static bool IsSaved(string volumeId) => List().Any(profile => profile.Matches(volumeId));
    internal static void RemoveManagedVolume(string volumeId)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(KeyPath, true);
        key?.DeleteValue(ValueName(volumeId), false); key?.Flush();
        ForgetRestore(volumeId);
    }

    /// <param name="include">Restores only these profiles (a retry); null restores every profile.</param>
    /// <param name="onlyIfNoCache">A retry: leave a volume alone whose cache was set while the restore waited.</param>
    /// <param name="keepExisting">Whether this Windows session already restored is unknown: a volume that has a cache
    /// keeps it and counts as restored.</param>
    /// <param name="unreadable">Told about each damaged profile, which is skipped.</param>
    public static async Task<IReadOnlyList<RestoreResult>> RestoreAsync(IProgress<string>? progress = null, CancellationToken token = default,
        Func<SavedConfiguration, bool>? include = null, bool onlyIfNoCache = false, bool keepExisting = false, Action<string, Exception>? unreadable = null)
    {
        var results = new List<RestoreResult>();
        foreach (var profile in List(unreadable).Where(p => include?.Invoke(p) ?? true))
        {
            token.ThrowIfCancellationRequested();
            var volume = profile.Volume;
            try
            {
                if (ManagedDisks.ManagedDiskHostProtection.OwnerOfVolume(profile.VolumeId) is not null)
                    throw new IOException("Startup ownership belongs to the managed-disk broker; generic restore will not apply a duplicate profile.");
                // The profile follows its volume: Windows may have given it another letter since.
                DiskTarget target;
                try
                {
                    volume = StorageInventory.LetterOf(profile.VolumeId) ?? throw new IOException("Windows does not have this volume. Its disk may not be connected.");
                    target = await DiskTarget.InspectAsync(volume, token);
                }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or TimeoutException)
                {
                    results.Add(new(volume, false, ex.Message, profile.VolumeId, VolumeMissing: true));
                    continue;
                }
                profile.CheckIdentity(target.Instance, target.VolumeId);
                var detail = "";
                var applied = await Task.Run(() => TryRestore(target.Instance,
                    () => MayApply(onlyIfNoCache, keepExisting, () => HasCache(target), () => List().Contains(profile)),
                    () => detail = ApplyAtSize(profile, target.Bytes,
                        () => ConfigurationManager.Apply(target, profile.Configuration, profile.VolatileFlushAccepted, progress), Write)), token);
                if (!applied && keepExisting)
                {
                    results.Add(new(volume, true, "Kept the cache this volume already has.", profile.VolumeId));
                    continue;
                }
                if (!applied)
                {
                    results.Add(new(volume, false, "Its cache or saved settings changed meanwhile, so nothing was applied.", profile.VolumeId));
                    continue;
                }
                results.Add(new(volume, true, detail, profile.VolumeId));
            }
            catch (OperationCanceledException) { throw; }
            catch (InsufficientMemoryForCacheException ex) { results.Add(new(volume, false, ex.Message, profile.VolumeId, MemoryShort: true)); }
            catch (Exception ex) { results.Add(new(volume, false, ex.Message, profile.VolumeId)); }
        }
        return results;
    }
    /// <summary>Whether a restore may set this volume's cache: only while its profile is still saved, and in a retry or
    /// after a damaged startup record only while it has no cache.</summary>
    internal static bool MayApply(bool onlyIfNoCache, bool keepExisting, Func<bool> hasCache, Func<bool> stillSaved) =>
        stillSaved() && !((onlyIfNoCache || keepExisting) && hasCache());
    /// <summary>Applies a profile and, when its volume was resized since, saves it again with the current size.
    /// The cache runs either way, so failing to save that is only reported.</summary>
    internal static string ApplyAtSize(SavedConfiguration profile, long volumeBytes, Action apply, Action<SavedConfiguration> save)
    {
        apply();
        if (volumeBytes == profile.Bytes)
            return "Applied matching saved configuration.";
        var resized = FormattableString.Invariant(
            $"Applied the saved configuration. The volume changed from {profile.Bytes:N0} to {volumeBytes:N0} bytes since it was saved");
        try
        {
            save(profile with { Bytes = volumeBytes });
            return resized + ".";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return $"{resized}, but its new size could not be saved: {ex.Message}"; }
    }
    // Keep the retry decision and Apply on the same thread under the editor's
    // configuration mutex. Apply takes the same mutex recursively.
    internal static bool TryRestore(string instance, Func<bool> stillCurrent, Action apply)
    {
        using var gate = ConfigurationGate.Enter(instance);
        if (!stillCurrent()) return false;
        apply();
        return true;
    }

    private static bool HasCache(DiskTarget target)
    {
        using var device = new CacheDevice(target.Device);
        return device.GetWriteCacheState().BudgetBytes != 0;
    }

    /// <summary>The broker's startup restore results of this Windows session (HKLM, one value per profile).</summary>
    public static IReadOnlyList<ProfileRestoreStatus> ReadRestoreStatus()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(RestoreKeyPath);
        if (key is null)
            return [];
        var statuses = new List<ProfileRestoreStatus>();
        foreach (var name in key.GetValueNames())
        {
            if (key.GetValue(name) is not string json || json.Length > 16384)
                continue;
            ProfileRestoreStatus? status;
            try { status = JsonSerializer.Deserialize<ProfileRestoreStatus>(json); }
            catch (JsonException) { continue; } // Diagnostic only: an unreadable result is skipped.
            if (status is { VolumeId: not null, Volume: not null, Detail: not null } && ValueName(status.VolumeId) == name)
                statuses.Add(status);
        }
        return statuses;
    }
    internal static void RecordRestore(ProfileRestoreStatus status)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.CreateSubKey(RestoreKeyPath, writable: true);
        key.SetValue(ValueName(status.VolumeId), JsonSerializer.Serialize(status), RegistryValueKind.String);
        key.Flush();
    }
    /// <summary>A new Windows session starts without the previous session's results.</summary>
    internal static void ClearRestoreStatus()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        machine.DeleteSubKeyTree(RestoreKeyPath, throwOnMissingSubKey: false);
    }
    private static void ForgetRestore(string volumeId)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(RestoreKeyPath, writable: true);
        key?.DeleteValue(ValueName(volumeId), throwOnMissingValue: false);
    }
}
