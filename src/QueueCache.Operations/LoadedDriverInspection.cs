using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace QueueCache.Operations;

public sealed record LoadedDriverFile(string ModulePath, string FilePath, string? FileSha256, string? FileVersion, string? FileError)
{
    /// <summary>Lab or Distribution, from the file's version resource (stabilization R12); null for a driver built
    /// before R12 (all were Lab) or a file that cannot be read.</summary>
    public string? Variant { get; init; }
}
public sealed record LoadedDriverObservation(bool Available, string? Error, IReadOnlyList<LoadedDriverFile> Modules);
public sealed record ThirdPartyDriver(string Name, string FilePath, string? FileSha256, string? FileVersion, string? Company,
    string? Product, string? FileError);

/// <summary>Loaded module paths from PSAPI, never inferred from SCM registration.
/// File hashes describe the current on-disk file, not a hash of kernel memory.</summary>
[SupportedOSPlatform("windows")]
public static class LoadedDriverInspection
{
    private static readonly object gate = new();
    public static LoadedDriverObservation Capture()
    {
        lock (gate)
        {
            try
            {
                using var privilege = new ProcessPrivilege("SeDebugPrivilege", "to observe loaded drivers");
                var modules = new List<LoadedDriverFile>();
                foreach (var address in Addresses())
                {
                    var path = new StringBuilder(32768);
                    var length = GetDeviceDriverFileNameW(address, path, (uint)path.Capacity);
                    if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "A loaded module path could not be read.");
                    if (length >= path.Capacity - 1) throw new IOException("A loaded module path was truncated.");
                    var module = path.ToString();
                    var name = Path.GetFileName(module);
                    if (!name.Equals("qcachelab.sys", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("qcramdisk.sys", StringComparison.OrdinalIgnoreCase) &&
                        !(name.StartsWith("QueueCache-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))) continue;
                    var file = NormalizePath(module);
                    string? hash = null, version = null, variant = null, error = null;
                    try
                    {
                        using var stream = File.OpenRead(file);
                        hash = Convert.ToHexString(SHA256.HashData(stream));
                        var info = FileVersionInfo.GetVersionInfo(file);
                        version = info.FileVersion;
                        variant = QueueCache.Management.LabControls.VariantOf(info.Comments);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
                    modules.Add(new(module, file, hash, version, error) { Variant = variant });
                }
                return new(true, null, modules);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
            { return new(false, ex.Message, []); }
        }
    }
    /// <summary>Every loaded driver whose file is not signed off as Microsoft's (by its version resource),
    /// for comparisons of other storage products. A file that cannot be read is listed with its error.</summary>
    public static IReadOnlyList<ThirdPartyDriver> CaptureThirdParty()
    {
        lock (gate)
        {
            using var privilege = new ProcessPrivilege("SeDebugPrivilege", "to observe loaded drivers");
            var drivers = new List<ThirdPartyDriver>();
            foreach (var address in Addresses())
            {
                var path = new StringBuilder(32768);
                var length = GetDeviceDriverFileNameW(address, path, (uint)path.Capacity);
                if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "A loaded module path could not be read.");
                if (length >= path.Capacity - 1) throw new IOException("A loaded module path was truncated.");
                var module = path.ToString();
                var file = NormalizePath(module);
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(file);
                    if (info.CompanyName?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true) continue;
                    using var stream = File.OpenRead(file);
                    drivers.Add(new(Path.GetFileName(module), file, Convert.ToHexString(SHA256.HashData(stream)),
                        info.FileVersion, info.CompanyName, info.ProductName, null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { drivers.Add(new(Path.GetFileName(module), file, null, null, null, null, ex.Message)); }
            }
            return drivers;
        }
    }
    public static string NormalizePath(string value)
    {
        var path = value.Trim('"');
        if (path.StartsWith(@"\??\", StringComparison.Ordinal)) path = path[4..];
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) return Path.Combine(windows, path[12..]);
        if (path.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase)) return Path.Combine(windows, path);
        return path;
    }
    private static IntPtr[] Addresses()
    {
        var buffer = new IntPtr[1024];
        for (var attempt = 0; attempt < 4; ++attempt)
        {
            if (!EnumDeviceDrivers(buffer, checked((uint)(buffer.Length * IntPtr.Size)), out var needed))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (needed % IntPtr.Size != 0 || needed > 1024 * 1024) throw new IOException("Invalid loaded-module enumeration size.");
            var count = checked((int)(needed / IntPtr.Size));
            if (count > buffer.Length) { buffer = new IntPtr[count + 128]; continue; }
            // Windows 11 24H2 reports success with null addresses without SeDebugPrivilege.
            if (count == 0 || buffer.Take(count).Any(address => address == IntPtr.Zero))
                throw new IOException("Loaded-module enumeration returned no usable addresses; absence cannot be established.");
            return buffer[..count];
        }
        throw new IOException("Loaded modules changed repeatedly during enumeration; refresh the observation.");
    }
    [DllImport("psapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDeviceDrivers([Out] IntPtr[] addresses, uint size, out uint needed);
    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDeviceDriverFileNameW(IntPtr address, StringBuilder path, uint size);
}
