using AdminToolbox.Services;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace AdminToolbox.Views;

public partial class LapsWindow : FluentWindow
{
    private const int ClipboardClearSeconds = 30;
    private const string Mask = "••••••••••••";

    private List<LapsComputer> _all = new();
    private LapsSecret? _secret;
    private bool _revealed;
    private bool _busy;
    private bool _closed;
    private string? _clipboardValue;
    private readonly DispatcherTimer _clipboardTimer = new() { Interval = TimeSpan.FromSeconds(ClipboardClearSeconds) };

    public LapsWindow()
    {
        InitializeComponent();
        _clipboardTimer.Tick += (_, _) => ClearOwnClipboard();
        Loaded += async (_, _) =>
        {
            SearchBox.Focus();
            await LoadComputersAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            ClearOwnClipboard();
            _secret = null;
        };
    }

    // -----------------------------------------------------------------------
    // Computer list
    // -----------------------------------------------------------------------
    private async Task LoadComputersAsync()
    {
        SetStatus("Loading computers from Active Directory…");
        try
        {
            _all = await LapsService.LoadComputersAsync();
            ApplyFilter();
            SetStatus($"{_all.Count} computers, {_all.Count(c => c.HasLaps)} managed by LAPS.");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not load computers: {ex.Message}", error: true);
        }
    }

    private void ApplyFilter()
    {
        var term = SearchBox.Text.Trim();
        var hits = term.Length == 0
            ? _all
            : _all.Where(c => c.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                           || (c.Description?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                  .OrderBy(c => c.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                  .ToList();

        ResultsList.ItemsSource = hits;
        if (term.Length > 0 && hits.Count > 0)
            ResultsList.SelectedIndex = 0;
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ApplyFilter();

    private async void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                MoveSelection(+1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                e.Handled = true;
                await GetPasswordAsync();
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        var count = ResultsList.Items.Count;
        if (count == 0) return;
        ResultsList.SelectedIndex = Math.Clamp(ResultsList.SelectedIndex + delta, 0, count - 1);
        ResultsList.ScrollIntoView(ResultsList.SelectedItem);
    }

    private async void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await GetPasswordAsync();

    private async void ResultsList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await GetPasswordAsync();
    }

    private void ResultsList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        HideSecret();
        if (ResultsList.SelectedItem is not LapsComputer c)
        {
            DetailsPanel.Visibility = Visibility.Collapsed;
            EmptyText.Visibility = Visibility.Visible;
            return;
        }

        EmptyText.Visibility = Visibility.Collapsed;
        DetailsPanel.Visibility = Visibility.Visible;
        NameText.Text = c.Name;
        InfoText.Text = string.Join("  ·  ", new[] { c.DnsName, c.OperatingSystem }.Where(s => !string.IsNullOrEmpty(s)));
        DescriptionText.Text = c.Description ?? "";
        DescriptionText.Visibility = string.IsNullOrEmpty(c.Description) ? Visibility.Collapsed : Visibility.Visible;
        ExpiryText.Text = c.HasLaps ? $"LAPS password {c.ExpiryText}" : "No LAPS password expiry in AD (not managed by Windows LAPS).";
    }

    // -----------------------------------------------------------------------
    // Password
    // -----------------------------------------------------------------------
    private async void GetPasswordButton_Click(object sender, RoutedEventArgs e) => await GetPasswordAsync();

    private async Task GetPasswordAsync()
    {
        if (_busy || ResultsList.SelectedItem is not LapsComputer c) return;

        SetBusy(true);
        SetStatus($"Reading LAPS password of {c.Name}…");
        try
        {
            var secret = await LapsService.GetPasswordAsync(c);
            if (_closed || !ReferenceEquals(ResultsList.SelectedItem, c)) return;   // closed or selection moved on meanwhile

            _secret = secret;
            _revealed = false;
            AccountText.Text = secret.Account;
            RotatedText.Text = secret.PasswordSetUtc is { } set ? $"Set {set.ToLocalTime():yyyy-MM-dd HH:mm}" : "";
            RenderPassword();
            SecretPanel.Visibility = Visibility.Visible;
            CopyPassword($"LAPS password of {c.Name} copied.");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, error: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RevealButton_Click(object sender, RoutedEventArgs e)
    {
        _revealed = !_revealed;
        RenderPassword();
    }

    private void RenderPassword()
    {
        PasswordText.Text = _revealed ? _secret?.Password ?? "" : Mask;
        RevealIcon.Symbol = _revealed ? SymbolRegular.EyeOff24 : SymbolRegular.Eye24;
    }

    private void HideSecret()
    {
        _secret = null;
        _revealed = false;
        PasswordText.Text = "";
        AccountText.Text = "";
        SecretPanel.Visibility = Visibility.Collapsed;
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e) => CopyPassword("Password copied.");

    private void CopyPassword(string message)
    {
        if (_secret is null) return;
        try
        {
            SetClipboardPrivate(_secret.Password);
            _clipboardValue = _secret.Password;
            _clipboardTimer.Stop();
            _clipboardTimer.Start();
            SetStatus($"{message} The clipboard is cleared in {ClipboardClearSeconds} s.");
        }
        catch (ExternalException ex)
        {
            SetStatus($"Clipboard is busy: {ex.Message}", error: true);
        }
    }

    /// <summary>
    /// Copies text with the formats Windows honours to keep it out of clipboard history (Win+V)
    /// and cloud clipboard sync.
    /// </summary>
    private static void SetClipboardPrivate(string text)
    {
        var data = new System.Windows.DataObject();
        data.SetText(text);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        System.Windows.Clipboard.SetDataObject(data, copy: true);
    }

    /// <summary>Clears the clipboard only if it still holds the password this window copied.</summary>
    private void ClearOwnClipboard()
    {
        _clipboardTimer.Stop();
        if (_clipboardValue is null) return;
        try
        {
            if (System.Windows.Clipboard.ContainsText() && System.Windows.Clipboard.GetText() == _clipboardValue)
                System.Windows.Clipboard.Clear();
        }
        catch (ExternalException) { /* clipboard locked by another app; nothing safer to do */ }
        _clipboardValue = null;
    }

    // -----------------------------------------------------------------------
    // Expire (Reset-Laps)
    // -----------------------------------------------------------------------
    private async void ExpireButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || ResultsList.SelectedItem is not LapsComputer c) return;

        var answer = MessageBox.Show(
            $"Expire the LAPS password of {c.Name} now?\n\n" +
            "The client sets a new password at its next LAPS processing cycle (by default within one hour). " +
            "The current password stays valid until then.",
            "Expire LAPS password",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);
        if (answer != System.Windows.MessageBoxResult.Yes) return;

        SetBusy(true);
        SetStatus($"Expiring LAPS password of {c.Name}…");
        try
        {
            var expiry = await LapsService.ExpireNowAsync(c);
            var updated = c with { ExpiryUtc = expiry };
            var index = _all.IndexOf(c);
            if (index >= 0) _all[index] = updated;
            ApplyFilter();
            ResultsList.SelectedItem = updated;
            SetStatus($"LAPS password of {c.Name} expired. The client rotates it at its next LAPS cycle.");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, error: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------
    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        GetPasswordButton.IsEnabled = !busy;
        ExpireButton.IsEnabled = !busy;
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        if (error)
        {
            StatusText.Foreground = System.Windows.Media.Brushes.Red;
            StatusText.Opacity = 1;
        }
        else
        {
            StatusText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            StatusText.Opacity = 0.7;
        }
    }
}
