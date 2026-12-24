using AdminToolbox.Models;
using AdminToolbox.Services;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace AdminToolbox.Views;

public partial class LoginWindow : FluentWindow
{
    private static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdminToolbox");
    private static readonly string LastUserFile = Path.Combine(SettingsDir, "lastuser.txt");
    private static readonly string LocalModeFile = Path.Combine(SettingsDir, "localmode");

    /// <summary>True when local mode was chosen last; the next start then skips the login window.</summary>
    internal static bool IsLocalModeRemembered => File.Exists(LocalModeFile);

    /// <summary>Consecutive failed checks, kept across lock/unlock so the throttle cannot be reset by locking.</summary>
    private static int _failedAttempts;
    private static DateTime _nextAttemptAllowedUtc = DateTime.MinValue;

    private bool _busy;
    private bool _closed;

    public LoginWindow(bool isLockout = false)
    {
        InitializeComponent();

        if (isLockout)
        {
            SubtitleText.Text = "Session locked. Re-enter your password to continue.";

            // The process can be elevated: local mode here would hand admin tools to anyone at a locked toolbox.
            LocalModeButton.Visibility = Visibility.Collapsed;
        }

        // Restore last used username
        try
        {
            if (File.Exists(LastUserFile))
                UsernameBox.Text = File.ReadAllText(LastUserFile).Trim();
        }
        catch { /* non-critical */ }

        // ShutdownMode is OnExplicitShutdown here, so closing without a sign-in must end the process.
        Closed += (_, _) =>
        {
            _closed = true;
            if (!CredentialStore.Instance.HasCredentials && !CredentialStore.Instance.IsLocalMode)
                Application.Current.Shutdown();
        };

        Loaded += (_, _) =>
        {
            if (string.IsNullOrEmpty(UsernameBox.Text))
                UsernameBox.Focus();
            else
                PasswordBox.Focus();
        };
    }

    private async void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await SignInAsync();
    }

    private async void SignInButton_Click(object sender, RoutedEventArgs e) => await SignInAsync();

    private async Task SignInAsync()
    {
        if (_busy) return;

        ErrorText.Visibility = Visibility.Collapsed;

        var cooldown = _nextAttemptAllowedUtc - DateTime.UtcNow;
        if (cooldown > TimeSpan.Zero)
        {
            ShowError($"Too many failed attempts. Wait {Math.Ceiling(cooldown.TotalSeconds):0} seconds before retrying.");
            return;
        }

        var raw = UsernameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            ShowError("Please enter a username.");
            return;
        }

        if (string.IsNullOrEmpty(PasswordBox.Password))
        {
            ShowError("Please enter a password.");
            return;
        }

        // Parse username / domain
        string username;
        string? domain;
        if (raw.Contains('@'))
        {
            // UPN format: user@domain - pass full UPN as username, no separate domain
            username = raw;
            domain   = null;
        }
        else if (raw.Contains('\\'))
        {
            // SAM format: DOMAIN\user
            var parts = raw.Split('\\', 2);
            domain    = parts[0];
            username  = parts[1];
        }
        else
        {
            ShowError("Enter username as user@domain or DOMAIN\\user.");
            return;
        }

        // WPF-UI's PasswordBox doesn't expose SecurePassword natively, so we must build it manually here.
        // While not fully memory-hardened at the UI edge, DPAPI still protects the password while resting in the CredentialStore.
        var secPwd = new SecureString();
        foreach (var c in PasswordBox.Password)
            secPwd.AppendChar(c);
        secPwd.MakeReadOnly();

        try
        {
            SetBusy(true);

            // Credentials are only accepted once a domain controller has confirmed them.
            // This is a correctness gate, not a privilege boundary: AD still authorizes every launched tool.
            var result = await CredentialValidator.ValidateAsync(username, domain, secPwd);

            // The window was closed during the check; the app is already shutting down.
            if (_closed) return;

            if (!result.IsSuccess)
            {
                if (result.Status == CredentialCheckStatus.InvalidCredentials)
                    RegisterFailure();
                else
                    ResetThrottle();

                ShowError(result.Message);
                PasswordBox.Password = string.Empty;
                PasswordBox.Focus();
                return;
            }

            ResetThrottle();

            CredentialStore.Instance.Store(
                username:    username,
                domain:      domain,
                displayName: raw,
                password:    secPwd);
        }
        finally
        {
            secPwd.Dispose();
            SetBusy(false);
        }

        // Save username for next session
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(LastUserFile, raw);
        }
        catch { /* non-critical */ }

        // Separate from the username: a write failure there must not keep local mode active
        try { File.Delete(LocalModeFile); }
        catch { /* non-critical */ }

        App.ShowDashboard();
        Close();
    }

    private void LocalModeButton_Click(object sender, RoutedEventArgs e)
    {
        CredentialStore.Instance.UseLocalMode();

        // Remember the choice for the next start
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(LocalModeFile, string.Empty);
        }
        catch { /* non-critical */ }

        App.ShowDashboard();
        Close();
    }

    /// <summary>Back off after repeated bad passwords so the tool cannot drive an account into AD lockout.</summary>
    private static void RegisterFailure()
    {
        _failedAttempts++;
        if (_failedAttempts >= 3)
            _nextAttemptAllowedUtc = DateTime.UtcNow.AddSeconds(5 * (_failedAttempts - 2));
    }

    private static void ResetThrottle()
    {
        _failedAttempts = 0;
        _nextAttemptAllowedUtc = DateTime.MinValue;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignInButton.IsEnabled = !busy;
        LocalModeButton.IsEnabled = !busy;
        UsernameBox.IsEnabled  = !busy;
        PasswordBox.IsEnabled  = !busy;
    }

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }
}
