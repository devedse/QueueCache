using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace QueueCache.Developer.Verification;

/// <summary>What of the Lab power device exists on this PC: root device nodes, staged driver packages, the service
/// and the control device (present only while the driver has a device).</summary>
public sealed record LabPowerFixtureState(IReadOnlyList<string> Devices, IReadOnlyList<string> Packages, bool Service, bool ControlDevice)
{
    public bool Absent => Devices.Count == 0 && Packages.Count == 0 && !Service && !ControlDevice;
}

/// <summary>Creates and removes the root-enumerated Lab power device for one device-power run, like the RAM disk
/// adapter's setup (WindowsProviderInstallation): a ROOT device node, its signed package from the Lab installation, and
/// removal of the node, the staged package and the service afterwards. No devcon dependency.</summary>
[SupportedOSPlatform("windows")]
internal static class LabPowerFixture
{
    public const string HardwareId = @"ROOT\QueueCachePowerLab";
    public const string ServiceName = "qcpowerlab";
    private const string Catalog = "CatalogFile=qcpowerlab.cat";
    private static readonly Guid SystemClass = new("4d36e97d-e325-11ce-bfc1-08002be10318");
    private static readonly IntPtr Invalid = new(-1);

    /// <summary>The package beside the installed controller: {app}\powerlab, Lab packages only.</summary>
    public static string PackageInf()
    {
        var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "powerlab"));
        var inf = Path.Combine(folder, "qcpowerlab.inf");
        foreach (var file in new[] { inf, Path.Combine(folder, "qcpowerlab.sys"), Path.Combine(folder, "qcpowerlab.cat") })
            if (!File.Exists(file))
                throw new FileNotFoundException($"This installation has no signed Lab power device ({file} is missing). " +
                    "device-power needs a lab-signed Lab package.", file);
        return inf;
    }

    public static LabPowerFixtureState Observe()
    {
        using var set = new DeviceSet();
        return new(set.Find().Select(found => found.Instance).ToArray(), StagedPackages(), ServiceExists(), ControlPresent());
    }

    /// <summary>Creates the device node and installs the package on it. Refuses when any part already exists.</summary>
    public static void Install(string inf)
    {
        var before = Observe();
        if (!before.Absent)
            throw new IOException("A Lab power device from an earlier run still exists; it must be removed first.");
        using (var set = new DeviceSet())
        {
            var info = DeviceInfo.New();
            Check(SetupDiCreateDeviceInfoW(set.Handle, "QueueCachePowerLab", ref set.Class, "QueueCache Lab power device",
                IntPtr.Zero, 1 /* DICD_GENERATE_ID */, ref info));
            var identifiers = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            Check(SetupDiSetDeviceRegistryPropertyW(set.Handle, ref info, 1 /* SPDRP_HARDWAREID */, identifiers, (uint)identifiers.Length));
            Check(SetupDiCallClassInstaller(0x19 /* DIF_REGISTERDEVICE */, set.Handle, ref info));
        }
        Check(UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, inf, 1 /* INSTALLFLAG_FORCE */, out var reboot));
        if (reboot)
            throw new IOException("Windows asked for a restart to start the Lab power device. Remove it after the restart; it holds no data.");
    }

    /// <summary>Removes every Lab power device node, staged package and the service. The caller has released the
    /// device's QueueCache cache and closed its handles.</summary>
    public static LabPowerFixtureState Remove()
    {
        using (var set = new DeviceSet())
            foreach (var found in set.Find())
            {
                var info = found.Info;
                Check(SetupDiCallClassInstaller(5 /* DIF_REMOVE */, set.Handle, ref info));
            }
        foreach (var package in StagedPackages())
            Check(SetupUninstallOEMInfW(package, 1 /* SUOI_FORCEDELETE */, IntPtr.Zero));
        DeleteService();
        // The service and the control device disappear once Windows unloads the driver, shortly after its last device.
        var after = Observe();
        for (var waited = 0; !after.Absent && waited < 100; ++waited)
        {
            Thread.Sleep(100);
            after = Observe();
        }
        if (!after.Absent)
            throw new IOException($"The Lab power device was not fully removed: devices [{string.Join(", ", after.Devices)}], " +
                $"packages [{string.Join(", ", after.Packages)}], service {after.Service}, control device {after.ControlDevice}. " +
                "A restart completes a removal Windows deferred.");
        return after;
    }

    private static string[] StagedPackages() =>
        Directory.EnumerateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF"), "oem*.inf")
            .Where(inf =>
            {
                var text = File.ReadAllText(inf);
                return text.Contains(HardwareId, StringComparison.OrdinalIgnoreCase) && text.Contains(Catalog, StringComparison.OrdinalIgnoreCase);
            })
            .Select(Path.GetFileName).OfType<string>().ToArray();

    private static bool ControlPresent()
    {
        using var handle = LabPowerDevice.OpenControl(throwOnMissing: false);
        return handle is not null;
    }

    private static bool ServiceExists()
    {
        var manager = OpenSCManagerW(null, null, 1 /* SC_MANAGER_CONNECT */);
        if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var service = OpenServiceW(manager, ServiceName, 4 /* SERVICE_QUERY_STATUS */);
            if (service != IntPtr.Zero)
            {
                CloseServiceHandle(service);
                return true;
            }
            var error = Marshal.GetLastWin32Error();
            // A service marked for deletion still opens until its driver unloads.
            return error == 1060 /* ERROR_SERVICE_DOES_NOT_EXIST */ ? false : throw new Win32Exception(error);
        }
        finally { CloseServiceHandle(manager); }
    }

    private static void DeleteService()
    {
        var manager = OpenSCManagerW(null, null, 1);
        if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var service = OpenServiceW(manager, ServiceName, 0x10000 /* DELETE */);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 1060) return;
                throw new Win32Exception(error);
            }
            try
            {
                if (!DeleteServiceW(service) && Marshal.GetLastWin32Error() is var error && error != 1072 /* marked for deletion */)
                    throw new Win32Exception(error);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private sealed class DeviceSet : IDisposable
    {
        public Guid Class = SystemClass;
        public IntPtr Handle { get; }
        public DeviceSet()
        {
            Handle = SetupDiGetClassDevsW(ref Class, null, IntPtr.Zero, 0); // Present and disconnected nodes.
            if (Handle == Invalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        public List<(DeviceInfo Info, string Instance)> Find()
        {
            var found = new List<(DeviceInfo, string)>();
            for (uint index = 0; ; ++index)
            {
                var info = DeviceInfo.New();
                if (!SetupDiEnumDeviceInfo(Handle, index, ref info))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 259) break; // ERROR_NO_MORE_ITEMS
                    throw new Win32Exception(error);
                }
                var bytes = new byte[4096];
                if (!SetupDiGetDeviceRegistryPropertyW(Handle, ref info, 1, out var type, bytes, (uint)bytes.Length, out var needed))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 13) continue; // No hardware ID.
                    throw new Win32Exception(error);
                }
                if (type != 7 || needed > bytes.Length || needed % 2 != 0) continue;
                var identities = Encoding.Unicode.GetString(bytes, 0, (int)needed).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (!identities.Contains(HardwareId, StringComparer.OrdinalIgnoreCase)) continue;
                var instance = new StringBuilder(512);
                Check(SetupDiGetDeviceInstanceIdW(Handle, ref info, instance, (uint)instance.Capacity, out _));
                found.Add((info, instance.ToString()));
            }
            return found;
        }
        public void Dispose() { if (!SetupDiDestroyDeviceInfoList(Handle)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        public uint Size;
        public Guid Class;
        public uint Instance;
        public IntPtr Reserved;
        public static DeviceInfo New() => new() { Size = (uint)Marshal.SizeOf<DeviceInfo>() };
    }

    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid @class, string? enumerator, IntPtr window, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref DeviceInfo info, StringBuilder id, uint length, out uint required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid @class, string description, IntPtr window, uint flags, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo info, uint property, byte[] data, uint length);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo info, uint property, out uint type, [Out] byte[] data, uint length, out uint required);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref DeviceInfo info);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupUninstallOEMInfW(string inf, uint flags, IntPtr reserved);
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr window, string hardware, string inf, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool reboot);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", EntryPoint = "DeleteService", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteServiceW(IntPtr service);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
