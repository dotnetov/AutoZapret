using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;

namespace AutoZapret.App;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\AutoZapret.App.ProxyLease";
    private TaskbarIcon? _tray;
    private MainWindow? _window;
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            MessageBox.Show(
                "AutoZapret уже запущен. Откройте его значок в системном трее.",
                "AutoZapret",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }
        _ownsInstanceMutex = true;

        _window = new MainWindow();
        _window.Closing += (_, args) =>
        {
            if (_exiting) return;
            args.Cancel = true;
            _window.Hide();
        };
        CreateTray();
        if (!e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase)) ShowWindow();
        await _window.ViewModel.InitializeAsync();
        _window.EnableChangelog();
    }

    private void CreateTray()
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "PopupSurface");
        menu.SetResourceReference(Control.ForegroundProperty, "Text");
        var open = CreateTrayMenuItem("Открыть AutoZapret");
        open.Click += (_, _) => ShowWindow();
        var toggle = CreateTrayMenuItem("Включить / выключить");
        toggle.Click += async (_, _) => { if (_window is not null) await _window.ViewModel.ToggleProtectionAsync(); };
        var updates = CreateTrayMenuItem("Проверить обновления");
        updates.Click += async (_, _) =>
        {
            if (_window is null || _exiting) return;
            ShowWindow();
            _window.ViewModel.SelectedPageIndex = 4;
            await _window.Dispatcher.InvokeAsync(() => _window.ShowChanges.BringIntoView(),
                System.Windows.Threading.DispatcherPriority.Loaded);
            await _window.ViewModel.CheckApplicationUpdateCommand.ExecuteAsync(null);
        };
        var exit = CreateTrayMenuItem("Выйти и остановить");
        exit.Click += async (_, _) => await ExitAsync();
        menu.Items.Add(open); menu.Items.Add(toggle); menu.Items.Add(updates); menu.Items.Add(new Separator()); menu.Items.Add(exit);
        _tray = new TaskbarIcon
        {
            ToolTipText = "AutoZapret",
            ContextMenu = menu,
            LeftClickCommand = new RelayCommand(ShowWindow),
            IconSource = BitmapFrame.Create(new Uri(
                "pack://application:,,,/AutoZapret;component/Assets/AutoZapret.ico",
                UriKind.Absolute))
        };
        _tray.ForceCreate();
    }

    private static MenuItem CreateTrayMenuItem(string text)
    {
        var item = new MenuItem { Header = text };
        return item;
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            if (_window is not null) await _window.ViewModel.ExitAndStopAsync();
        }
        finally
        {
            _tray?.Dispose();
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        if (_ownsInstanceMutex)
        {
            try { _instanceMutex?.ReleaseMutex(); } catch (ApplicationException) { }
            _ownsInstanceMutex = false;
        }
        _instanceMutex?.Dispose();
        _instanceMutex = null;
        base.OnExit(e);
    }
}
