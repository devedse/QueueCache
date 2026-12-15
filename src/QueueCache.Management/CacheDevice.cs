using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace QueueCache.Management;

/// <summary>Management surface. Mutations require an explicitly read/write handle; lifetime remains in the driver.</summary>
[SupportedOSPlatform("windows")]
public sealed class CacheDevice : IDisposable
{
    public const uint StatisticsIoctl = (0x8844u << 16) | (0xD01u << 2);
    public const uint WriteStateIoctl = (0x8844u << 16) | (0xD10u << 2);
    public const uint WriteControlIoctl = (0x8844u << 16) | (3u << 14) | (0xD11u << 2);
    public const uint DiagnosticsIoctl = (0x8844u << 16) | (0xD12u << 2);
    public const uint ExtendedStateIoctl = (0x8844u << 16) | (0xD13u << 2);
    public const uint ReadWriteStateIoctl = (0x8844u << 16) | (0xD14u << 2);
    public const uint OptionsIoctl = (0x8844u << 16) | (3u << 14) | (0xD15u << 2);
    public const uint PerformanceIoctl = (0x8844u << 16) | (0xD16u << 2);
    public const uint SpecialRangesIoctl = (0x8844u << 16) | (3u << 14) | (0xD17u << 2);
    public const uint LayoutMapIoctl = (0x8844u << 16) | (0xD1Au << 2);
    private readonly SafeFileHandle handle;
    private readonly bool ownsHandle = true;

    public CacheDevice(string device, bool writable = false)
        : this(DevicePath.NormalizeVolume(device), writable, validatedPath: true) { }

    /// <summary>For an already resolved volume identity, including controlled no-letter initialization.</summary>
    public static CacheDevice OpenVolumeName(string volumeName, bool writable = false)
    {
        const string prefix = @"\\?\Volume";
        if (!volumeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !volumeName.EndsWith('\\') ||
            !Guid.TryParseExact(volumeName[prefix.Length..^1], "B", out var id))
            throw new ArgumentException("A canonical Windows volume GUID name is required.");
        return new CacheDevice(prefix + id.ToString("B"), writable, validatedPath: true);
    }

    /// <summary>Uses a caller-owned volume handle: a FSCTL_LOCK_VOLUME holder is the only handle that can reach a locked volume.</summary>
    public static CacheDevice ForLockedHandle(SafeFileHandle lockedVolume, string path) => new(lockedVolume, path);
    private CacheDevice(SafeFileHandle borrowed, string path) { handle = borrowed; Path = path; ownsHandle = false; }

    private CacheDevice(string path, bool writable, bool validatedPath)
    {
        _ = validatedPath;
        Path = path;
        handle = Native.CreateFileW(Path, writable ? 0xC0000000u : 0, 1 | 2 | 4, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, $"Cannot open {Path}: {new Win32Exception(error).Message}");
        }
    }

    public string Path
    {
        get;
    }

    public CachePerformance GetPerformance()
    {
        // Never send a new, potentially barrier-like IOCTL to an old driver.
        if (!GetWriteCacheState().SupportsPerformance)
            throw new NotSupportedException("Driver does not advertise performance telemetry.");
        var data = new byte[CachePerformance.WireSize];
        if (!Native.DeviceIoControl(handle, PerformanceIoctl, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Advertised performance telemetry unavailable.");
        if (returned > data.Length)
            throw new InvalidDataException("Invalid performance snapshot length.");
        return CachePerformance.Decode(data.AsSpan(0, (int)returned));
    }

    /// <summary>Per-chunk usage map; chunks = payload capacity / 256 KiB. Requires a driver with layout map V1.</summary>
    public CacheLayoutMap GetLayoutMap(int chunks)
    {
        var data = new byte[CacheLayoutMap.HeaderSize + 4 * chunks];
        if (!Native.DeviceIoControl(handle, LayoutMapIoctl, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cache layout map unavailable (requires a newer driver).");
        return CacheLayoutMap.Decode(data.AsSpan(0, (int)returned));
    }

    public CacheDiagnostics GetDiagnostics()
    {
        var data = new byte[CacheDiagnostics.CurrentWireSize];
        if (!Native.DeviceIoControl(handle, DiagnosticsIoctl, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cache diagnostics unavailable (requires matching new driver).");
        if (returned > data.Length)
            throw new InvalidDataException("Invalid diagnostics length.");
        return CacheDiagnostics.Decode(data.AsSpan(0, (int)returned));
    }

    public WriteCacheState GetWriteCacheState()
    {
        var data = new byte[WriteCacheState.WireSize];
        if (!Native.DeviceIoControl(handle, WriteStateIoctl, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Write-cache state unavailable.");
        if (returned != data.Length)
            throw new InvalidDataException("Invalid write-cache snapshot length.");
        var legacy = WriteCacheState.Decode(data);
        if (legacy.SupportsReadWrite)
        {
            var current = new byte[WriteCacheState.ReadWriteWireSize];
            if (!Native.DeviceIoControl(handle, ReadWriteStateIoctl, IntPtr.Zero, 0, current, (uint)current.Length, out var count, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Advertised read/write cache state unavailable.");
            if (count != current.Length)
                throw new InvalidDataException("Invalid read/write snapshot length.");
            return WriteCacheState.DecodeReadWrite(current);
        }
        // Never probe an unknown IOCTL on an old driver: unknown controls may be
        // real drain barriers. New drivers advertise extended state in flag 64.
        if ((legacy.Flags & 64) != 0)
        {
            var extended = new byte[WriteCacheState.ExtendedWireSize];
            if (Native.DeviceIoControl(handle, ExtendedStateIoctl, IntPtr.Zero, 0, extended, (uint)extended.Length, out var count, IntPtr.Zero))
            {
                if (count != extended.Length)
                    throw new InvalidDataException("Invalid extended snapshot length.");
                return WriteCacheState.DecodeExtended(extended);
            }
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, "Advertised extended cache state unavailable.");
        }
        return legacy;
    }

    public void Control(WriteCacheAction action, ulong budgetBytes = 0, ulong value = 0)
    {
        if (!Enum.IsDefined(action))
            throw new ArgumentOutOfRangeException(nameof(action));
        var command = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(command, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(4), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(8), (uint)action);
        BinaryPrimitives.WriteUInt64LittleEndian(command.AsSpan(16), budgetBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(command.AsSpan(24), value);
        if (!Native.DeviceIoControlCommand(handle, WriteControlIoctl, command, (uint)command.Length, IntPtr.Zero, 0, out var returned, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            switch (LabControls.Resolve(action, value, error, ReportsDistribution))
            {
                case LabControls.Outcome.AlreadyClear:
                    return; // A Distribution build has no delay, fault or gate to clear.
                case LabControls.Outcome.Unavailable:
                    throw new LabControlsUnavailableException(LabControls.Describe(action), new Win32Exception(error));
            }
            throw new Win32Exception(error, CacheControlFailure.Message(action, error));
        }
        if (returned != 0)
            throw new InvalidDataException("Unexpected cache control response.");
    }
    /// <summary>T085: replace one driver range set (see <see cref="SpecialRangeKind"/>); an empty list clears it.</summary>
    public void SetSpecialRanges(IReadOnlyList<DiskRange> ranges, SpecialRangeKind kind, ulong generation = 0)
    {
        var data = SpecialRangeMap.Encode(ranges, kind, generation);
        if (!Native.DeviceIoControlCommand(handle, SpecialRangesIoctl, data, (uint)data.Length, IntPtr.Zero, 0, out var returned, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            if (kind == SpecialRangeKind.LabPaging && error == LabControls.NotSupportedError && ReportsDistribution())
                throw new LabControlsUnavailableException("synthetic page-file ranges (LabPaging)", new Win32Exception(error));
            throw new Win32Exception(error, "Special-file range map update failed.");
        }
        if (returned != 0)
            throw new InvalidDataException("Unexpected special-range response.");
    }
    // Stabilization R12: read only after the driver refused a lab control as unsupported. A state that cannot be read
    // is not taken for a Distribution build, so the original refusal is reported.
    private bool ReportsDistribution()
    {
        try { return GetWriteCacheState().DistributionBuild; }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException) { return false; }
    }
    public void SetOptions(CacheOptions options)
    {
        var data = options.Encode();
        var state = GetWriteCacheState();
        if (!state.SupportsReadWrite)
            throw new NotSupportedException("Install the read/write-cache driver and restart Windows first.");
        if ((options.Drain == DrainAlgorithm.Deferred || options.MaxDirtyAgeMs > 300000) && !state.SupportsDeferredDrain)
            throw new NotSupportedException("The loaded driver does not support Deferred draining/one-hour ages. Install the newer driver and restart Windows first.");
        if (!Native.DeviceIoControlCommand(handle, OptionsIoctl, data, (uint)data.Length, IntPtr.Zero, 0, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cache policy update failed.");
        if (returned != 0)
            throw new InvalidDataException("Unexpected policy response.");
    }

    /// <summary>Direct access state of a volume on a QueueCache RAM disk.</summary>
    public RamDirectState GetRamDirectState()
    {
        var data = new byte[RamDirectState.WireSize];
        if (!Native.DeviceIoControl(handle, RamDirectState.StateIoctl, IntPtr.Zero, 0, data, (uint)data.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Direct access state unavailable (requires the matching driver).");
        return RamDirectState.Decode(data.AsSpan(0, (int)returned));
    }
    /// <summary>Asks the volume filter to serve this RAM-disk volume directly. Requires a writable handle;
    /// the returned state says what was enabled and why anything was not.</summary>
    public RamDirectState BindRamDirect(bool readsOnly)
    {
        var request = RamDirectState.BindRequest(readsOnly);
        var data = new byte[RamDirectState.WireSize];
        if (!Native.DeviceIoControlExchange(handle, RamDirectState.BindIoctl, request, (uint)request.Length, data, (uint)data.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Direct access request failed (requires the matching driver).");
        return RamDirectState.Decode(data.AsSpan(0, (int)returned));
    }

    public CacheStatistics GetStatistics()
    {
        var data = new byte[CacheStatistics.WireSize];
        if (!Native.DeviceIoControl(handle, StatisticsIoctl, IntPtr.Zero, 0, data,
                (uint)data.Length, out var returned, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, $"QueueCache statistics unavailable for {Path}: {new Win32Exception(error).Message}");
        }
        if (returned > data.Length)
            throw new InvalidDataException("Driver returned an invalid response length.");
        return CacheStatistics.Decode(data.AsSpan(0, (int)returned));
    }

    public static IReadOnlyList<string> EnumerateDevices()
    {
        for (var length = 32768; length <= 1048576; length *= 2)
        {
            var buffer = new char[length];
            var count = Native.QueryDosDeviceW(null, buffer, buffer.Length);
            if (count != 0)
                return new string(buffer, 0, (int)count).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Where(n => n.Length == 2 && char.IsAsciiLetter(n[0]) && n[1] == ':')
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var error = Marshal.GetLastWin32Error();
            if (error != 122)
                throw new Win32Exception(error);
        }
        throw new IOException("Device-name buffer exceeded 1 MiB.");
    }

    public void Dispose() { if (ownsHandle) handle.Dispose(); }

    private static class Native
    {
        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControlCommand(SafeFileHandle device, uint code, byte[] input,
            uint inputLength, IntPtr output, uint outputLength, out uint returned, IntPtr overlapped);
        [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControlExchange(SafeFileHandle device, uint code, byte[] input,
            uint inputLength, [Out] byte[] output, uint outputLength, out uint returned, IntPtr overlapped);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        internal static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input,
            uint inputLength, [Out] byte[] output, uint outputLength, out uint returned, IntPtr overlapped);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        internal static extern uint QueryDosDeviceW(string? name, [Out] char[] target, int capacity);
    }
}

/// <summary>The text of a refused <see cref="CacheDevice.Control"/> request, by its action and Win32 error.</summary>
public static class CacheControlFailure
{
    /// <summary>ERROR_NOT_READY, which Configure returns only on a volume that the driver attached without its
    /// shutdown notification (stabilization R9): the volume works without a cache, and caching is refused because the
    /// shutdown request that writes a cache's data to the disk would not reach it.</summary>
    public const int CachingUnavailable = 21;

    public static string Message(WriteCacheAction action, int error) =>
        action == WriteCacheAction.Configure && error == CachingUnavailable
            ? "QueueCache cannot cache this volume: when Windows attached it, QueueCache could not register for the " +
              "shutdown request that writes cached data to the disk. The volume works normally without a cache; " +
              "restart Windows (or reconnect the disk) to try again."
            : $"Cache {action} failed. Inspect cache-status; dirty buffers may be retained.";
}
