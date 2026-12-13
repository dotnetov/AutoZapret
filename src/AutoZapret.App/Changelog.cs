using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace AutoZapret.App;

public partial class MainWindow
{
    private const string SeenVersion = "ChangelogVersion";
    private bool changesPending;
    private IInputElement? previousFocus;

    internal void EnableChangelog()
    {
        var current = MainViewModel.InstalledVersion;
        if (Version.TryParse(Registry.GetValue(Preferences, SeenVersion, null) as string, out var seen))
            changesPending = seen < current;
        else
        {
            var previous = Registry.GetValue(@"HKEY_LOCAL_MACHINE\Software\Xinoki\AutoZapret", "PreviousProducts", null);
            changesPending = previous is string { Length: > 0 };
            Registry.SetValue(Preferences, SeenVersion, changesPending ? "0.0.0" : current.ToString());
        }
        Activated += (_, _) => TryShowChangelog();
        TryShowChangelog();
    }

    private void TryShowChangelog()
    {
        if (changesPending && IsActive && WindowState != WindowState.Minimized)
            _ = LoadChangelogAsync(false);
    }

    private async void OpenChangelog(object sender, RoutedEventArgs e) => await LoadChangelogAsync(true);

    private async Task LoadChangelogAsync(bool manual)
    {
        if (!ShowChanges.IsEnabled) return;
        ShowChanges.IsEnabled = false;
        try
        {
            var items = await ViewModel.GetChangelogAsync();
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            if (items.Length == 0)
            {
                if (manual) Notify("Для этой версии нет списка изменений.", false);
                return;
            }
            ChangesVersion.Text = $"v{MainViewModel.InstalledVersion}";
            ChangesList.ItemsSource = items.Select((text, index) => new { Number = $"{index + 1:00}", Description = text }).ToArray();
            previousFocus = Keyboard.FocusedElement;
            Workspace.IsHitTestVisible = false;
            ChangesOverlay.Visibility = Visibility.Visible;
            ChangesScroll.ScrollToHome();
            CloseChanges.Focus();
            changesPending = false;
            Registry.SetValue(Preferences, SeenVersion, MainViewModel.InstalledVersion.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException
            or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            if (manual) Notify("Не удалось загрузить изменения с GitHub.", false);
        }
        finally
        {
            ShowChanges.IsEnabled = true;
        }
    }

    private void CloseChangelog(object sender, RoutedEventArgs e)
    {
        ChangesOverlay.Visibility = Visibility.Collapsed;
        Workspace.IsHitTestVisible = true;
        Keyboard.Focus(previousFocus);
        previousFocus = null;
    }

    private void GuardWorkspaceFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ChangesOverlay?.Visibility == Visibility.Visible) e.Handled = true;
    }

    private void ChangelogKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseChangelog(sender, e);
    }
}
