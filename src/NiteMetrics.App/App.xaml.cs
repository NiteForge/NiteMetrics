using System.Runtime;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using NiteMetrics.App.Services;
using NiteMetrics.Core.Settings;
using NiteMetrics.Core.Telemetry;

namespace NiteMetrics.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private TelemetryEngine? _engine;
    private NiteMetricsSettings _settings = new();
    private MainWindow? _mainWindow;
    private OsdWindow? _osdWindow;
    private GlobalHotkeyService? _hotkeyService;
    private TaskbarIcon? _trayIcon;

    internal static UpdateCheckResult? LatestUpdateResult { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Local\\NiteMetrics_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        _settings = NiteMetricsSettings.Load();
        _engine = new TelemetryEngine(_settings);

        InitializeTrayIcon();

        _hotkeyService = new GlobalHotkeyService(ToggleOsd);
        SyncOsdFromSettings();

        bool startMinimized = _settings.StartMinimized || e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowMainWindow();
        }

        _ = Task.Run(() =>
        {
            _engine.Start();
            if (startMinimized)
                TrimMemory();
        });

        if (_settings.CheckForUpdatesOnStartup)
        {
            _ = CheckForUpdatesInBackgroundAsync();
        }
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            UpdateCheckResult result = await UpdateCheckService.CheckAsync().ConfigureAwait(false);
            LatestUpdateResult = result;

            if (result.UpdateAvailable)
            {
                if (_settings.AutoInstallUpdates && !string.IsNullOrEmpty(result.SetupDownloadUrl))
                {
                    (bool launched, _) = await UpdateCheckService.DownloadAndInstallAsync(result).ConfigureAwait(false);
                    if (launched)
                    {
                        _ = Dispatcher.BeginInvoke(ExitApplication);
                        return;
                    }
                }

                _ = Dispatcher.BeginInvoke(() =>
                {
                    _trayIcon?.ShowNotification(
                        "NiteMetrics Update Available",
                        $"Version v{result.LatestVersion} is available (current: v{result.CurrentVersion}).",
                        NotificationIcon.Info);
                });
            }
        }
        catch
        {
            // Never disrupt background telemetry on update check error.
        }
    }

    private void InitializeTrayIcon()
    {
        var openItem = new MenuItem { Header = "Open NiteMetrics" };
        openItem.Click += (_, _) => ShowMainWindow();

        var toggleOsdItem = new MenuItem { Header = "Toggle In-Game OSD" };
        toggleOsdItem.Click += (_, _) => ToggleOsd();

        var checkUpdateItem = new MenuItem { Header = "Check for Updates" };
        checkUpdateItem.Click += async (_, _) =>
        {
            UpdateCheckResult res = await UpdateCheckService.CheckAsync();
            LatestUpdateResult = res;
            if (res.UpdateAvailable)
            {
                if (MessageBox.Show(
                    $"Version v{res.LatestVersion} is available (current: v{res.CurrentVersion}).\n\nDownload and install v{res.LatestVersion} automatically now?",
                    "NiteMetrics Update Available",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information) == MessageBoxResult.Yes)
                {
                    (bool launched, string msg) = await UpdateCheckService.DownloadAndInstallAsync(res);
                    if (launched)
                        ExitApplication();
                    else
                        _trayIcon?.ShowNotification("NiteMetrics", msg, NotificationIcon.Warning);
                }
            }
            else
            {
                _trayIcon?.ShowNotification("NiteMetrics", res.Message, NotificationIcon.Info);
            }
        };

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => ExitApplication();

        var menu = new ContextMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(toggleOsdItem);
        menu.Items.Add(checkUpdateItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);

        _trayIcon = new TaskbarIcon
        {
            ToolTipText = "NiteMetrics — Hardware & ETW FPS Monitor",
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Resources/icon.ico")),
            ContextMenu = menu
        };
        _trayIcon.TrayMouseDoubleClick += (_, _) => ShowMainWindow();
        _trayIcon.ForceCreate();
    }

    public void ShowMainWindow()
    {
        if (_engine == null)
            return;

        if (_mainWindow == null)
        {
            _mainWindow = new MainWindow(_engine, _settings);
            _mainWindow.Closed += (_, _) =>
            {
                _mainWindow = null;
                TrimMemory();
            };
        }

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    internal static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: true);
    }

    public bool SyncOsdFromSettings(bool reregisterHotkey = true)
    {
        bool hotkeyOk = !reregisterHotkey || (_hotkeyService?.Register(_settings.OsdHotkey) ?? true);

        if (_settings.EnableOsd && _engine != null)
        {
            if (_osdWindow == null)
            {
                _osdWindow = new OsdWindow(_engine, _settings);
                _osdWindow.Show();
                _osdWindow.PromoteTopMost(show: true);
            }
            else
            {
                _osdWindow.ApplyAppearance(_settings);
                _osdWindow.SetOsdEnabled(true);
            }
        }
        else if (_osdWindow != null)
        {
            // Hide immediately via Win32 ShowWindow instead of tearing down & recreating the WPF HWND.
            _osdWindow.SetOsdEnabled(false);
        }

        return hotkeyOk;
    }

    public void ToggleOsd()
    {
        _settings.EnableOsd = !_settings.EnableOsd;
        SyncOsdFromSettings(reregisterHotkey: false);
        _mainWindow?.SyncOsdCheckboxFromSettings();
        _ = Task.Run(() =>
        {
            try { _settings.Save(); } catch { }
        });
    }

    public void ExitApplication()
    {
        _hotkeyService?.Dispose();
        _hotkeyService = null;

        _osdWindow?.Close();
        _osdWindow = null;

        if (_trayIcon != null)
        {
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _engine?.Dispose();
        _engine = null;

        _mainWindow?.Close();
        _mainWindow = null;

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }
}
