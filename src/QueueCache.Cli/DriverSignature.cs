using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using QueueCache.Operations;

namespace QueueCache.Cli;

// Private Setup operation. Return only the signer from the successful driver-policy
// transaction. Setup applies its publisher pins to that signer, including for members.
[SupportedOSPlatform("windows")]
internal static class DriverSignature
{
    private static readonly Guid DriverActionVerify = new("F750E6C3-38EE-11D1-85E5-00C04FC295EE");
    private const uint FileChoice = 1, CatalogChoice = 2;
    private const uint StateVerify = 1, StateClose = 2;

    internal sealed record Facts(string Path, string? Catalog, string? MemberTag, string Subject,
        string Thumbprint, string[] Usages, string[] Chain, DateTime VerifiedAsOfUtc, bool RevocationChecked)
    {
        public string Status => "Valid";
    }

    internal static Facts Verify(string path, string? catalog)
    {
        path = Path.GetFullPath(path);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (catalog is null)
        {
            // WTD_CHOICE_FILE only. Never search installed catalogs for an embedded signature.
            return VerifySubject(new TrustFile
            {
                Size = Marshal.SizeOf<TrustFile>(), Path = path, File = file.DangerousGetHandle()
            }, FileChoice, path, null, null);
        }

        catalog = Path.GetFullPath(catalog);
        using var catalogLock = File.OpenHandle(catalog, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!CryptCATAdminAcquireContext2(out var admin, in DriverActionVerify, "SHA256", 0, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        byte[]? hash = null;
        try
        {
            // Hash with the Windows SIP for this file type. Supply the same handle,
            // context, bytes and uppercase member tag to the explicit catalog choice.
            hash = GC.AllocateArray<byte>(32, pinned: true);
            uint size = (uint)hash.Length;
            if (!CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, hash, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (size != hash.Length)
                throw new InvalidDataException("Expected a SHA-256 catalog member hash.");
            var tag = Convert.ToHexString(hash);
            return VerifySubject(new TrustCatalog
            {
                Size = Marshal.SizeOf<TrustCatalog>(), Catalog = catalog, MemberTag = tag, Path = path,
                File = file.DangerousGetHandle(), Hash = Marshal.UnsafeAddrOfPinnedArrayElement(hash, 0),
                HashSize = size, Admin = admin
            }, CatalogChoice, path, catalog, tag);
        }
        finally
        {
            GC.KeepAlive(hash);
            CryptCATAdminReleaseContext(admin, 0);
        }
    }

    /// <summary>
    /// Asks Windows with revocation checking. When the only thing missing is the answer whether the certificate was
    /// withdrawn, asks again without that question, so setup also works without internet access. The facts say so.
    /// </summary>
    private static Facts VerifySubject<T>(T subject, uint choice, string path, string? catalog, string? tag)
        where T : struct =>
        Evaluate(subject, choice, path, catalog, tag, revocation: true) ??
        Evaluate(subject, choice, path, catalog, tag, revocation: false)!;

    /// <summary>The verified signer, or null when only the revocation status is unknown. Throws on anything else.</summary>
    private static Facts? Evaluate<T>(T subject, uint choice, string path, string? catalog, string? tag, bool revocation)
        where T : struct
    {
        var data = new TrustData
        {
            Size = Marshal.SizeOf<TrustData>(), UIChoice = 2, // WTD_UI_NONE
            RevocationChecks = revocation ? 1u : 0, // WTD_REVOKE_WHOLECHAIN or WTD_REVOKE_NONE
            ProviderFlags = revocation ? 0x80u : 0x10, // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT or _CHECK_NONE
            Choice = choice, StateAction = StateVerify,
            Subject = Marshal.AllocHGlobal(Marshal.SizeOf<T>())
        };
        try
        {
            Marshal.StructureToPtr(subject, data.Subject, false);
            try
            {
                // Leave timestamp and expiry evaluation to Windows. Only LONG zero is success.
                var status = WinVerifyTrust(-1, in DriverActionVerify, ref data);
                if (revocation && DriverTrust.OnlyRevocationUnanswered((uint)status, ReadChainErrors(data.State)))
                    return null;
                if (status != 0)
                    throw new InvalidDataException($"Driver trust failed for {path} (catalog: {catalog ?? "none"}, 0x{status:X8}).");
                return ReadSigner(data.State, path, catalog, tag, revocation);
            }
            finally
            {
                data.StateAction = StateClose;
                WinVerifyTrust(-1, in DriverActionVerify, ref data);
                Marshal.DestroyStructure<T>(data.Subject);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(data.Subject);
        }
    }

    /// <summary>The error status of the only signer's chain, or null when there is no such chain.</summary>
    private static uint? ReadChainErrors(nint state)
    {
        var provider = state == 0 ? 0 : WTHelperProvDataFromStateData(state);
        var signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == 0 || WTHelperGetProvSignerFromChain(provider, 1, false, 0) != 0) return null;
        var chain = Marshal.PtrToStructure<ProviderSigner>(signer).ChainContext;
        return chain == 0 ? null : Marshal.PtrToStructure<ChainContext>(chain).ErrorStatus;
    }

    private static Facts ReadSigner(nint state, string path, string? catalog, string? tag, bool revocation)
    {
        var provider = state == 0 ? 0 : WTHelperProvDataFromStateData(state);
        var signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == 0 || WTHelperGetProvSignerFromChain(provider, 1, false, 0) != 0)
            throw new InvalidDataException("Missing or ambiguous verified driver signer.");
        var info = Marshal.PtrToStructure<ProviderSigner>(signer);
        if (info.Error != 0 || info.CertificateCount < 2 || info.ChainContext == 0)
            throw new InvalidDataException($"Invalid driver signer chain (0x{info.Error:X8}).");
        // Reject unresolved chain errors even if local policy would otherwise tolerate them.
        var errors = Marshal.PtrToStructure<ChainContext>(info.ChainContext).ErrorStatus;
        if (errors != 0)
            throw new InvalidDataException($"Driver chain trust errors (0x{errors:X8}).");

        var chain = new string[info.CertificateCount];
        string subject = "";
        string[] usages = [];
        for (uint i = 0; i < chain.Length; i++)
        {
            var entry = WTHelperGetProvCertFromChain(signer, i);
            var context = entry == 0 ? 0 : Marshal.PtrToStructure<ProviderCertificate>(entry).Context;
            if (context == 0)
                throw new InvalidDataException("Incomplete verified driver signer chain.");
            using var certificate = new X509Certificate2(context);
            chain[i] = certificate.Thumbprint;
            if (i == 0)
            {
                subject = certificate.Subject;
                usages = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                    .SelectMany(extension => extension.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>())
                    .Select(oid => oid.Value!).ToArray();
            }
        }
        long time = ((long)info.TimeHigh << 32) | info.TimeLow;
        return new(path, catalog, tag, subject, chain[0], usages, chain, DateTime.FromFileTimeUtc(time), revocation);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        public int Size;
        public string Path;
        public nint File, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustCatalog
    {
        public int Size, Version;
        public string Catalog, MemberTag, Path;
        public nint File, Hash;
        public uint HashSize;
        public nint CatalogContext, Admin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public nint Policy, Sip;
        public uint UIChoice, RevocationChecks, Choice;
        public nint Subject;
        public uint StateAction;
        public nint State, Url;
        public uint ProviderFlags, UIContext;
        public nint SignatureSettings;
    }

    // CRYPT_PROVIDER_SGNR (FILETIME has DWORD alignment).
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderSigner
    {
        public uint Size, TimeLow, TimeHigh, CertificateCount;
        public nint Certificates;
        public uint SignerType;
        public nint SignerInfo;
        public uint Error, CounterSignerCount;
        public nint CounterSigners, ChainContext;
    }

    // Prefixes of CERT_CHAIN_CONTEXT and CRYPT_PROVIDER_CERT.
    [StructLayout(LayoutKind.Sequential)]
    private struct ChainContext
    {
        public uint Size, ErrorStatus;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public nint Context;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, in Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint index, bool counterSigner, uint counterIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint index);
    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptCATAdminAcquireContext2(out nint admin, in Guid subsystem, string algorithm, nint policy, uint flags);
    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(nint admin, SafeFileHandle file, ref uint size, [Out] byte[] hash, uint flags);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern bool CryptCATAdminReleaseContext(nint admin, uint flags);
}
