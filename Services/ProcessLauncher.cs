using AdminToolbox.Models;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;

namespace AdminToolbox.Services;

/// <summary>
/// Launches MMC snap-ins using CreateProcessWithLogonW (runas /netonly equivalent)
/// so the GUI runs under the local interactive session but network authentication
/// uses the supplied domain admin credentials.
/// No plain-text password is ever written to a string; it is extracted from the
/// SecureString in a pinned GCHandle and zeroed immediately after the LogonW call.
/// </summary>
public static class ProcessLauncher
{
    // mmc.exe is marked highestAvailable, so a non-elevated local admin gets error 740.
    // RunAsInvoker starts it with the app's own token; an elevated app still starts elevated tools.
    static ProcessLauncher() => Environment.SetEnvironmentVariable("__COMPAT_LAYER", "RunAsInvoker");

    public static void Launch(AdminTool tool)
    {
        // Not expanded from %SystemRoot%: the user can change that variable, and this path is started elevated.
        var mscExpanded = Path.Combine(Environment.SystemDirectory, Path.GetFileName(tool.MscPath));

        if (tool.RequiresLocalAdmin && !Environment.IsPrivilegedProcess)
        {
            // These snap-ins refuse to open without a local admin token. An elevated start cannot carry
            // the /netonly credentials, so they run as the local user or the account entered in UAC.
            using var elevated = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mmc.exe"))
            {
                Arguments = $"\"{mscExpanded}\"",
                UseShellExecute = true,
                Verb = "runas"
            });
            return;
        }

        var store = CredentialStore.Instance;
        if (store.IsLocalMode)
        {
            // The child inherits the app's token and environment.
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mmc.exe"))
            {
                ArgumentList = { mscExpanded },
                UseShellExecute = false
            });
            return;
        }

        if (!store.HasCredentials)
            throw new InvalidOperationException("No credentials stored.");

        var commandLine = $"mmc.exe \"{mscExpanded}\"";

        // GetPassword returns the stored reference - we do NOT own it, so no using/dispose.
        // The CredentialStore disposes it on Lock or app exit.
        var pwd = store.GetPassword();
        LaunchWithLogon(store.Username!, store.Domain, pwd, commandLine);
    }

    // -------------------------------------------------------------------------
    // P/Invoke
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int    cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint   dwX, dwY, dwXSize, dwYSize;
        public uint   dwXCountChars, dwYCountChars;
        public uint   dwFillAttribute;
        public uint   dwFlags;
        public short  wShowWindow, cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public uint   dwProcessId, dwThreadId;
    }

    private const uint LOGON_NETCREDENTIALS_ONLY = 2; // equivalent to runas /netonly
    private const uint CREATE_DEFAULT_ERROR_MODE = 0x04000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithLogonW(
        string lpUsername,
        string? lpDomain,
        IntPtr lpPassword,          // LPCWSTR - we pass the pinned BSTR ourselves
        uint dwLogonFlags,
        string? lpApplicationName,
        string lpCommandLine,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Environment block for CreateProcessWithLogonW, which does not inherit the caller's environment and
    /// rejects blocks above 32,767 characters. The longest variables are left out when it would not fit.
    /// </summary>
    private static string BuildEnvironmentBlock()
    {
        const int maxChars = 32_000;
        var length = 0;
        var entries = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(e => $"{e.Key}={e.Value}\0")
            .OrderBy(e => e.Length)
            .TakeWhile(e => (length += e.Length) <= maxChars)
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase);
        return string.Concat(entries) + "\0";
    }

    private static void LaunchWithLogon(
        string username,
        string? domain,
        SecureString password,
        string commandLine)
    {
        // Marshal the SecureString to an unmanaged BSTR and zero it immediately after use.
        IntPtr bstr = Marshal.SecureStringToGlobalAllocUnicode(password);
        IntPtr environment = IntPtr.Zero;
        try
        {
            environment = Marshal.StringToHGlobalUni(BuildEnvironmentBlock());
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };

            bool ok = CreateProcessWithLogonW(
                username,
                domain,
                bstr,
                LOGON_NETCREDENTIALS_ONLY,
                null,
                commandLine,
                CREATE_DEFAULT_ERROR_MODE | CREATE_UNICODE_ENVIRONMENT,
                environment,
                null,
                ref si,
                out var pi);

            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            // We do not wait for the child process - close handles immediately.
            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
        }
        finally
        {
            // Zero the BSTR in unmanaged memory before freeing.
            Marshal.ZeroFreeGlobalAllocUnicode(bstr);
            Marshal.FreeHGlobal(environment);
        }
    }
}
