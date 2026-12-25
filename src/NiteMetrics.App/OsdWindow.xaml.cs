using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using NiteMetrics.Core.Settings;
using NiteMetrics.Core.Telemetry;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace NiteMetrics.App;

/// <summary>
/// Ultralight, anti-cheat-safe, zero-DWM-hitch borderless click-through In-Game OSD overlay.
/// Reuses fixed Run elements (no visual tree rebuilds, no shader DropShadowEffect) and only
/// updates Window Z-order / monitor position when the active monitor actually changes.
/// </summary>
public partial class OsdWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTopMost = 0x00000008;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint MonitorDefaultToPrimary = 1;
    private const int SwHide = 0;

    private readonly TelemetryEngine _engine;
    private NiteMetricsSettings _settings;
    private bool _isEnabled = true;
    private SolidColorBrush _accentBrush = new(Color.FromRgb(118, 224, 0));
    private SolidColorBrush _separatorBrush = new(Color.FromArgb(140, 118, 224, 0));
    private IntPtr _hwnd;
    private IntPtr _lastMonitor;
    private IntPtr _lastForegroundHwnd;
    private double _lastPositionedWidth;
    private DateTime _lastActiveFpsUtc = DateTime.MinValue;
    private string _lastRenderedKey = string.Empty;

    // Pre-allocated inline runs — updated in-place with zero visual tree churn.
    private readonly Run _fpsLabel = new("FPS ");
    private readonly Run _fpsVal = new("—") { FontWeight = FontWeights.Bold };
    private readonly Run _sep1 = new("  |  ");
    private readonly Run _gpuLabel = new("GPU ");
    private readonly Run _gpuVal = new("—") { FontWeight = FontWeights.Bold };
    private readonly Run _sep2 = new("  |  ");
    private readonly Run _cpuLabel = new("CPU ");
    private readonly Run _cpuVal = new("—") { FontWeight = FontWeights.Bold };
    private readonly Run _sep3 = new("  |  ");
    private readonly Run _ramLabel = new("RAM ");
    private readonly Run _ramVal = new("—") { FontWeight = FontWeights.Bold };
    private readonly Run _sep4 = new("  |  ");
    private readonly Run _latLabel = new("LAT ");
    private readonly Run _latVal = new("—") { FontWeight = FontWeights.Bold };
    private readonly Run _sep5 = new("  |  ");

    public OsdWindow(TelemetryEngine engine, NiteMetricsSettings settings)
    {
        InitializeComponent();
        _engine = engine;
        _settings = settings;

        ApplyAppearance(_settings);
        Loaded += (_, _) =>
        {
            Reposition(force: true);
            PromoteTopMost(show: true);
        };

        _engine.SnapshotUpdated += OnSnapshotUpdated;
        if (_engine.Latest is { } latest)
            RenderMetrics(latest);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(_hwnd, GwlExStyle);
        _ = SetWindowLong(_hwnd, GwlExStyle, exStyle | WsExTopMost | WsExTransparent | WsExToolWindow | WsExNoActivate);
        Reposition(force: true);
        PromoteTopMost();
    }

    protected override void OnClosed(EventArgs e)
    {
        _engine.SnapshotUpdated -= OnSnapshotUpdated;
        base.OnClosed(e);
    }

    public void SetOsdEnabled(bool enabled)
    {
        if (_isEnabled == enabled)
            return;

        _isEnabled = enabled;
        if (!enabled)
        {
            _engine.SnapshotUpdated -= OnSnapshotUpdated;
            if (_hwnd != IntPtr.Zero)
                ShowWindow(_hwnd, SwHide);
            Visibility = Visibility.Hidden;
        }
        else
        {
            _engine.SnapshotUpdated -= OnSnapshotUpdated;
            _engine.SnapshotUpdated += OnSnapshotUpdated;
            if (_engine.Latest is { } latest)
                RenderMetrics(latest);
            else
            {
                Visibility = Visibility.Visible;
                PromoteTopMost(show: true);
            }
        }
    }

    public void PromoteTopMost(bool show = false)
    {
        if (_hwnd == IntPtr.Zero)
            return;

        uint flags = SwpNoMove | SwpNoSize | SwpNoActivate;
        if (show)
            flags |= SwpShowWindow;

        SetWindowPos(_hwnd, HwndTopMost, 0, 0, 0, 0, flags);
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

        OsdText.FontSize = Math.Clamp(settings.OsdFontSize, 10, 32);
        OsdText.Foreground = _accentBrush;

        byte bgAlpha = (byte)Math.Clamp(Math.Round(settings.OsdBackgroundOpacity * 255.0), 0, 255);
        if (bgAlpha == 0)
        {
            OsdContainer.Background = System.Windows.Media.Brushes.Transparent;
        }
        else
        {
            var bgBrush = new SolidColorBrush(Color.FromArgb(bgAlpha, 12, 14, 20));
            bgBrush.Freeze();
            OsdContainer.Background = bgBrush;
        }

        RebuildInlines();
        _lastRenderedKey = string.Empty;

        if (_engine.Latest is { } latest)
            RenderMetrics(latest);

        Reposition(force: true);
        PromoteTopMost();
    }

    private void RebuildInlines()
    {
        OsdText.Inlines.Clear();
        bool hasAny = false;

        void AppendPair(Run sep, Run label, Run val)
        {
            if (hasAny)
            {
                sep.Foreground = _separatorBrush;
                OsdText.Inlines.Add(sep);
            }
            OsdText.Inlines.Add(label);
            OsdText.Inlines.Add(val);
            hasAny = true;
        }

        if (_settings.OsdShowFps) AppendPair(_sep1, _fpsLabel, _fpsVal);
        if (_settings.OsdShowGpu) AppendPair(_sep2, _gpuLabel, _gpuVal);
        if (_settings.OsdShowCpu) AppendPair(_sep3, _cpuLabel, _cpuVal);
        if (_settings.OsdShowRam) AppendPair(_sep4, _ramLabel, _ramVal);
        if (_settings.OsdShowFrametime) AppendPair(_sep5, _latLabel, _latVal);
    }

    private void OnSnapshotUpdated(LiveTelemetryView view)
    {
        if (!_isEnabled)
            return;

        Dispatcher.BeginInvoke(() => RenderMetrics(view));
    }

    private void RenderMetrics(LiveTelemetryView view)
    {
        if (!_isEnabled)
            return;

        var hw = view.Hardware;
        var fps = view.Fps;

        bool hasActiveFps = fps.Fps.HasValue && fps.Fps.Value > 0;
        if (hasActiveFps)
            _lastActiveFpsUtc = DateTime.UtcNow;

        // 3-second grace period prevents OSD flicker during loading screens or brief alt-tab transitions.
        if (_settings.OsdOnlyWhenGameActive && !hasActiveFps && (DateTime.UtcNow - _lastActiveFpsUtc).TotalSeconds > 3.0)
        {
            if (Visibility == Visibility.Visible)
            {
                if (_hwnd != IntPtr.Zero)
                    ShowWindow(_hwnd, SwHide);
                Visibility = Visibility.Hidden;
            }
            return;
        }

        bool becameVisible = Visibility != Visibility.Visible;
        if (becameVisible)
            Visibility = Visibility.Visible;

        string fpsText = fps.Fps.HasValue ? $"{Math.Round(fps.Fps.Value):0}" : "—";
        if (_settings.OsdShowFpsLows && fps.Fps1PercentLow.HasValue)
            fpsText += $"  1% {Math.Round(fps.Fps1PercentLow.Value):0}";

        string gpuText = hw.GpuUsage.HasValue ? $"{Math.Round(hw.GpuUsage.Value):0} %" : "—";
        if (hw.GpuTemperature.HasValue) gpuText += $" {Math.Round(hw.GpuTemperature.Value):0} °C";
        if (_settings.OsdShowPower && hw.GpuPower.HasValue) gpuText += $" {Math.Round(hw.GpuPower.Value):0} W";

        string cpuText = hw.CpuUsage.HasValue ? $"{Math.Round(hw.CpuUsage.Value):0} %" : "—";
        if (hw.CpuTemperature.HasValue) cpuText += $" {Math.Round(hw.CpuTemperature.Value):0} °C";
        if (_settings.OsdShowPower && hw.CpuPower.HasValue) cpuText += $" {Math.Round(hw.CpuPower.Value):0} W";

        string ramText = hw.RamUsage.HasValue ? $"{Math.Round(hw.RamUsage.Value):0} %" : "—";
        if (hw.RamUsedGb.HasValue) ramText += $" ({hw.RamUsedGb.Value:0.0} GB)";

        string latText = fps.FrameTimeMs.HasValue ? $"{fps.FrameTimeMs.Value:0.0} ms" : "—";

        string key = $"{fpsText}|{gpuText}|{cpuText}|{ramText}|{latText}";
        if (!string.Equals(key, _lastRenderedKey, StringComparison.Ordinal))
        {
            _lastRenderedKey = key;
            _fpsVal.Text = fpsText;
            _gpuVal.Text = gpuText;
            _cpuVal.Text = cpuText;
            _ramVal.Text = ramText;
            _latVal.Text = latText;
        }

        // Keep the OSD anchored on its current monitor (never chase foreground windows across monitors!).
        // Only reposition on initial show or major width changes, and gently re-promote Z-order when focus changes.
        IntPtr fg = GetForegroundWindow();
        bool widthShiftedSignificantly = ActualWidth > 0 && Math.Abs(ActualWidth - _lastPositionedWidth) > 48;
        if (becameVisible || widthShiftedSignificantly)
        {
            _lastForegroundHwnd = fg;
            Reposition(force: true);
            PromoteTopMost(show: becameVisible);
        }
        else if (fg != IntPtr.Zero && fg != _hwnd && fg != _lastForegroundHwnd)
        {
            _lastForegroundHwnd = fg;
            PromoteTopMost(show: false);
        }
    }

    private void Reposition(bool force)
    {
        if (!force && ActualWidth <= 0)
            return;

        const double margin = 16;
        Rect bounds = GetActiveMonitorDipBounds();
        double w = ActualWidth > 0 ? ActualWidth : 420;
        double h = ActualHeight > 0 ? ActualHeight : 32;
        _lastPositionedWidth = w;

        switch (_settings.OsdPosition)
        {
            case "TopCenter":
                Left = bounds.Left + (bounds.Width - w) / 2.0;
                Top = bounds.Top + margin;
                break;
            case "TopRight":
                Left = bounds.Right - w - margin;
                Top = bounds.Top + margin;
                break;
            case "BottomLeft":
                Left = bounds.Left + margin;
                Top = bounds.Bottom - h - margin - 48;
                break;
            case "BottomCenter":
                Left = bounds.Left + (bounds.Width - w) / 2.0;
                Top = bounds.Bottom - h - margin - 48;
                break;
            case "BottomRight":
                Left = bounds.Right - w - margin;
                Top = bounds.Bottom - h - margin - 48;
                break;
            default:
                Left = bounds.Left + margin;
                Top = bounds.Top + margin;
                break;
        }
    }

    private Rect GetActiveMonitorDipBounds()
    {
        try
        {
            // Lock onto the primary monitor once and never jump across monitors when clicking secondary screens.
            if (_lastMonitor == IntPtr.Zero)
            {
                _lastMonitor = MonitorFromWindow(IntPtr.Zero, MonitorDefaultToPrimary);
            }

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (_lastMonitor != IntPtr.Zero && GetMonitorInfoW(_lastMonitor, ref mi))
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                return new Rect(
                    mi.rcMonitor.Left / scaleX,
                    mi.rcMonitor.Top / scaleY,
                    (mi.rcMonitor.Right - mi.rcMonitor.Left) / scaleX,
                    (mi.rcMonitor.Bottom - mi.rcMonitor.Top) / scaleY);
            }
        }
        catch
        {
            // Fallback to primary screen.
        }

        return new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static partial int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
