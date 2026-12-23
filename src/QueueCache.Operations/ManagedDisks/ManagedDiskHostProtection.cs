using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using QueueCache.Management;

namespace QueueCache.Operations.ManagedDisks;

/// <summary>Pins paths and records durable host dependencies before image operations.</summary>
[SupportedOSPlatform("windows")]
public static class ManagedDiskHostProtection
{
    private const string Dependencies = @"SOFTWARE\QueueCache\ManagedDiskHosts";
    private const string VolumeOwnership = @"SOFTWARE\QueueCache\ManagedDiskVolumes";
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier InstallerSid = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    public static string CatalogDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "QueueCache", "ManagedDisks");
    /// <summary>The service's own records are small files, so NTFS compression (also of the whole system drive) is
    /// fine for them, unlike for images.</summary>
    public static void CreateCatalogDirectory() => CreateProtectedDirectory(CatalogDirectory, allowCompressed: true);
    /// <summary>Setup asks before it changes anything: <see cref="CreateCatalogDirectory"/> would refuse these folders later.</summary>
    public static void ValidateCatalogDirectory()
    {
        // Setup writes its logs next to the catalog, also as an administrator.
        foreach (var folder in new[] { CatalogDirectory, Path.Combine(Path.GetDirectoryName(CatalogDirectory)!, "Logs") })
        {
            var path = folder;
            while (!Directory.Exists(path))
                path = Path.GetDirectoryName(path) ?? throw new DirectoryNotFoundException(folder);
            using var pins = Pin(path, writableDirectory: path == CatalogDirectory, allowCompressed: true);
        }
    }
    public static void CreateProtectedDirectory(string path, bool allowCompressed = false)
    {
        ManagedDiskPaths.ValidateLocalDirectory(path);
        if (Directory.Exists(path)) { using var pins = Pin(path, writableDirectory: true, allowCompressed: allowCompressed); return; }
        var parent = Path.GetDirectoryName(path) ?? throw new ArgumentException("Missing destination parent.");
        if (!Directory.Exists(parent)) CreateProtectedDirectory(parent, allowCompressed);
        using var pinned = Pin(parent, writableDirectory: false, allowCompressed: allowCompressed);
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User == SystemSid ? SystemSid :
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ? AdminSid :
            throw new UnauthorizedAccessException("Protected managed directories require an elevated administrator or SYSTEM.");
        // Assign only an eligible token owner; an elevated developer worker does
        // not silently enable SeRestorePrivilege to assign SYSTEM ownership.
        security.SetOwner(owner);
        foreach (var sid in new[] { SystemSid, AdminSid })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        using var created = Pin(path, writableDirectory: true, allowCompressed: allowCompressed);
    }
    public static IDisposable Pin(string directory, bool writableDirectory, bool trustedDirectory = true, bool allowCompressed = false)
    {
        ManagedDiskPaths.ValidateLocalDirectory(directory);
        var handles = new List<SafeFileHandle>();
        try
        {
            var current = new DirectoryInfo(directory);
            while (current is not null)
            {
                var attributes = current.Attributes;
                var refused = FileAttributes.ReparsePoint | FileAttributes.Encrypted | (allowCompressed ? 0 : FileAttributes.Compressed);
                if ((attributes & refused) != 0)
                    throw new IOException($"{current.FullName} is a link, or is {(allowCompressed ? "" : "compressed or ")}encrypted, so QueueCache cannot keep its files there.");
                if (trustedDirectory) ValidatePermissions(current, writableDirectory && handles.Count == 0);
                var handle = CreateFileW(current.FullName, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not pin an image directory."); }
                handles.Add(handle);
                var resolved = new StringBuilder(32768);
                if (GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0) == 0 ||
                    !resolved.ToString().TrimEnd('\\').Equals((@"\\?\" + current.FullName).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("An image directory's final handle path differs from its selected path.");
                current = current.Parent;
            }
            return new Pins(handles);
        }
        catch { foreach (var h in handles) h.Dispose(); throw; }
    }
    /// <summary>Until disposed, nobody can rename, delete or exchange this directory. A link itself is opened, not its target.</summary>
    internal static SafeFileHandle Hold(string directory)
    {
        var handle = CreateFileW(directory, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error(); handle.Dispose();
        throw new IOException($"{directory} is in use: {new Win32Exception(error).Message}");
    }
    public static void ValidateWritableDirectory(string path) { using var pins = Pin(path, true); }
    private static void ValidatePermissions(DirectoryInfo directory, bool writes)
    {
        var acl = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner))
            throw new IOException("Managed image directories and their parents must be owned by Administrators or SYSTEM: " + directory.FullName +
                ". Volumes formatted by a Windows service are often owned by NETWORK SERVICE; take ownership (for example icacls \"" +
                directory.FullName + "\" /setowner Administrators) or choose another directory.");
        if (GrantsOthers(acl, directory, writes))
            throw new IOException(UnprotectedMessage(directory.FullName, directory.Parent is null));
    }
    private static bool GrantsOthers(DirectorySecurity acl, DirectoryInfo directory, bool writes)
    {
        var unsafeRights = FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (writes) unsafeRights |= FileSystemRights.Write;
        // Windows' default NTFS root ACL gives Authenticated Users Modify on the root itself.
        // A volume root cannot be deleted or renamed, so only its Delete right is harmless.
        if (directory.Parent is null) unsafeRights &= ~FileSystemRights.Delete;
        return acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
            rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
            !Trusted((SecurityIdentifier)rule.IdentityReference) && (rule.FileSystemRights & unsafeRights) != 0);
    }
    /// <summary>Whether an account other than Windows' own and administrators can delete, rename or take over a
    /// folder, or with <paramref name="orWrite"/> add something to it.</summary>
    internal static bool OthersCanReplace(DirectoryInfo directory, bool orWrite = false)
    {
        var acl = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        // Volumes formatted by a Windows service are often owned by NETWORK SERVICE.
        return acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !Trusted(owner) && !owner.IsWellKnown(WellKnownSidType.NetworkServiceSid) || GrantsOthers(acl, directory, orWrite);
    }
    private static bool Trusted(SecurityIdentifier sid) => sid == SystemSid || sid == AdminSid || sid == InstallerSid;
    /// <summary>Why a directory was refused and how to fix it. A folder created in Explorer directly under a
    /// drive inherits "Authenticated Users: Modify"; a drive root itself is never re-permissioned.</summary>
    internal static string UnprotectedMessage(string directory, bool volumeRoot) =>
        "An account other than Administrators and SYSTEM can modify or replace " + directory +
        ", which QueueCache's service would trust for disk images or their evidence. " + (volumeRoot
            ? "Choose a folder that only administrators can change."
            : "Choose a folder that only administrators can change, or restrict this one, for example: icacls \"" + directory +
              "\" /inheritance:r /grant:r \"*S-1-5-32-544:(OI)(CI)F\" \"*S-1-5-18:(OI)(CI)F\"");
    public static string HostVolume(string path)
    {
        var mount = new StringBuilder(32768); var volume = new StringBuilder(1024);
        if (!GetVolumePathNameW(path, mount, (uint)mount.Capacity) || !GetVolumeNameForVolumeMountPointW(mount.ToString(), volume, (uint)volume.Capacity))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot resolve the image host volume.");
        if (WindowsDiskStorage.FileSystem(volume.ToString()) != "NTFS") throw new NotSupportedException("Managed image host storage must be local NTFS.");
        if (OwnerOfVolume(VolumeIds.Parse(volume.ToString())) is not null)
            throw new IOException("Managed image/checkpoint storage cannot be nested on another managed disk.");
        using var physical = WindowsDiskStorage.Open(@"\\.\PhysicalDrive" + WindowsDiskStorage.VolumeDisk(volume.ToString()), false);
        if (physical.Serial().StartsWith("QC", StringComparison.Ordinal))
            throw new IOException("A managed image cannot depend on a RAM disk.");
        using var cache = CacheDevice.OpenVolumeName(volume.ToString());
        var state = cache.GetWriteCacheState();
        if (state.Enabled && state.UnsafeDefer) throw new IOException("A managed image cannot depend on a host volume with volatile Fast caching. Use Strict or disable that host cache.");
        return VolumeIds.Parse(volume.ToString());
    }
    public static void Register(Guid resource, IEnumerable<string> paths)
    {
        using var gate = EnterPolicyGate();
        var ids = paths.Select(HostVolume).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        using var key = Registry.LocalMachine.CreateSubKey(Dependencies, true);
        key.SetValue(resource.ToString("N"), ids, RegistryValueKind.MultiString); key.Flush();
    }
    public static void RegisterAdditionalHost(Guid resource, string directory)
    {
        using var gate = EnterPolicyGate(); var host = HostVolume(directory);
        using var key = Registry.LocalMachine.CreateSubKey(Dependencies, true);
        var existing = key.GetValue(resource.ToString("N")) as string[] ?? [];
        key.SetValue(resource.ToString("N"), existing.Append(host).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), RegistryValueKind.MultiString);
        key.Flush();
    }
    public static void Unregister(Guid resource)
    {
        using var gate = EnterPolicyGate(); using var key = Registry.LocalMachine.OpenSubKey(Dependencies, true);
        key?.DeleteValue(resource.ToString("N"), false); key?.Flush();
        using var volumes = Registry.LocalMachine.OpenSubKey(VolumeOwnership, true);
        volumes?.DeleteValue(resource.ToString("N"), false); volumes?.Flush();
    }
    public static Guid? OwnerOfVolume(string volumeId)
    {
        using var key = Registry.LocalMachine.OpenSubKey(VolumeOwnership);
        Guid? owner = null;
        if (key is null) return null;
        foreach (var name in key.GetValueNames())
        {
            if (!Guid.TryParseExact(name, "N", out var resource) || key.GetValueKind(name) != RegistryValueKind.MultiString ||
                key.GetValue(name) is not string[] ids || ids.Any(id => !Guid.TryParseExact(id, "B", out _)))
                throw new InvalidDataException("Managed volume associations require recovery.");
            if (!ids.Contains(volumeId, StringComparer.OrdinalIgnoreCase)) continue;
            if (owner is not null && owner != resource) throw new IOException("More than one managed resource claims this volume; reconcile ownership first.");
            owner = resource;
        }
        return owner;
    }
    public static void RegisterVolume(Guid resource, string volume)
    {
        using var gate = EnterPolicyGate(); var id = VolumeIds.Parse(volume);
        var owner = OwnerOfVolume(id);
        if (owner is not null && owner != resource) throw new IOException("This volume belongs to another remembered managed resource.");
        using var key = Registry.LocalMachine.CreateSubKey(VolumeOwnership, true);
        var prior = key.GetValue(resource.ToString("N")) as string[] ?? [];
        key.SetValue(resource.ToString("N"), prior.Append(id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), RegistryValueKind.MultiString);
        key.Flush();
        // Migrate startup ownership only after this managed association is durable.
        SavedConfigurations.RemoveManagedVolume(id);
    }
    internal static IDisposable EnterPolicyGate() => ConfigurationGate.Enter("QueueCache.ManagedImageHosts");
    public static void ValidateCacheChange(string volumeId, CacheConfiguration configuration)
    {
        if (!configuration.Enabled || configuration.Preset != CachePreset.Fast) return;
        using var key = Registry.LocalMachine.OpenSubKey(Dependencies);
        if (key is null) return;
        foreach (var name in key.GetValueNames())
        {
            if (!Guid.TryParseExact(name, "N", out _) || key.GetValueKind(name) != RegistryValueKind.MultiString || key.GetValue(name) is not string[] hosts)
                throw new InvalidDataException("Managed image host dependency catalog requires recovery.");
            if (hosts.Contains(volumeId, StringComparer.OrdinalIgnoreCase))
                throw new IOException("This volume hosts a remembered managed image/checkpoint. Its cache must remain Strict or disabled until the managed resource is removed.");
        }
    }
    private sealed class Pins(List<SafeFileHandle> handles) : IDisposable { public void Dispose() { foreach (var handle in handles) handle.Dispose(); } }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder name, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumePathNameW(string path, StringBuilder name, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder name, uint size);
}
