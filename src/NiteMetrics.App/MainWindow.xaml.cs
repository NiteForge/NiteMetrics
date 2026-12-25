using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LibreHardwareMonitor.Hardware;
using NiteMetrics.App.Services;
using NiteMetrics.Core.Settings;
using NiteMetrics.Core.Telemetry;
using Color = System.Windows.Media.Color;

namespace NiteMetrics.App;

public partial class MainWindow : Window
{
    private sealed record SensorChoice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly TelemetryEngine _engine;
    private readonly NiteMetricsSettings _settings;
    private bool _isLoadingUi = true;
    private bool _isDriverActive;
    private bool _isInstallingPawnIo;
    private UpdateCheckResult? _latestUpdate;

    public MainWindow(TelemetryEngine engine, NiteMetricsSettings settings)
    {
        InitializeComponent();
        _engine = engine;
        _settings = settings;

        LoadSettingsToUi();
        PopulateSensorCombos();
        _isLoadingUi = false;

        _engine.SnapshotUpdated += OnSnapshotUpdated;
        _engine.HardwareInitialized += OnHardwareInitialized;
        if (_engine.Latest is { } latest)
            UpdateUi(latest);

        if (App.LatestUpdateResult is { UpdateAvailable: true } pendingUpdate)
            ApplyUpdateBadge(pendingUpdate);

        // Sync actual Task Scheduler state off the UI thread to avoid COM startup delay.
        _ = Task.Run(() =>
        {
            bool taskEnabled = StartupTaskService.IsEnabled();
            if (taskEnabled != _settings.AutoStartWithWindows)
                Dispatcher.BeginInvoke(() => AutoStartCheck.IsChecked = taskEnabled);
        });
    }

    internal void SyncOsdCheckboxFromSettings()
    {
        _isLoadingUi = true;
        EnableOsdCheck.IsChecked = _settings.EnableOsd;
        _isLoadingUi = false;
    }

    private void OnHardwareInitialized()
    {
        Dispatcher.BeginInvoke(PopulateSensorCombos);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Actually close & release the WPF visual tree to free UI RAM while staying alive in the system tray.
        _engine.SnapshotUpdated -= OnSnapshotUpdated;
        _engine.HardwareInitialized -= OnHardwareInitialized;
        base.OnClosing(e);
    }

    private void LoadSettingsToUi()
    {
        SelectPollingInterval(_settings.PollingIntervalMs);
        StartMinimizedCheck.IsChecked = _settings.StartMinimized;
        AutoStartCheck.IsChecked = _settings.AutoStartWithWindows;
        CheckUpdatesCheck.IsChecked = _settings.CheckForUpdatesOnStartup;
        AutoInstallUpdatesCheck.IsChecked = _settings.AutoInstallUpdates;
        EnableEtwFpsCheck.IsChecked = _settings.EnableEtwFps;
        EnableCpuCheck.IsChecked = _settings.EnableCpu;
        EnableGpuCheck.IsChecked = _settings.EnableGpu;
        EnableMemoryCheck.IsChecked = _settings.EnableMemory;
        EnableMotherboardCheck.IsChecked = _settings.EnableMotherboard;
        LowLatencyModeCheck.IsChecked = _settings.LowLatencyGamingMode;
        GpuPowerPollingCheck.IsChecked = _settings.EnableGpuPowerPolling;

        EnableOsdCheck.IsChecked = _settings.EnableOsd;
        SelectComboByTag(OsdPositionCombo, _settings.OsdPosition, 0);
        SelectComboByTag(OsdColorCombo, _settings.OsdColor, 0);
        SelectComboByTag(OsdFontSizeCombo, _settings.OsdFontSize.ToString(), 2);
        SelectComboByTag(OsdOpacityCombo, _settings.OsdBackgroundOpacity.ToString(System.Globalization.CultureInfo.InvariantCulture), 0);
        SelectComboByTag(OsdHotkeyCombo, _settings.OsdHotkey, 0);
        OsdShowFpsCheck.IsChecked = _settings.OsdShowFps;
        OsdShowLowsCheck.IsChecked = _settings.OsdShowFpsLows;
        OsdShowGpuCheck.IsChecked = _settings.OsdShowGpu;
        OsdShowCpuCheck.IsChecked = _settings.OsdShowCpu;
        OsdShowRamCheck.IsChecked = _settings.OsdShowRam;
        OsdShowFrametimeCheck.IsChecked = _settings.OsdShowFrametime;
        OsdShowPowerCheck.IsChecked = _settings.OsdShowPower;
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string? tag, int fallbackIndex)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }

        combo.SelectedIndex = fallbackIndex;
    }

    private void SelectPollingInterval(int ms)
    {
        foreach (ComboBoxItem item in PollingIntervalCombo.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out int tagMs) && tagMs == ms)
            {
                PollingIntervalCombo.SelectedItem = item;
                return;
            }
        }

        PollingIntervalCombo.SelectedIndex = 2; // 1000 ms default
    }

    private void PopulateSensorCombos()
    {
        IReadOnlyList<SensorOption> all = _engine.GetAvailableSensors();

        BindCombo(CpuUsageSensorCombo, all, SensorType.Load, _settings.CpuUsageSensorId);
        BindCombo(CpuTempSensorCombo, all, SensorType.Temperature, _settings.CpuTempSensorId);
        BindCombo(CpuPowerSensorCombo, all, SensorType.Power, _settings.CpuPowerSensorId);
        BindCombo(GpuUsageSensorCombo, all, SensorType.Load, _settings.GpuUsageSensorId);
        BindCombo(GpuTempSensorCombo, all, SensorType.Temperature, _settings.GpuTempSensorId);
        BindCombo(GpuPowerSensorCombo, all, SensorType.Power, _settings.GpuPowerSensorId);
        BindCombo(RamUsageSensorCombo, all, SensorType.Load, _settings.RamUsageSensorId);
    }

    private static void BindCombo(System.Windows.Controls.ComboBox combo, IReadOnlyList<SensorOption> all, SensorType type, string? selectedId)
    {
        var items = new List<SensorChoice> { new(string.Empty, "Automatic") };
        foreach (SensorOption s in all.Where(x => x.SensorType == type))
            items.Add(new SensorChoice(s.Identifier, s.DisplayName));

        combo.ItemsSource = items;
        SensorChoice? match = items.FirstOrDefault(x => string.Equals(x.Id, selectedId ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        combo.SelectedItem = match ?? items[0];
    }

    private void OnSnapshotUpdated(LiveTelemetryView view)
    {
        if (!IsVisible)
            return;

        Dispatcher.BeginInvoke(() => UpdateUi(view));
    }

    private void UpdateUi(LiveTelemetryView view)
    {
        var hw = view.Hardware;
        var fps = view.Fps;

        // Status badges
        _isDriverActive = hw.IsDriverActive;
        SetBadge(EtwBadge, EtwStatusText, fps.IsEtwActive, fps.IsEtwActive ? "ETW FPS: Active" : "ETW FPS: Inactive");
        if (!_isInstallingPawnIo)
        {
            SetBadge(
                DriverBadge,
                DriverStatusText,
                hw.IsDriverActive,
                hw.IsDriverActive ? "PawnIO: Active" : "PawnIO: Not Installed (Install)");
            DriverBadge.Cursor = hw.IsDriverActive ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand;
            DriverBadge.ToolTip = hw.IsDriverActive
                ? "PawnIO kernel driver is active."
                : "Click to download and install the official signed PawnIO driver.";
        }

        // FPS
        FpsValueText.Text = fps.Fps.HasValue ? $"{Math.Round(fps.Fps.Value):0} FPS" : "—";
        string low1 = fps.Fps1PercentLow.HasValue ? $"{Math.Round(fps.Fps1PercentLow.Value):0}" : "—";
        string low01 = fps.Fps0Point1PercentLow.HasValue ? $"{Math.Round(fps.Fps0Point1PercentLow.Value):0}" : "—";
        FpsLowsText.Text = $"1% Low: {low1} | 0.1%: {low01}";
        TrackedProcessText.Text = string.IsNullOrEmpty(fps.TrackedProcessName)
            ? "Process: Waiting for game..."
            : $"Process: {fps.TrackedProcessName} (PID {fps.TrackedProcessId})";

        // GPU
        GpuUsageText.Text = hw.GpuUsage.HasValue ? $"{Math.Round(hw.GpuUsage.Value):0} %" : "—";
        string gTemp = hw.GpuTemperature.HasValue ? $"{Math.Round(hw.GpuTemperature.Value):0} °C" : "—";
        string gPwr = hw.GpuPower.HasValue ? $"{Math.Round(hw.GpuPower.Value):0} W" : "—";
        GpuTempPowerText.Text = $"Temp: {gTemp} | Power: {gPwr}";
        GpuNameText.Text = string.IsNullOrEmpty(hw.GpuName) ? "No GPU detected" : hw.GpuName;

        // CPU
        CpuUsageText.Text = hw.CpuUsage.HasValue ? $"{Math.Round(hw.CpuUsage.Value):0} %" : "—";
        string cTemp = hw.CpuTemperature.HasValue ? $"{Math.Round(hw.CpuTemperature.Value):0} °C" : "—";
        string cPwr = hw.CpuPower.HasValue ? $"{Math.Round(hw.CpuPower.Value):0} W" : "—";
        CpuTempPowerText.Text = $"Temp: {cTemp} | Power: {cPwr}";
        CpuNameText.Text = string.IsNullOrEmpty(hw.CpuName) ? "No CPU detected" : hw.CpuName;

        // RAM
        RamUsageText.Text = hw.RamUsage.HasValue ? $"{Math.Round(hw.RamUsage.Value):0} %" : "—";
        RamDetailText.Text = (hw.RamUsedGb.HasValue && hw.RamTotalGb.HasValue)
            ? $"Used: {hw.RamUsedGb.Value:0.0} / {hw.RamTotalGb.Value:0.0} GB"
            : "Used: —";
    }

    private static readonly SolidColorBrush BadgeActiveBg = CreateFrozenBrush(20, 51, 42);
    private static readonly SolidColorBrush BadgeActiveFg = CreateFrozenBrush(52, 211, 153);
    private static readonly SolidColorBrush BadgeInactiveBg = CreateFrozenBrush(56, 30, 34);
    private static readonly SolidColorBrush BadgeInactiveFg = CreateFrozenBrush(248, 113, 113);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static void SetBadge(Border badge, TextBlock text, bool active, string label)
    {
        text.Text = label;
        badge.Background = active ? BadgeActiveBg : BadgeInactiveBg;
        text.Foreground = active ? BadgeActiveFg : BadgeInactiveFg;
    }

    private async void DriverBadge_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_isDriverActive || _isInstallingPawnIo)
            return;

        MessageBoxResult confirm = System.Windows.MessageBox.Show(
            this,
            "PawnIO is required for full CPU temperature, power, and motherboard sensor access.\n\nDownload and install the official signed PawnIO driver now?",
            "Install PawnIO Driver",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        _isInstallingPawnIo = true;
        DriverBadge.Cursor = System.Windows.Input.Cursors.Wait;
        DriverBadge.Background = new SolidColorBrush(Color.FromRgb(51, 45, 20));
        DriverStatusText.Foreground = new SolidColorBrush(Color.FromRgb(224, 180, 76));
        DriverStatusText.Text = "PawnIO: Installing...";
        FooterStatusText.Text = "Downloading and installing official PawnIO driver...";

        try
        {
            (bool success, string message) = await PawnIoInstallerService.InstallAsync();
            FooterStatusText.Text = message;

            if (success)
            {
                await Task.Run(() => _engine.ReinitializeHardware());
                PopulateSensorCombos();
            }
            else
            {
                System.Windows.MessageBox.Show(this, message, "PawnIO Installation", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            _isInstallingPawnIo = false;
        }
    }

    private void RefreshSensorsButton_Click(object sender, RoutedEventArgs e)
    {
        PopulateSensorCombos();
        FooterStatusText.Text = "Sensor list refreshed.";
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e) => Close();

    private void ApplyUpdateBadge(UpdateCheckResult result)
    {
        if (result.UpdateAvailable)
        {
            _latestUpdate = result;
            UpdateBadgeText.Text = $"Update v{result.LatestVersion}";
            UpdateBadge.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateBadge.Visibility = Visibility.Collapsed;
        }
    }

    private async void UpdateBadge_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_latestUpdate is { UpdateAvailable: true } update)
            await PromptAndInstallUpdateAsync(update);
    }

    private async Task PromptAndInstallUpdateAsync(UpdateCheckResult result)
    {
        MessageBoxResult answer = System.Windows.MessageBox.Show(
            this,
            $"A new version of NiteMetrics is available!\n\nCurrent: v{result.CurrentVersion}\nLatest: v{result.LatestVersion}\n\nDownload and install v{result.LatestVersion} automatically now?",
            "NiteMetrics Update Available",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (answer != MessageBoxResult.Yes)
            return;

        CheckUpdatesButton.IsEnabled = false;
        try
        {
            (bool launched, string msg) = await UpdateCheckService.DownloadAndInstallAsync(
                result,
                status => Dispatcher.BeginInvoke(() => FooterStatusText.Text = status));

            FooterStatusText.Text = msg;
            if (launched && System.Windows.Application.Current is App app)
                app.ExitApplication();
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        FooterStatusText.Text = "Checking GitHub Releases for updates...";

        try
        {
            UpdateCheckResult result = await UpdateCheckService.CheckAsync();
            App.LatestUpdateResult = result;
            ApplyUpdateBadge(result);
            FooterStatusText.Text = result.Message;

            if (result.UpdateAvailable)
                await PromptAndInstallUpdateAsync(result);
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private void SettingControlChanged(object sender, RoutedEventArgs e)
    {
        if (!_isLoadingUi)
            SaveAndApplyInternal();
    }

    private void SaveAndApply_Click(object sender, RoutedEventArgs e) => SaveAndApplyInternal();

    private void SaveAndApplyInternal()
    {
        try
        {
            if (PollingIntervalCombo.SelectedItem is ComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), out int intervalMs))
            {
                _settings.PollingIntervalMs = intervalMs;
            }

            bool prevAutoStart = _settings.AutoStartWithWindows;
            _settings.StartMinimized = StartMinimizedCheck.IsChecked == true;
            _settings.AutoStartWithWindows = AutoStartCheck.IsChecked == true;
            bool autoStartChanged = _settings.AutoStartWithWindows != prevAutoStart;
            _settings.CheckForUpdatesOnStartup = CheckUpdatesCheck.IsChecked == true;
            _settings.AutoInstallUpdates = AutoInstallUpdatesCheck.IsChecked == true;
            _settings.EnableEtwFps = EnableEtwFpsCheck.IsChecked == true;
            _settings.EnableCpu = EnableCpuCheck.IsChecked == true;
            _settings.EnableGpu = EnableGpuCheck.IsChecked == true;
            _settings.EnableMemory = EnableMemoryCheck.IsChecked == true;
            _settings.EnableMotherboard = EnableMotherboardCheck.IsChecked == true;
            _settings.LowLatencyGamingMode = LowLatencyModeCheck.IsChecked == true;
            _settings.EnableGpuPowerPolling = GpuPowerPollingCheck.IsChecked == true;

            _settings.EnableOsd = EnableOsdCheck.IsChecked == true;
            _settings.OsdOnlyWhenGameActive = false;
            _settings.OsdPosition = (OsdPositionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "TopLeft";
            _settings.OsdColor = (OsdColorCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "#76E000";
            if (int.TryParse((OsdFontSizeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int osdSize))
                _settings.OsdFontSize = osdSize;
            if (double.TryParse((OsdOpacityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double osdOpacity))
                _settings.OsdBackgroundOpacity = osdOpacity;
            _settings.OsdHotkey = (OsdHotkeyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Alt+R";
            _settings.OsdShowFps = OsdShowFpsCheck.IsChecked == true;
            _settings.OsdShowFpsLows = OsdShowLowsCheck.IsChecked == true;
            _settings.OsdShowGpu = OsdShowGpuCheck.IsChecked == true;
            _settings.OsdShowCpu = OsdShowCpuCheck.IsChecked == true;
            _settings.OsdShowRam = OsdShowRamCheck.IsChecked == true;
            _settings.OsdShowFrametime = OsdShowFrametimeCheck.IsChecked == true;
            _settings.OsdShowPower = OsdShowPowerCheck.IsChecked == true;

            _settings.CpuUsageSensorId = GetSelectedSensorId(CpuUsageSensorCombo);
            _settings.CpuTempSensorId = GetSelectedSensorId(CpuTempSensorCombo);
            _settings.CpuPowerSensorId = GetSelectedSensorId(CpuPowerSensorCombo);
            _settings.GpuUsageSensorId = GetSelectedSensorId(GpuUsageSensorCombo);
            _settings.GpuTempSensorId = GetSelectedSensorId(GpuTempSensorCombo);
            _settings.GpuPowerSensorId = GetSelectedSensorId(GpuPowerSensorCombo);
            _settings.RamUsageSensorId = GetSelectedSensorId(RamUsageSensorCombo);

            bool hotkeyOk = true;
            if (System.Windows.Application.Current is App app)
                hotkeyOk = app.SyncOsdFromSettings();

            bool desiredAutoStart = _settings.AutoStartWithWindows;
            _ = Task.Run(() =>
            {
                try
                {
                    _settings.Save();
                    _engine.ApplySettings(_settings);
                    if (autoStartChanged)
                        StartupTaskService.SetEnabled(desiredAutoStart);
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(() => FooterStatusText.Text = $"Failed to apply: {ex.Message}");
                }
            });

            FooterStatusText.Text = hotkeyOk
                ? $"Saved & applied at {DateTime.Now:HH:mm:ss}."
                : $"Saved — Warning: Hotkey '{_settings.OsdHotkey}' is already in use by another app (try Alt+O or F9).";
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = $"Failed to save: {ex.Message}";
        }
    }

    private static string? GetSelectedSensorId(System.Windows.Controls.ComboBox combo)
    {
        string? id = (combo.SelectedItem as SensorChoice)?.Id;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }
}
