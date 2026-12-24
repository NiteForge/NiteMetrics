using System.Diagnostics;
using System.Drawing;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using NiteMetrics.App.Services;
using NiteMetrics.Core.Settings;
using NiteMetrics.Core.Telemetry;
using Forms = System.Windows.Forms;

namespace NiteMetrics.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private TelemetryEngine? _engine;
    private NiteMetricsSettings _settings = new();
    private MainWindow? _mainWindow;
    private OsdWindow? _osdWindow;
    private GlobalHotkeyService? _hotkeyService;
    private Forms.NotifyIcon? _trayIcon;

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

        // Initialize Tray, Hotkey, OSD, and MainWindow immediately (<200ms) while
        // hardware & ETW initialization runs asynchronously in the background.
        InitializeTrayIcon();

        _hotkeyService = new GlobalHotkeyService(() => Dispatcher.BeginInvoke(ToggleOsd));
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
                    _trayIcon?.ShowBalloonTip(
                        5000,
                        "NiteMetrics Update Available",
                        $"Version v{result.LatestVersion} is available (current: v{result.CurrentVersion}).",
                        Forms.ToolTipIcon.Info);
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
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NiteMetrics", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Toggle In-Game OSD", null, (_, _) => ToggleOsd());
        menu.Items.Add("Check for Updates", null, async (_, _) =>
        {
            UpdateCheckResult res = await UpdateCheckService.CheckAsync();
            LatestUpdateResult = res;
            if (res.UpdateAvailable)
            {
                if (System.Windows.MessageBox.Show(
                    $"Version v{res.LatestVersion} is available (current: v{res.CurrentVersion}).\n\nDownload and install v{res.LatestVersion} automatically now?",
                    "NiteMetrics Update Available",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information) == MessageBoxResult.Yes)
                {
                    (bool launched, string msg) = await UpdateCheckService.DownloadAndInstallAsync(res);
                    if (launched)
                        ExitApplication();
                    else
                        _trayIcon?.ShowBalloonTip(3000, "NiteMetrics", msg, Forms.ToolTipIcon.Warning);
                }
            }
            else
            {
                _trayIcon?.ShowBalloonTip(3000, "NiteMetrics", res.Message, Forms.ToolTipIcon.Info);
            }
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "NiteMetrics — Hardware & ETW FPS Monitor",
            Icon = CreateTrayIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };

        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(16, 18, 24));
        using var pen = new Pen(Color.FromArgb(224, 180, 76), 2.5f);
        g.DrawEllipse(pen, 3, 3, 25, 25);
        using var pulsePen = new Pen(Color.FromArgb(52, 211, 153), 2.2f);
        g.DrawLines(pulsePen, [
            new PointF(7, 17),
            new PointF(11, 17),
            new PointF(14, 10),
            new PointF(18, 22),
            new PointF(21, 15),
            new PointF(25, 15)
        ]);
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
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

    /// <summary>
    /// Releases WPF visual tree & compacts the managed heap when sitting idle in the system tray.
    /// </summary>
    internal static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        try
        {
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch
        {
            // Best-effort OS working set trim.
        }
    }

    public bool SyncOsdFromSettings()
    {
        bool hotkeyOk = _hotkeyService?.Register(_settings.OsdHotkey) ?? true;

        if (_settings.EnableOsd && _engine != null)
        {
            if (_osdWindow == null)
            {
                _osdWindow = new OsdWindow(_engine, _settings);
                _osdWindow.Show();
                _osdWindow.PromoteTopMost();
            }
            else
            {
                _osdWindow.ApplyAppearance(_settings);
                _osdWindow.PromoteTopMost();
            }
        }
        else if (_osdWindow != null)
        {
            _osdWindow.Close();
            _osdWindow = null;
        }

        return hotkeyOk;
    }

    public void ToggleOsd()
    {
        _settings.EnableOsd = !_settings.EnableOsd;
        _settings.Save();
        SyncOsdFromSettings();
    }

    public void ExitApplication()
    {
        _hotkeyService?.Dispose();
        _hotkeyService = null;

        _osdWindow?.Close();
        _osdWindow = null;

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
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

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);

    [LibraryImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyWorkingSet(IntPtr hProcess);
}
