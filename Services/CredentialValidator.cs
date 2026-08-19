using System.Runtime.InteropServices;
using System.Security;

namespace AdminToolbox.Services;

public enum CredentialCheckStatus
{
    Success,
    InvalidCredentials,
    UnknownDomain,
    NoDomainController,
    Error
}

public readonly record struct CredentialCheckResult(CredentialCheckStatus Status, string Message)
{
    public bool IsSuccess => Status == CredentialCheckStatus.Success;
}

/// <summary>
/// Verifies domain credentials against a domain controller before they are accepted.
/// A DC is located first (DsGetDcName), then LogonUser runs a LOGON32_LOGON_NETWORK logon:
/// authentication travels over Kerberos/NTLM, the password never leaves the machine in clear
/// text, and network logons never fall back to cached credentials - an unreachable DC fails
/// closed. The DC lookup also rejects local-account and unknown-domain input before any logon
/// attempt is made, so those never touch an account's AD lockout counter.
/// Windows reports every network-logon rejection as ERROR_LOGON_FAILURE, so a failed check
/// cannot distinguish a wrong password from a locked, disabled, or expired account.
/// </summary>
public static class CredentialValidator
{
    private const uint LOGON32_LOGON_NETWORK    = 3;
    private const uint LOGON32_PROVIDER_DEFAULT = 0;

    private const uint DS_DIRECTORY_SERVICE_REQUIRED = 0x00000010;
    private const uint DS_RETURN_DNS_NAME            = 0x40000000;

    private const int ERROR_NO_SUCH_DOMAIN   = 1355;
    private const int ERROR_LOGON_FAILURE    = 1326;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOMAIN_CONTROLLER_INFO
    {
        public IntPtr DomainControllerName;
        public IntPtr DomainControllerAddress;
        public uint   DomainControllerAddressType;
        public Guid   DomainGuid;
        public IntPtr DomainName;
        public IntPtr DnsForestName;
        public uint   Flags;
        public IntPtr DcSiteName;
        public IntPtr ClientSiteName;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int DsGetDcNameW(
        string? computerName,
        string? domainName,
        IntPtr domainGuid,
        string? siteName,
        uint flags,
        out IntPtr domainControllerInfo);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUserW(
        string lpszUsername,
        string? lpszDomain,
        IntPtr lpszPassword,      // LPCWSTR - pinned BSTR, zeroed by the caller
        uint dwLogonType,
        uint dwLogonProvider,
        out IntPtr phToken);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>Validates the credentials off the UI thread. Never throws.</summary>
    public static Task<CredentialCheckResult> ValidateAsync(string username, string? domain, SecureString password)
        => Task.Run(() => Validate(username, domain, password));

    private static CredentialCheckResult Validate(string username, string? domain, SecureString password)
    {
        try
        {
            // domain is null for UPN input; the DNS suffix after '@' names the target domain.
            var target = domain ?? DomainFromUpn(username);
            if (string.IsNullOrWhiteSpace(target))
                return new(CredentialCheckStatus.UnknownDomain,
                    "Could not determine the domain from the username.");

            var located = LocateDomainController(target);
            if (!located.IsSuccess)
                return located;

            return AttemptLogon(username, domain, password);
        }
        catch (Exception ex)
        {
            return new(CredentialCheckStatus.Error, $"Credential check failed: {ex.Message}");
        }
    }

    private static string? DomainFromUpn(string username)
    {
        var at = username.LastIndexOf('@');
        return at >= 0 && at < username.Length - 1 ? username[(at + 1)..] : null;
    }

    private static CredentialCheckResult LocateDomainController(string domain)
    {
        IntPtr info = IntPtr.Zero;
        try
        {
            int rc = DsGetDcNameW(null, domain, IntPtr.Zero, null,
                DS_DIRECTORY_SERVICE_REQUIRED | DS_RETURN_DNS_NAME, out info);

            if (rc == 0)
                return new(CredentialCheckStatus.Success, string.Empty);

            if (rc == ERROR_NO_SUCH_DOMAIN)
                return new(CredentialCheckStatus.UnknownDomain,
                    $"'{domain}' is not a reachable Active Directory domain. Check the domain name, the network, or the VPN connection.");

            return new(CredentialCheckStatus.NoDomainController,
                $"No domain controller for '{domain}' could be reached (error {rc}). Check the network or VPN connection.");
        }
        finally
        {
            if (info != IntPtr.Zero) NetApiBufferFree(info);
        }
    }

    private static CredentialCheckResult AttemptLogon(string username, string? domain, SecureString password)
    {
        IntPtr bstr  = Marshal.SecureStringToGlobalAllocUnicode(password);
        IntPtr token = IntPtr.Zero;
        try
        {
            if (LogonUserW(username, domain, bstr, LOGON32_LOGON_NETWORK, LOGON32_PROVIDER_DEFAULT, out token))
                return new(CredentialCheckStatus.Success, string.Empty);

            int code = Marshal.GetLastWin32Error();
            return code == ERROR_LOGON_FAILURE
                ? new(CredentialCheckStatus.InvalidCredentials,
                    "The domain controller rejected these credentials. The username or password is wrong, or the account is locked, disabled, or expired. Repeated failures count against the domain lockout policy.")
                : new(CredentialCheckStatus.Error, $"Credential check failed (Win32 error {code}).");
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            Marshal.ZeroFreeGlobalAllocUnicode(bstr);
        }
    }
}
