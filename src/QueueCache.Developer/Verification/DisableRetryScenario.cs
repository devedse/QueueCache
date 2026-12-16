using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using QueueCache.Management;
using QueueCache.Operations;

namespace QueueCache.Developer.Verification;

/// <summary>R6a. A failed Disable must finish invalidating both clean lists on Retry, before direct
/// writes can make them stale. Reapplying the configuration would hide the defect.</summary>
public static class DisableRetryScenario
{
    public const string Suite = "disable-retry", Write = Suite + "-write", Flush = Suite + "-flush";
    private const int Block = 4096, Sector = 512;
    private const int IoDeviceError = unchecked((int)0xC0000185);

    public static void ValidateChecks(string operation, IReadOnlyList<CheckResult>? checks)
    {
        if (checks is not [{ Name: var name, Result: "PASS" or "SKIP" }] || name != operation)
            throw new InvalidDataException($"Missing or unexpected {operation} result.");
    }

    public static void ValidateFault(string operation, WriteCacheState ready, WriteCacheState failed)
    {
        if (operation is not (Write or Flush) || !ready.Operational || !ready.UnsafeDefer ||
            failed.Instance != ready.Instance || failed.Generation != ready.Generation ||
            failed.Enabled || !failed.Faulted || failed.LastError != IoDeviceError || failed.Errors != ready.Errors + 1 ||
            failed.Draining || failed.Removed || failed.Suspended || failed.InFlightBytes != 0 ||
            failed.CleanWriteBytes < Block || failed.CleanReadBytes < Block ||
            (operation == Write ? ready.DirtyBytes < Block || failed.DirtyBytes < ready.DirtyBytes : failed.DirtyBytes != 0))
            throw new InvalidDataException($"{operation}: expected a failed Disable with both clean pools retained " +
                $"(status 0x{failed.LastError:X8}, dirty {failed.DirtyBytes}, clean write/read {failed.CleanWriteBytes}/{failed.CleanReadBytes}).");
    }

    public static void ValidateRetry(WriteCacheState failed, WriteCacheState paused)
    {
        if (!paused.SupportsReadWrite || paused.Instance != failed.Instance || paused.Generation != failed.Generation + 1 ||
            paused.ReservedBytes != failed.ReservedBytes || paused.PayloadCapacity != failed.PayloadCapacity ||
            paused.Enabled || paused.Faulted || paused.LastError != 0 || paused.Errors != failed.Errors ||
            paused.Draining || paused.Suspended || paused.Removed || paused.DirtyBytes != 0 || paused.InFlightBytes != 0 ||
            paused.DrainedBytes < failed.DrainedBytes + failed.DirtyBytes || paused.Flushes <= failed.Flushes ||
            paused.OccupiedSlots != 0 || paused.CleanReadBytes != 0 || paused.CleanWriteBytes != 0)
            throw new InvalidDataException($"Disabled Retry did not drain, flush and clear the same allocation " +
                $"(dirty {paused.DirtyBytes}, slots {paused.OccupiedSlots}, clean write/read {paused.CleanWriteBytes}/{paused.CleanReadBytes}).");
    }

    [SupportedOSPlatform("windows")]
    public static CheckResult Run(DiskTarget target, CacheDevice device, string work, string operation, string reply)
    {
        var fault = operation switch { Write => 1UL, Flush => 3UL, _ => throw new ArgumentException(nameof(operation)) };
        using var gate = ConfigurationGate.Enter(target.Instance);
        target.ValidateCurrent();
        if (target.IsBoot || target.IsSystem || target.IsPaging || device.GetStatistics().PagingPathCount != 0 ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(work)), target.Root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Disable recovery requires an owned directory on a non-OS, non-paging volume.");
        if (!GetDiskFreeSpaceW(target.Root, out var cluster, out var sector, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (sector == Block)
            return new(operation, "SKIP", "4Kn has no neighboring sector in a 4 KiB block.");
        ConcurrentSectorOracle.ValidateTarget(new DriveInfo(target.Root).DriveFormat, sector, cluster);

        Directory.CreateDirectory(work);
        var expected = new byte[3 * Block];
        using var file = new AlignedFile(Path.Combine(work, operation + ".bin"), expected.Length, create: true, alignment: Sector);
        file.Write(0, expected); // Establish valid data length before enabling the cache.
        file.Flush();
        var active = ConfigurationManager.Apply(target, new CacheConfiguration(64, CachePreset.Fast)
        {
            WriteOrdering = false,
            Options = new CacheOptions(Drain: DrainAlgorithm.Deferred, MaxDirtyAgeMs: 3600000, Parallelism: 1)
        }, true);

        // Enabled Retry must retain both blocks. Read the second to promote it to the read pool.
        Array.Fill(expected, (byte)0xA1, 0, 2 * Block);
        file.Write(0, expected[..(2 * Block)]);
        device.Control(WriteCacheAction.Retry);
        var retained = device.GetWriteCacheState();
        var block = new byte[Block];
        file.Read(Block, block);
        if (!retained.Operational || retained.Generation != active.Generation || retained.Instance != active.Instance ||
            retained.Errors != active.Errors || retained.CleanWriteBytes < 2 * Block ||
            !block.AsSpan().SequenceEqual(expected.AsSpan(Block, Block)))
            throw new InvalidDataException("Enabled Retry did not retain the seed writes.");
        if (operation == Write)
        {
            // A separate deferred block forces a drain without replacing either clean version.
            Array.Fill(expected, (byte)0xD4, 2 * Block, Block);
            file.Write(2 * Block, expected[(2 * Block)..]);
        }
        var ready = device.GetWriteCacheState();
        if (!ready.Operational || ready.ReadHitBytes < retained.ReadHitBytes + Block ||
            ready.CleanReadBytes < Block || ready.CleanWriteBytes < Block || ready.InFlightBytes != 0 ||
            (operation == Write && ready.DirtyBytes < Block))
            throw new InvalidDataException("Missing retained hit, promoted read or deferred write before Disable.");

        device.Control(WriteCacheAction.LabFault, value: fault);
        try
        {
            device.Control(WriteCacheAction.Disable);
            throw new InvalidDataException($"{operation}: Disable succeeded with fault {fault} armed.");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1117) { } // ERROR_IO_DEVICE
        finally { device.Control(WriteCacheAction.LabFault, value: 0); }
        var failed = device.GetWriteCacheState();
        RunStorage.AtomicJson(reply + ".fault.json", new { active, retained, ready, failed });
        ValidateFault(operation, ready, failed);
        device.Control(WriteCacheAction.Retry);
        var paused = device.GetWriteCacheState();
        RunStorage.AtomicJson(reply + ".retry.json", paused);
        if (!SpinWait.SpinUntil(() => !device.GetWriteCacheState().RoutingConfirmed, TimeSpan.FromSeconds(5)))
            throw new InvalidDataException("Retry did not reopen direct I/O.");
        var disk = new byte[expected.Length];
        file.Read(0, disk);
        if (!disk.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Paused disk bytes after Retry lost a seed or deferred write.");

        Array.Fill(expected, (byte)0xB2, 0, Sector);
        file.Write(0, expected[..Sector]);
        device.Control(WriteCacheAction.Enable);
        var enabled = device.GetWriteCacheState();
        if (!enabled.Operational || enabled.Instance != paused.Instance || enabled.Generation != paused.Generation + 1 ||
            enabled.AcceptedBytes != paused.AcceptedBytes || enabled.Errors != paused.Errors)
            throw new InvalidDataException("Paused overwrite or plain Enable changed the expected cache state.");
        file.Read(0, block);
        var cachedMatches = block.AsSpan().SequenceEqual(expected.AsSpan(0, Block));
        // Even on a stale read, exercise the destructive consequence on this owned file.
        Array.Fill(expected, (byte)0xC3, Sector, Sector);
        file.Write(Sector, expected[Sector..(2 * Sector)]);
        var neighbor = device.GetWriteCacheState();
        device.Control(WriteCacheAction.Disable);
        var disabled = device.GetWriteCacheState();
        file.Read(0, disk);
        var diskMatches = disk.AsSpan().SequenceEqual(expected);
        RunStorage.AtomicJson(reply + ".bytes.json", new { enabled, neighbor, disabled, cachedMatches, diskMatches, block, expected, disk });
        if (!cachedMatches || !diskMatches)
            throw new InvalidDataException($"{operation}: paused overwrite through Enable matched={cachedMatches}, final disk matched={diskMatches}.");
        ValidateRetry(failed, paused);
        if (!neighbor.Operational || neighbor.AcceptedBytes < enabled.AcceptedBytes + Sector || neighbor.DirtyBytes < Sector)
            throw new InvalidDataException("The neighboring sector write was not admitted to RAM.");
        ConcurrentSectorOracle.ValidateDisabled(neighbor, disabled);
        return new(operation, "PASS", $"Disable fault {fault} retained {failed.DirtyBytes} dirty bytes. Retry drained and " +
            "cleared both clean pools. Paused overwrite, plain Enable, adjacent sector and all disk bytes matched.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint freeClusters, out uint clusters);
}
