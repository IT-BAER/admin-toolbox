using AdminToolbox.Models;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.DirectoryServices.Protocols;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AdminToolbox.Services;

public sealed record LapsComputer(
    string Name,
    string DistinguishedName,
    string? DnsName,
    string? OperatingSystem,
    string? Description,
    DateTime? ExpiryUtc)
{
    public bool HasLaps => ExpiryUtc is not null;
    public string ExpiryText => ExpiryUtc is { } e ? $"expires {e.ToLocalTime():yyyy-MM-dd HH:mm}" : "no LAPS";
}

/// <summary>
/// Windows LAPS lookups against AD. Every call runs under a LOGON32_LOGON_NEW_CREDENTIALS token
/// built from the stored admin credentials (in-process equivalent of runas /netonly), so both the
/// LDAP bind and the DPAPI-NG decryption (which contacts the DC key service) use the admin account.
/// </summary>
public static class LapsService
{
    private const string ExpiryAttr    = "msLAPS-PasswordExpirationTime";
    private const string EncryptedAttr = "msLAPS-EncryptedPassword";
    private const string ClearAttr     = "msLAPS-Password";

    public static Task<List<LapsComputer>> LoadComputersAsync() => Task.Run(() => AsAdmin(() =>
    {
        using var conn = Connect();
        var request = new SearchRequest(DefaultNamingContext(conn), "(objectCategory=computer)", SearchScope.Subtree,
            "cn", "dNSHostName", "operatingSystem", "description", ExpiryAttr);
        var paging = new PageResultRequestControl(500);
        request.Controls.Add(paging);

        var result = new List<LapsComputer>();
        while (true)
        {
            var response = (SearchResponse)conn.SendRequest(request);
            foreach (SearchResultEntry e in response.Entries)
                result.Add(new LapsComputer(
                    Str(e, "cn") ?? e.DistinguishedName,
                    e.DistinguishedName,
                    Str(e, "dNSHostName"),
                    Str(e, "operatingSystem"),
                    Str(e, "description"),
                    LapsPayload.FromAdFileTime(Str(e, ExpiryAttr))));

            var cookie = response.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie;
            if (cookie is null || cookie.Length == 0) break;
            paging.Cookie = cookie;
        }
        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }));

    /// <summary>
    /// Reads and decrypts as the admin account. If that account is not an authorized decryptor,
    /// decryption is retried as the logged-on Windows user (same right as running Get-LapsADPassword).
    /// </summary>
    public static Task<LapsSecret> GetPasswordAsync(LapsComputer computer) => Task.Run(() =>
    {
        var (encrypted, clear) = AsAdmin(() =>
        {
            using var conn = Connect();
            var entry = ReadEntry(conn, computer.DistinguishedName, EncryptedAttr, ClearAttr);
            return (Bytes(entry, EncryptedAttr), Str(entry, ClearAttr));
        });

        if (encrypted is not null)
        {
            var blob = LapsPayload.ExtractEncryptedBlob(encrypted);
            var plain = AsAdmin(() => TryDecrypt(blob)) ?? TryDecrypt(blob)
                ?? throw new InvalidOperationException(
                    $"LAPS password decryption refused. Neither {CredentialStore.Instance.DisplayName} nor {Environment.UserDomainName}\\{Environment.UserName} is an authorized LAPS decryptor.");
            try { return LapsPayload.ParseDecrypted(plain); }
            finally { Array.Clear(plain); }
        }
        if (clear is not null)
            return LapsPayload.ParseJson(clear);

        // AD hides confidential attributes without an error when read access is missing.
        throw new InvalidOperationException(
            $"No LAPS password found for {computer.Name}. The client is not managed by LAPS, or {CredentialStore.Instance.DisplayName} may not read it.");
    });

    /// <summary>Sets the expiry to now (as Set-LapsADPasswordExpirationTime does) and returns the stored value.</summary>
    public static Task<DateTime?> ExpireNowAsync(LapsComputer computer) => Task.Run(() => AsAdmin(() =>
    {
        using var conn = Connect();
        conn.SendRequest(new ModifyRequest(computer.DistinguishedName, DirectoryAttributeOperation.Replace,
            ExpiryAttr, LapsPayload.ToAdFileTime(DateTime.UtcNow)));
        return LapsPayload.FromAdFileTime(Str(ReadEntry(conn, computer.DistinguishedName, ExpiryAttr), ExpiryAttr));
    }));

    // -------------------------------------------------------------------------
    // LDAP
    // -------------------------------------------------------------------------

    private static LdapConnection Connect()
    {
        // shortcut: targets the workstation's AD domain; admin accounts from another domain are not supported.
        var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
        if (string.IsNullOrWhiteSpace(domain))
            throw new InvalidOperationException("This computer is not joined to an Active Directory domain.");

        // No explicit credential: Negotiate uses the impersonated NEW_CREDENTIALS token.
        var conn = new LdapConnection(new LdapDirectoryIdentifier(domain, 389), null, AuthType.Negotiate)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        conn.SessionOptions.ProtocolVersion = 3;
        conn.SessionOptions.Signing = true;
        conn.SessionOptions.Sealing = true;
        conn.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
        conn.Bind();
        return conn;
    }

    private static string DefaultNamingContext(LdapConnection conn)
    {
        var rootDse = ReadEntry(conn, "", "defaultNamingContext");
        return Str(rootDse, "defaultNamingContext")
            ?? throw new InvalidOperationException("RootDSE returned no defaultNamingContext.");
    }

    private static SearchResultEntry ReadEntry(LdapConnection conn, string dn, params string[] attributes)
    {
        var response = (SearchResponse)conn.SendRequest(
            new SearchRequest(dn, "(objectClass=*)", SearchScope.Base, attributes));
        return response.Entries.Count > 0
            ? response.Entries[0]
            : throw new InvalidOperationException($"'{dn}' was not found in Active Directory.");
    }

    private static DirectoryAttribute? Attr(SearchResultEntry entry, string name)
    {
        foreach (string key in entry.Attributes.AttributeNames)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return entry.Attributes[key];
        return null;
    }

    private static string? Str(SearchResultEntry entry, string name) =>
        Attr(entry, name) is { Count: > 0 } a ? a.GetValues(typeof(string))[0] as string : null;

    private static byte[]? Bytes(SearchResultEntry entry, string name) =>
        Attr(entry, name) is { Count: > 0 } a ? a.GetValues(typeof(byte[]))[0] as byte[] : null;

    // -------------------------------------------------------------------------
    // Impersonation and DPAPI-NG
    // -------------------------------------------------------------------------

    private const uint LOGON32_LOGON_NEW_CREDENTIALS = 9;
    private const uint LOGON32_PROVIDER_WINNT50      = 3;
    private const uint NCRYPT_SILENT_FLAG            = 0x40;
    private const int  NTE_DECRYPTION_FAILURE        = unchecked((int)0x8009002C);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUserW(
        string lpszUsername,
        string? lpszDomain,
        IntPtr lpszPassword,      // LPCWSTR - pinned BSTR, zeroed by the caller
        uint dwLogonType,
        uint dwLogonProvider,
        out SafeAccessTokenHandle phToken);

    [DllImport("ncrypt.dll")]
    private static extern int NCryptUnprotectSecret(
        IntPtr phDescriptor,
        uint dwFlags,
        byte[] pbProtectedBlob,
        uint cbProtectedBlob,
        IntPtr pMemPara,
        IntPtr hWnd,
        out IntPtr ppbData,
        out uint pcbData);

    [DllImport("kernel32.dll", EntryPoint = "RtlZeroMemory")]
    private static extern void ZeroMemory(IntPtr dest, UIntPtr size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static T AsAdmin<T>(Func<T> action)
    {
        var store = CredentialStore.Instance;
        if (!store.HasCredentials)
            throw new InvalidOperationException("No credentials stored.");

        SafeAccessTokenHandle token;
        IntPtr bstr = Marshal.SecureStringToGlobalAllocUnicode(store.GetPassword());
        try
        {
            if (!LogonUserW(store.Username!, store.Domain, bstr,
                    LOGON32_LOGON_NEW_CREDENTIALS, LOGON32_PROVIDER_WINNT50, out token))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(bstr);
        }

        using (token)
            return WindowsIdentity.RunImpersonated(token, action);
    }

    /// <summary>Returns null when the calling identity is not an authorized decryptor.</summary>
    private static byte[]? TryDecrypt(byte[] blob)
    {
        int rc = NCryptUnprotectSecret(IntPtr.Zero, NCRYPT_SILENT_FLAG, blob, (uint)blob.Length,
            IntPtr.Zero, IntPtr.Zero, out var data, out var length);
        if (rc == NTE_DECRYPTION_FAILURE)
            return null;
        if (rc != 0)
            throw new InvalidOperationException($"LAPS password decryption failed (0x{rc:X8}).");

        try
        {
            var plain = new byte[length];
            Marshal.Copy(data, plain, 0, (int)length);
            return plain;
        }
        finally
        {
            ZeroMemory(data, (UIntPtr)length);
            LocalFree(data);
        }
    }
}
