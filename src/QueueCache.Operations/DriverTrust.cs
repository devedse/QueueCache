namespace QueueCache.Operations;

/// <summary>What setup makes of Windows' answer about a driver signature.</summary>
public static class DriverTrust
{
    // CRYPT_E_NO_REVOCATION_CHECK, CRYPT_E_REVOCATION_OFFLINE, CERT_E_REVOCATION_FAILURE.
    private static readonly uint[] Unanswered = [0x80092012, 0x80092013, 0x800B010E];
    // CERT_TRUST_REVOCATION_STATUS_UNKNOWN, CERT_TRUST_IS_OFFLINE_REVOCATION.
    private const uint UnansweredChain = 0x00000040 | 0x01000000;

    /// <summary>
    /// The signature is fine as far as Windows could see, but Windows could not find out whether the certificate
    /// was withdrawn, for example without internet access. Any other finding is final, and so is a known
    /// revocation of one certificate while the status of another is unknown.
    /// </summary>
    /// <param name="status">What WinVerifyTrust returned with revocation checking on.</param>
    /// <param name="chainErrors">The signer chain's error status, or null when Windows gave no chain.</param>
    public static bool OnlyRevocationUnanswered(uint status, uint? chainErrors) =>
        chainErrors is uint errors && (errors & ~UnansweredChain) == 0 &&
        (status == 0 ? errors != 0 : Unanswered.Contains(status));
}
