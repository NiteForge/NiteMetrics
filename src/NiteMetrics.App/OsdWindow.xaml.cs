using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using NiteMetrics.Core.Settings;
using NiteMetrics.Core.Telemetry;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace NiteMetrics.App;

/// <summary>
/// Ultralight, anti-cheat-safe borderless click-through In-Game OSD overlay.
/// Uses Win32 WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE with zero DLL injection.
/// </summary>
public partial class OsdWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;

    private readonly TelemetryEngine _engine;
    private NiteMetricsSettings _settings;
    private SolidColorBrush _accentBrush = new(Color.FromRgb(118, 224, 0));
    private SolidColorBrush _separatorBrush = new(Color.FromArgb(140, 118, 224, 0));
    private IntPtr _hwnd;

    public OsdWindow(TelemetryEngine engine, NiteMetricsSettings settings)
    {
        InitializeComponent();
        _engine = engine;
        _settings = settings;

        ApplyAppearance(_settings);
        SizeChanged += (_, _) => Reposition();

        _engine.SnapshotUpdated += OnSnapshotUpdated;
        if (_engine.Latest is { } latest)
            RenderMetrics(latest);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(_hwnd, GwlExStyle);
        _ = SetWindowLong(_hwnd, GwlExStyle, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate);
        Reposition();
    }

    protected override void OnClosed(EventArgs e)
    {
        _engine.SnapshotUpdated -= OnSnapshotUpdated;
        base.OnClosed(e);
    }

    public void ApplyAppearance(NiteMetricsSettings settings)
    {
        _settings = settings;

        Color accent;
        try
        {
            accent = (Color)ColorConverter.ConvertFromString(settings.OsdColor);
        }
        catch
        {
            accent = Color.FromRgb(118, 224, 0);
        }

        _accentBrush = new SolidColorBrush(accent);
        _accentBrush.Freeze();

        _separatorBrush = new SolidColorBrush(Color.FromArgb(130, accent.R, accent.G, accent.B));
        _separatorBrush.Freeze();

        byte bgAlpha = (byte)Math.Clamp(Math.Round(settings.OsdBackgroundOpacity * 255.0), 0, 255);
        OsdContainer.Background = bgAlpha == 0
            ? System.Windows.Media.Brushes.Transparent
            : new SolidColorBrush(Color.FromArgb(bgAlpha, 12, 14, 20));

        if (_engine.Latest is { } latest)
            RenderMetrics(latest);

        Reposition();
    }

    private void OnSnapshotUpdated(LiveTelemetryView view)
    {
        Dispatcher.BeginInvoke(() => RenderMetrics(view));
    }

    private void RenderMetrics(LiveTelemetryView view)
    {
        var hw = view.Hardware;
        var fps = view.Fps;

        if (_settings.OsdOnlyWhenGameActive && (!fps.Fps.HasValue || fps.Fps.Value <= 0))
        {
            if (Visibility == Visibility.Visible)
                Visibility = Visibility.Hidden;
            return;
        }

        if (Visibility != Visibility.Visible)
            Visibility = Visibility.Visible;

        double fontSize = Math.Clamp(_settings.OsdFontSize, 10, 32);
        MetricsPanel.Children.Clear();

        bool hasAny = false;

        if (_settings.OsdShowFps)
        {
            string val = fps.Fps.HasValue ? $"{Math.Round(fps.Fps.Value):0}" : "—";
            if (_settings.OsdShowFpsLows && fps.Fps1PercentLow.HasValue)
                val += $"  1% {Math.Round(fps.Fps1PercentLow.Value):0}";

            AddSegment("FPS", val, fontSize, ref hasAny);
        }

        if (_settings.OsdShowGpu)
        {
            string u = hw.GpuUsage.HasValue ? $"{Math.Round(hw.GpuUsage.Value):0} %" : "—";
            string t = hw.GpuTemperature.HasValue ? $" {Math.Round(hw.GpuTemperature.Value):0} °C" : string.Empty;
            string p = _settings.OsdShowPower && hw.GpuPower.HasValue ? $" {Math.Round(hw.GpuPower.Value):0} W" : string.Empty;
            AddSegment("GPU", $"{u}{t}{p}", fontSize, ref hasAny);
        }

        if (_settings.OsdShowCpu)
        {
            string u = hw.CpuUsage.HasValue ? $"{Math.Round(hw.CpuUsage.Value):0} %" : "—";
            string t = hw.CpuTemperature.HasValue ? $" {Math.Round(hw.CpuTemperature.Value):0} °C" : string.Empty;
            string p = _settings.OsdShowPower && hw.CpuPower.HasValue ? $" {Math.Round(hw.CpuPower.Value):0} W" : string.Empty;
            AddSegment("CPU", $"{u}{t}{p}", fontSize, ref hasAny);
        }

        if (_settings.OsdShowRam)
        {
            string r = hw.RamUsage.HasValue ? $"{Math.Round(hw.RamUsage.Value):0} %" : "—";
            if (hw.RamUsedGb.HasValue)
                r += $" ({hw.RamUsedGb.Value:0.0} GB)";
            AddSegment("RAM", r, fontSize, ref hasAny);
        }

        if (_settings.OsdShowFrametime)
        {
            string ft = fps.FrameTimeMs.HasValue ? $"{fps.FrameTimeMs.Value:0.0} ms" : "—";
            AddSegment("LAT", ft, fontSize, ref hasAny);
        }

        if (_hwnd != IntPtr.Zero)
        {
            SetWindowPos(_hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
    }

    private void AddSegment(string label, string value, double fontSize, ref bool hasAny)
    {
        if (hasAny)
        {
            MetricsPanel.Children.Add(new TextBlock
            {
                Text = "|",
                Foreground = _separatorBrush,
                FontSize = fontSize,
                FontWeight = FontWeights.Light,
                Margin = new Thickness(10, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        MetricsPanel.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = _accentBrush,
            FontSize = fontSize,
            FontWeight = FontWeights.Normal,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });

        MetricsPanel.Children.Add(new TextBlock
        {
            Text = value,
            Foreground = _accentBrush,
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        });

        hasAny = true;
    }

    private void Reposition()
    {
        const double margin = 16;
        double screenW = SystemParameters.PrimaryScreenWidth;
        double screenH = SystemParameters.PrimaryScreenHeight;
        double w = ActualWidth > 0 ? ActualWidth : 420;
        double h = ActualHeight > 0 ? ActualHeight : 32;

        switch (_settings.OsdPosition)
        {
            case "TopCenter":
                Left = (screenW - w) / 2.0;
                Top = margin;
                break;
            case "TopRight":
                Left = screenW - w - margin;
                Top = margin;
                break;
            case "BottomLeft":
                Left = margin;
                Top = screenH - h - margin - 48;
                break;
            case "BottomCenter":
                Left = (screenW - w) / 2.0;
                Top = screenH - h - margin - 48;
                break;
            case "BottomRight":
                Left = screenW - w - margin;
                Top = screenH - h - margin - 48;
                break;
            default: // TopLeft
                Left = margin;
                Top = margin;
                break;
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static partial int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
