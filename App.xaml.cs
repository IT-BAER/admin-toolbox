using AdminToolbox.Models;
using AdminToolbox.Views;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace AdminToolbox;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _showSignal;
    private Thread? _signalListenerThread;

    private const string MutexName = "AdminToolbox_SingleInstance_IT-BAER";
    // Separate name per elevation level: an elevated start must not hand over to a non-elevated instance.
    private const string EventName = "AdminToolbox_ShowExisting_IT-BAER";
    private const string AdminEventName = EventName + "_Admin";

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private const int SW_RESTORE = 9;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, MutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated instance or another user's instance owns the mutex.
            ShowRunningWithOtherRights();
            Shutdown(0);
            return;
        }

        if (!createdNew)
        {
            // Not the owner: OnExit must not release this mutex
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;

            // Another instance is already running - signal it to show
            ActivateExistingInstance();
            Shutdown(0);
            return;
        }

        // Listen for activation signals from subsequent instances
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset,
            Environment.IsPrivilegedProcess ? AdminEventName : EventName);
        _signalListenerThread = new Thread(ListenForShowSignal) { IsBackground = true };
        _signalListenerThread.Start();

        base.OnStartup(e);

        // Global handler so crashes surface as a message box instead of a silent exit
        DispatcherUnhandledException += (_, ex) =>
        {
            System.Windows.MessageBox.Show(
                $"Unhandled error:\n\n{ex.Exception.GetType().Name}: {ex.Exception.Message}\n\n{ex.Exception.StackTrace}",
                "Admin Toolbox - Fatal Error",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            ex.Handled = true;
            Shutdown(1);
        };

        // Prevent any window from auto-showing before login completes
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        if (LoginWindow.IsLocalModeRemembered)
        {
            CredentialStore.Instance.UseLocalMode();
            ShowDashboard();
        }
        else
        {
            ShowLoginWindow();
        }
    }

    private void ListenForShowSignal()
    {
        while (_showSignal != null)
        {
            try
            {
                _showSignal.WaitOne();
                Dispatcher.Invoke(() =>
                {
                    // Find the topmost visible window and activate it;
                    // if hidden to tray, show MainWindow
                    foreach (Window w in Windows)
                    {
                        if (w.IsVisible)
                        {
                            if (w.WindowState == WindowState.Minimized)
                                w.WindowState = WindowState.Normal;
                            w.Activate();
                            return;
                        }
                    }

                    // All windows hidden (tray) - find MainWindow and restore
                    foreach (Window w in Windows)
                    {
                        if (w is MainWindow main)
                        {
                            main.Show();
                            main.WindowState = WindowState.Normal;
                            main.Activate();
                            return;
                        }
                    }
                });
            }
            catch (ObjectDisposedException) { break; }
        }
    }

    internal static void ShowLoginWindow(bool isLockout = false)
    {
        var login = new LoginWindow(isLockout);
        login.Show();
    }

    internal static void ShowDashboard()
    {
        new MainWindow().Show();

        // Switch shutdown mode now that the main window is open
        Current.ShutdownMode = ShutdownMode.OnLastWindowClose;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Zero-out credentials from memory on exit
        CredentialStore.Instance.Dispose();
        _showSignal?.Dispose();
        _showSignal = null;
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void ShowRunningWithOtherRights() =>
        System.Windows.MessageBox.Show(
            "Admin Toolbox is already running with different rights.\n\nExit it first (right-click its icon in the notification area, then Exit, or close its login window) and start it again.",
            "Admin Toolbox",
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Information);

    private static bool Signal(string eventName)
    {
        if (!EventWaitHandle.TryOpenExisting(eventName, out var signal))
            return false;
        using (signal)
            return signal.Set();
    }

    private static void ActivateExistingInstance()
    {
        // Signal the first instance to restore its window
        try
        {
            if (Signal(AdminEventName) || (!Environment.IsPrivilegedProcess && Signal(EventName)))
                return;
        }
        catch (UnauthorizedAccessException)
        {
            ShowRunningWithOtherRights();
            return;
        }

        if (Environment.IsPrivilegedProcess)
        {
            ShowRunningWithOtherRights();
        }
        else
        {
            // Fallback: try to find and activate via window handle
            var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
            foreach (var proc in System.Diagnostics.Process.GetProcessesByName(currentProcess.ProcessName))
            {
                if (proc.Id != currentProcess.Id && proc.MainWindowHandle != IntPtr.Zero)
                {
                    if (IsIconic(proc.MainWindowHandle))
                        ShowWindow(proc.MainWindowHandle, SW_RESTORE);
                    SetForegroundWindow(proc.MainWindowHandle);
                    break;
                }
            }
        }
    }
}
