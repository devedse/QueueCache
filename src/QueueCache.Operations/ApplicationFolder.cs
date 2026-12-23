using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using QueueCache.Operations.ManagedDisks;

namespace QueueCache.Operations;

/// <summary>The folder setup installs into. The service (as SYSTEM), the elevated sign-in task and setup itself run
/// programs from it, so only administrators may change it. Windows guarantees that for Program Files; any other
/// folder gets the same protection before setup copies files into it.</summary>
[SupportedOSPlatform("windows")]
public static class ApplicationFolder
{
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    /// <summary>Protects the folder, or refuses it before anything is installed. Other programs' folders are never changed.
    /// An existing installation is never refused, because that would leave it without updates.</summary>
    /// <returns>What of an existing installation could not be protected, for the user, or null.</returns>
    public static string? Prepare(string path)
    {
        path = ManagedDiskPaths.ValidateLocalDirectory(path);
        if (IsBelow(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))
            return null;
        var folder = new DirectoryInfo(path);
        if (folder.Exists && IsInstalledIn(path))
            return ProtectInstalled(folder);
        try { ProtectNew(folder); }
        catch (Exception ex) when (CannotProtect(ex))
        {
            throw new IOException($"{path} cannot be protected against changes by other accounts: {ex.Message} Install QueueCache in Program Files.", ex);
        }
        return null;
    }
    private static bool CannotProtect(Exception ex) =>
        ex is UnauthorizedAccessException or PrivilegeNotHeldException or NotSupportedException or InvalidOperationException;

    /// <summary>Whether a path is a folder inside another one, not that folder itself.</summary>
    internal static bool IsBelow(string path, string folder) =>
        folder.Length > 0 && path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static void ProtectNew(DirectoryInfo folder)
    {
        PrepareParent(folder.Parent ?? throw new IOException("Choose a folder, not a whole drive."));
        if (folder.Exists)
        {
            RefuseLink(folder);
            if (!ManagedDiskHostProtection.OthersCanReplace(folder, orWrite: true))
                return;
            // Its content belongs to something else, or was put there by an account that must not choose what Windows runs.
            if (folder.EnumerateFileSystemInfos().Any())
                throw new IOException($"{folder.FullName} already holds other files and other accounts can change it. QueueCache runs programs from its folder " +
                    "as Windows itself. Choose a new folder, or Program Files.");
            // Not taken over: whoever made it may still hold it open with the right to change its permissions.
            folder.Delete();
        }
        CreateNew(folder);
    }

    /// <summary>Creates a folder that only administrators can change, and fails when something has that name: Windows
    /// refuses the rename, while creating a folder that exists succeeds without a word.</summary>
    private static void CreateNew(DirectoryInfo folder)
    {
        var created = new DirectoryInfo(folder.FullName + "-" + Guid.NewGuid().ToString("N"));
        created.Create(Rules());
        try { created.MoveTo(folder.FullName); }
        catch { created.Delete(); throw; }
        folder.Refresh();
        if (ManagedDiskHostProtection.OthersCanReplace(folder, orWrite: true))
            throw new IOException($"Windows does not protect {folder.FullName} against changes by other accounts. Install QueueCache in Program Files.");
    }

    internal static string? ProtectInstalled(DirectoryInfo folder)
    {
        var open = new List<string>();
        try
        {
            for (var parent = folder.Parent; parent is not null; parent = parent.Parent)
                if (IsLink(parent) || ManagedDiskHostProtection.OthersCanReplace(parent))
                    open.Add(parent.FullName);
            if (IsLink(folder))
                open.Add(folder.FullName);
            else
            {
                // The folder first: from then on no other account can add anything to it.
                folder.SetAccessControl(Rules());
                ResetContents(folder, open);
            }
        }
        catch (Exception ex) when (ex is IOException || CannotProtect(ex)) { open.Add($"{folder.FullName} ({ex.Message.TrimEnd('.')})"); }
        return open.Count == 0 ? null : $"Other accounts on this PC can still change {string.Join(", ", open.Take(3))}. Windows runs QueueCache's programs in " +
            $"{folder.FullName} with full rights, so such an account could replace them. The update continues. To prevent this, uninstall QueueCache " +
            "and install it in Program Files. Your saved caches and virtual disks stay.";
    }

    /// <summary>Setup's own record of the installation, which only administrators can write.</summary>
    private static bool IsInstalledIn(string path)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var installed = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{D664F471-5707-420A-ABAB-9EDD5217B771}_is1");
        return installed?.GetValue("InstallLocation") is string location &&
            location.TrimEnd('\\').Equals(path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static void PrepareParent(DirectoryInfo folder)
    {
        if (folder.Parent is { } parent)
            PrepareParent(parent);
        if (!folder.Exists)
        {
            CreateNew(folder);
            return;
        }
        RefuseLink(folder);
        if (ManagedDiskHostProtection.OthersCanReplace(folder))
            throw new IOException(folder.Parent is null
                ? $"Other accounts can change every file on {folder.FullName}, and QueueCache runs programs from its folder as Windows itself. Install QueueCache in Program Files."
                : $"Other accounts can rename or replace {folder.FullName}, and QueueCache runs programs from below it as Windows itself. " +
                  $"Install QueueCache in Program Files or directly on the drive, for example {folder.Root.FullName}QueueCache.");
    }

    private static bool IsLink(FileSystemInfo item)
    {
        item.Refresh();
        return (item.Attributes & FileAttributes.ReparsePoint) != 0;
    }
    private static void RefuseLink(FileSystemInfo item)
    {
        if (IsLink(item))
            throw new IOException($"{item.FullName} is a link to another place. Choose a folder without links.");
    }

    /// <summary>Administrators own everything below the folder and only its inherited rules apply. A folder that is
    /// already closed keeps its own rules: QueueCache closes folders with disk images to other accounts completely.</summary>
    private static void ResetContents(DirectoryInfo folder, List<string> open)
    {
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            // Held, a folder cannot be exchanged for a link between this check and the change.
            using var held = item is DirectoryInfo ? ManagedDiskHostProtection.Hold(item.FullName) : null;
            if (IsLink(item))
                open.Add(item.FullName); // Never followed: it leads out of the installation.
            else if (item is DirectoryInfo child)
            {
                if (child.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected &&
                    !ManagedDiskHostProtection.OthersCanReplace(child, orWrite: true))
                    continue;
                var rules = new DirectorySecurity();
                rules.SetOwner(Administrators);
                rules.SetAccessRuleProtection(false, false);
                child.SetAccessControl(rules);
                ResetContents(child, open);
            }
            else
            {
                var rules = new FileSecurity();
                rules.SetOwner(Administrators);
                rules.SetAccessRuleProtection(false, false);
                ((FileInfo)item).SetAccessControl(rules);
            }
        }
    }

    private static DirectorySecurity Rules()
    {
        var rules = new DirectorySecurity();
        rules.SetOwner(Administrators);
        rules.SetAccessRuleProtection(true, false);
        const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        rules.AddAccessRule(new(LocalSystem, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        rules.AddAccessRule(new(Administrators, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        rules.AddAccessRule(new(Users, FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
        return rules;
    }
}
