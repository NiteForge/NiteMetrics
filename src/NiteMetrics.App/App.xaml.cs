using System.Drawing;
using System.Windows;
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
    private Forms.NotifyIcon? _trayIcon;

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
        _engine.Start();

        _mainWindow = new MainWindow(_engine, _settings);
        InitializeTrayIcon();

        bool startMinimized = _settings.StartMinimized || e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowMainWindow();
        }
    }

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NiteMetrics", null, (_, _) => ShowMainWindow());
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
        return Icon.FromHandle(hIcon);
    }

    public void ShowMainWindow()
    {
        if (_mainWindow == null)
            return;

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public void ExitApplication()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _engine?.Dispose();
        _engine = null;

        _mainWindow?.ForceClose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }
}
