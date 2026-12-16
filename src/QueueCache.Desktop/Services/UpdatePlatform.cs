using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace QueueCache.Desktop.Services;

internal sealed record UpdatePlatform(bool? TestSigning, bool? SecureBoot)
{
    public bool AllowsLab => TestSigning == true && SecureBoot == false;

    // Query the live code integrity flags, not the boot configuration for the next restart.
    [StructLayout(LayoutKind.Sequential)]
    private struct CodeIntegrity
    {
        public uint Length;
        public uint Options;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, ref CodeIntegrity data, uint length, nint returned);

    public static UpdatePlatform Read()
    {
        bool? test = null, secure = null;
        if (OperatingSystem.IsWindows())
        {
            var data = new CodeIntegrity { Length = 8 };
            if (NtQuerySystemInformation(103, ref data, data.Length, 0) >= 0)
                test = (data.Options & 2) != 0;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
                secure = key?.GetValue("UEFISecureBootEnabled") switch { 0 => false, 1 => true, _ => null };
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        }
        return new(test, secure);
    }

    public static bool IsLab(Version version)
    {
        try
        {
            using var info = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "build-info.json")));
            var root = info.RootElement;
            return root.TryGetProperty("version", out var number) && number.GetString() == version.ToString() &&
                root.TryGetProperty("signing", out var signing) && signing.GetString() == "lab";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}
