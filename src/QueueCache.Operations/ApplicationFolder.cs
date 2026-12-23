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

    /// <summary>Protects the folder, or refuses it before anything is installed. Other programs' folders are never changed.</summary>
    public static void Prepare(string path)
    {
        path = ManagedDiskPaths.ValidateLocalDirectory(path);
        if (IsBelow(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)))
            return;
        try { Protect(new DirectoryInfo(path)); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException or NotSupportedException or InvalidOperationException)
        {
            throw new IOException($"{path} cannot be protected against changes by other accounts: {ex.Message} Install QueueCache in Program Files.", ex);
        }
    }

    /// <summary>Whether a path is a folder inside another one, not that folder itself.</summary>
    internal static bool IsBelow(string path, string folder) =>
        folder.Length > 0 && path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static void Protect(DirectoryInfo folder)
    {
        var parent = folder.Parent ?? throw new IOException("Choose a folder, not a whole drive.");
        PrepareParent(parent);
        if (!folder.Exists)
        {
            folder.Create(Rules());
            return;
        }
        RefuseLink(folder);
        // An installed QueueCache is protected in place. Any other content belongs to something else, or was put there
        // by an account that must not choose what Windows runs.
        if (!IsInstalledIn(folder.FullName))
        {
            if (!ManagedDiskHostProtection.OthersCanReplace(folder, orWrite: true))
                return;
            if (folder.EnumerateFileSystemInfos().Any())
                throw new IOException($"{folder.FullName} already holds other files and other accounts can change it. QueueCache runs programs from its folder " +
                    "as Windows itself. Choose a new folder, or Program Files.");
        }
        // The folder first: from then on no other account can add anything below it.
        folder.SetAccessControl(Rules());
        ResetContents(folder);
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
            folder.Create(Rules());
            return;
        }
        RefuseLink(folder);
        if (ManagedDiskHostProtection.OthersCanReplace(folder))
            throw new IOException($"Other accounts can rename or replace {folder.FullName}, and QueueCache runs programs from below it as Windows itself. " +
                $"Install QueueCache in Program Files or directly on the drive, for example {folder.Root.FullName}QueueCache.");
    }

    private static void RefuseLink(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"{item.FullName} is a link to another place. Choose a folder without links.");
    }

    /// <summary>Administrators own everything below the folder and only its inherited rules apply.</summary>
    private static void ResetContents(DirectoryInfo folder)
    {
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            RefuseLink(item);
            if (item is DirectoryInfo child)
            {
                var rules = new DirectorySecurity();
                rules.SetOwner(Administrators);
                rules.SetAccessRuleProtection(false, false);
                child.SetAccessControl(rules);
                ResetContents(child);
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
