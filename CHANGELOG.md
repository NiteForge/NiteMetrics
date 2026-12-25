# Changelog

All notable changes to **NiteMetrics** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- Initial `.NET 10` (`net10.0-windows`, `x64`) solution with `NiteMetrics.Hardware`, `NiteMetrics.Core`, `NiteMetrics.App`, and `NiteMetrics.Tests`.
- Hardened, lightweight hardware sensor library forked from LibreHardwareMonitor (`v0.9.6`) stripped of legacy WinForms, `Aga.Controls`, HTTP server, and unmaintained dependencies.
- Anti-cheat-safe **ETW Framerate Tracker** (`EtwFpsTracker`) using `Microsoft.Diagnostics.Tracing.TraceEvent` (`DXGI` / `D3D9` / `DxgKrnl` Present events) with zero DLL injection — computes live FPS, **1% Low**, **0.1% Low**, and frametime for the active game process.
- Zero-copy **Shared Memory IPC** (`NiteMetricsSharedMemory_v1`) using a lock-free seqlock and explicit read-only DACL for Authenticated Users so non-elevated Playnite plugins can read telemetry seamlessly.
- Lightweight WPF System-Tray application with Modern Dark-Gold UI, live telemetry cards, status badges (ETW, PawnIO, Shared Memory), configurable polling interval, hardware module toggles, sensor override dropdowns, and Windows Task Scheduler autostart (no UAC prompt at logon).
- Unit test suite (`NiteMetrics.Tests`) verifying Shared Memory seqlock round-trips and JSON settings persistence.
- Portable single-file release build script (`build-dist.ps1`) producing a self-contained `dist/NiteMetrics.exe` with embedded Windows application icon (`Resources/icon.ico`).
- One-click **PawnIO Auto-Install** on the `PawnIO: Not Installed` status badge with confirmation prompt, Authenticode signature verification in `%ProgramData%\NiteMetrics\Installer`, and live hardware re-initialization without restarting.
- Windows Setup Installer (`installer/NiteMetrics.iss`, Inno Setup 6) installing to `Program Files\NiteMetrics`, registering elevated Task Scheduler autostart (no UAC prompt), and cleaning up on uninstall.
- Automatic & manual **GitHub Releases Update Check & Auto-Update** (`UpdateCheckService`) against `NiteForge/NiteMetrics` with startup toggle, optional silent auto-install toggle, SHA-256 verification (`SHA256SUMS.txt`), clickable header update badge, footer button, tray menu action, and `.github/workflows/release.yml` release automation.
- Anti-cheat-safe, borderless **Click-Through In-Game OSD Overlay** (`OsdWindow` + `GlobalHotkeyService`): minimalist single-line HUD (`FPS | GPU % °C | CPU % °C | RAM | LAT ms | Power W`) with zero DLL injection, configurable position (6 anchors), color presets, font size, background opacity, metric toggles, game-only auto-hide, and global toggle hotkey (default `Alt+R`).
- Automatic & manual **GitHub Releases Update Check & Auto-Update** (`UpdateCheckService`) against `NiteForge/NiteMetrics` with startup toggle, optional silent auto-install toggle, SHA-256 verification (`SHA256SUMS.txt`), clickable header update badge, footer button, tray menu action, and `.github/workflows/release.yml` release automation.
- Anti-cheat-safe, borderless **Click-Through In-Game OSD Overlay** (`OsdWindow` + `GlobalHotkeyService`): minimalist single-line HUD (`FPS | GPU % °C | CPU % °C | RAM | LAT ms | Power W`) with zero DLL injection, configurable position (6 anchors), color presets, font size, background opacity, metric toggles, game-only auto-hide, and global toggle hotkey (default `Alt+R`).

### Changed
- **Drastic RAM & .NET 10 Runtime Optimizations**:
  - Reduced ETW `TraceEventSession.BufferSizeMB` from 64 MB to **4 MB** and enabled kernel-side `TraceEventProviderOptions.EventIDsToEnable` filtering so `TraceEvent` only receives Present events (cutting ETW memory & schema parsing by >95%).
  - Switched `MainWindow` to **on-demand creation & disposal** on minimize-to-tray + aggressive LOH compaction (`GCCollectionMode.Aggressive`) and `EmptyWorkingSet` trim so the WPF visual tree uses 0 MB while gaming in the background.
  - Cached resolved `ISensor` references in `HardwareSampler` (zero per-tick LINQ/string allocations), replaced `Task.Delay` loop with `.NET` `PeriodicTimer`, switched `IgnoredProcesses` to `FrozenSet<string>`, and migrated P/Invokes to `.NET 10` source-generated `[LibraryImport]`.
  - Enabled `.NET 10` Workstation GC (`RetainVMGarbageCollection=false`, 64 MB `GarbageCollectionHeapHardLimit`), `TieredPGO=true`, and `PublishReadyToRun=true` (pre-JITted native code in `build-dist.ps1`).
  - Fixed GDI HICON handle leak in tray icon creation (`DestroyIcon`).
- Fixed RAM telemetry selecting `Virtual Memory` (`/vram`) instead of physical `Total Memory` (`/ram`) and converted byte-based `SensorType.Data` readings to GiB.
- Fixed Windows Task Scheduler autostart registration (`DOMAIN\Username` principal, `TaskLogonType.InteractiveToken`, `Enabled = true`, `Environment.ProcessPath`, 5s logon delay).
- Fixed In-Game OSD Z-order promotion over already-running borderless games (`WS_EX_TOPMOST` + `SWP_SHOWWINDOW | SWP_NOACTIVATE`), added active-monitor anchoring for multi-monitor setups, and added UI warning when the chosen hotkey (e.g. `Alt+R`) is already registered by another app.
- Fixed slow application startup by moving `TelemetryEngine.Start()` (hardware probing & ETW session setup) and Task Scheduler COM status checks off the WPF UI thread so tray icon, OSD, and main window appear instantly (<200 ms).
- **Eliminated system stutters & cut RAM usage by >75%**:
  - Replaced `Microsoft.Diagnostics.Tracing.TraceEvent` (and `Dia2Lib.dll` / `DynamicTraceEventParser`) with a zero-allocation native Windows ETW consumer (`StartTraceW` / `EnableTraceEx2` / `OpenTraceW` / `ProcessTrace`, 512 KB max kernel buffer, `ThreadPriority.BelowNormal`).
  - Rewrote `OsdWindow` to reuse pre-allocated `Run` elements, removed the heavy shader `DropShadowEffect`, and stopped calling `SetWindowPos(HWND_TOPMOST)` on every tick (preventing Windows 11 DWM/MPO freezes).
  - Removed the artificial 64 MB `GarbageCollectionHeapHardLimit` (which caused Gen2 GC thrashing) and `EmptyWorkingSet` page-fault stalls.
- **Eliminated in-game micro-stutters (`HardwarePollingOptions.LowLatencyGamingMode`)**:
  - Skipped **40 ms blocking `NvmlDeviceGetPcieThroughput` (RX+TX)**, `D3DKMT` full adapter/node dumps, PawnIO GPU MMIO, and duplicate fan/clock/voltage queries in `NvidiaGpu.Update()`.
  - Skipped per-core `ThreadAffinity.Set()` + 24× MSR loops and `RyzenSMU.GetPmTable()` in `Amd17Cpu.Update()` while retaining CPU Total Load, Package Temp (`Tctl/Tdie`), and Package Power.
  - Added UI toggles for **Low-Latency Gaming Mode** (enabled by default) and **GPU Power Polling (W)** in the Settings window.
- Fixed visible gray rectangle caused by `GlobalHotkeyService` creating a top-level `HwndSource` instead of a true message-only `HWND_MESSAGE` window (`ParentWindow = -3`).
- Moved persistent settings to `%ProgramData%\NiteMetrics\settings.json` (with automatic migration from `%AppData%`) so settings survive reinstalls and elevated/installer launches consistently, added instant auto-save on checkbox clicks, and fixed clipped checkbox labels in `MainWindow`.
- Fixed native ETW FPS reading 0 by replacing hand-written x64 `EVENT_TRACE_LOGFILEW` structs with official `Microsoft.Windows.CsWin32` SDK bindings and fixing `EnableTraceEx2` `matchAnyKeyword` (`0`) for `DXGI` / `D3D9` Present events.
- Fixed 2x FPS double-counting on DirectX 10/11/12 games by locking per-process tracking to a single authoritative ETW provider (`DXGI` > `D3D9` > `DxgKrnl` fallback for Vulkan/OpenGL).
- **Eliminated remaining gaming micro-stutters, dropped FPS, and inconsistent OSD visibility**:
  - Added kernel-side `EVENT_FILTER_TYPE_EVENT_ID` filtering in `EtwFpsTracker` via CsWin32 `ENABLE_TRACE_PARAMETERS` so Windows drops 99.9% of non-Present `DxgKrnl`/`DXGI`/`D3D9` kernel events before they enter ETW buffers (eliminating kernel stalls and dropped Present events).
  - Disabled PawnIO SMBus/DIMM RAM polling (`MemoryGroup`) in Low-Latency Gaming Mode and restricted `HardwareSampler` to only poll `IHardware` instances that actually own a bound sensor.
  - Reduced `Amd17Cpu` Low-Latency Gaming Mode polling from 15+ PCI/SMN/MSR calls per second down to 2 (cached `MSR_PWR_UNIT`, single `MSR_PKG_ENERGY_STAT`, single `Tctl/Tdie` SMN read).
  - Added automatic fallback locking onto actively-presenting non-ignored PIDs in `EtwFpsTracker`, expanded `IgnoredProcesses`, removed per-tick `OsdWindow` `SizeChanged` → `Reposition` thrashing (preventing Windows 11 DWM/MPO stutters), added a 3-second grace period for `OsdOnlyWhenGameActive`, and gently re-promote OSD Z-order on game focus switches.
- Replaced custom Win32 hotkey P/Invoke with `NHotkey.Wpf` and WinForms/GDI+ tray icon with `H.NotifyIcon.Wpf` (removing `<UseWindowsForms>true</UseWindowsForms>` completely).

### Removed
- Stripped 65+ unused/legacy files from `NiteMetrics.Hardware`: removed `Battery`, `Controller` (AeroCool/AquaComputer/Arctic/Heatmaster/MSI/NZXT/Razer/TBalancer), `Network`, `PowerMonitor`, `Psu`, `Storage`, Linux-only (`MemoryLinux`, `LMSensors`, `LibC`, `LinuxDkmsDriverInstaller`), `Ftd2xx`, and `#if NETFRAMEWORK` branches.
- Removed 3 unused NuGet dependencies (`HidSharp`, `System.IO.Ports`, `BlackSharp.Hardware.Storage`) and made `OperatingSystem` compile-time constants (`IsUnix = false`, `Is64Bit = true`) for `.NET 10` JIT/R2R dead-code elimination plus `BitOperations.TrailingZeroCount` in `ProcessorTarget`.

### Security
- Replaced `X509Certificate.CreateFromSignedFile` in `PawnIoInstallerService` with full Windows `WinVerifyTrust` (`WINTRUST_ACTION_GENERIC_VERIFY_V2`, `WTD_REVOKE_WHOLECHAIN`) PE Authenticode digest + chain + publisher verification.
- Made `UpdateCheckService` SHA-256 verification fail-closed (requires `SHA256SUMS.txt` and an explicit matching hash entry before silently executing any elevated installer; otherwise opens the GitHub release page) and hardened installer temp-file handling (`FileMode.CreateNew` + unique filename).
- Replaced `PAGE_EXECUTE_READWRITE` (RWX) CPUID shellcode in `OpCode.cs` with native `System.Runtime.Intrinsics.X86.X86Base.CpuId` and strict W^X (`PAGE_READWRITE` → `PAGE_EXECUTE_READ`) protection for `RDTSC`.
- Added 1 MiB decompression safety cap in `Sensor.cs` when loading persisted sensor data.
- Removed legacy HTTP listener, Basic Auth, and XML config loading in favor of local JSON settings and DACL-protected Shared Memory.

### Fixed
- Fixed 7 D3DKMT kernel adapter handle leaks in `D3DDisplayDevice.cs` and eliminated per-tick `Marshal.AllocHGlobal` calls.
- Implemented `IDisposable` and safe handle reference counting (`DangerousAddRef`/`DangerousRelease`) in `PawnIo.cs`, plus zero-allocation `stackalloc` IOCTL buffers.
- Eliminated per-tick unmanaged and managed array allocations in `CpuLoad.cs`.
- Changed default `Sensor.ValuesTimeWindow` to `TimeSpan.Zero` and replaced `List.RemoveAt(0)` with a thread-safe `Queue<SensorValue>` to prevent 24-hour background RAM growth and collection modification races.
- Enabled native .NET 10 WPF Fluent Dark theme (`ThemeMode="Dark"`) and explicit `ComboBoxItem` dark styling to fix white-on-white dropdown text contrast.
- Changed default `StartMinimized` setting to `false` so manual launches open the main window immediately (Windows Task Scheduler autostart still passes `--minimized`).
- Fixed slow OSD updates and sluggish UI responsiveness when games run at `High` process priority: raised `EtwFpsTracker` and `TelemetryEngine` polling threads to `ThreadPriority.AboveNormal` (dedicated loop thread, <1% CPU) so telemetry ticks no longer starve to 3–5 seconds, moved `_settings.Save()`, `_engine.ApplySettings()`, and `StartupTaskService.SetEnabled()` (only when autostart actually changed) off the WPF UI thread, and cached frozen status-badge brushes in `MainWindow`.
- Made In-Game OSD & FPS updates genuinely live (250 ms / 4 Hz): reduced ETW kernel buffer size from 64 KB to 4 KB (1 page) so Windows flushes Present events every ~250–350 ms instead of hoarding them for 1 full second, tightened the live FPS/frametime sliding window to 400 ms (with 1000 ms fallback for low FPS), decoupled 250 ms live FPS/OSD ticks from slower hardware sensor polling in `TelemetryEngine`, and wired `SelectionChanged` auto-apply on all Settings/OSD dropdowns.
- Fixed In-Game OSD jumping across monitors when clicking windows on secondary screens: `OsdWindow` now stays anchored on its primary monitor instead of chasing `GetForegroundWindow()`.
- Fixed slow OSD hide delay when toggling via hotkey (`Alt+R`): `ToggleOsd()` now hides/shows the existing OSD immediately via Win32 `ShowWindow(SW_HIDE)` and unsubscribes snapshot updates instead of destroying/recreating the WPF HWND or re-registering the hotkey inside its own callback.
- Fixed `TelemetryEngine.ApplySettings()` failing to detect runtime module/ETW/Low-Latency toggles due to in-place `_settings` mutation, made `NiteMetricsSettings.Save()` thread-safe and atomic (lock + temp file + `File.Move`), switched `PawnIoInstallerService` and `UpdateCheckService` to shared `SocketsHttpHandler`-backed `HttpClient` instances, froze `OsdContainer.Background` brush and pre-allocated `_sep5`, and added isolated map-name support to `SharedMemoryPublisher`/`SharedMemoryReader` so unit tests pass while `NiteMetrics.exe` is running.
- Made In-Game OSD always visible whenever enabled (NVIDIA-style, no game-active auto-hide flicker or delayed pop-in on `Alt+R`) and upgraded OSD snapshot dispatch to `DispatcherPriority.Render`.
- Synced `MainWindow`'s `Enable In-Game OSD Overlay` checkbox when toggling OSD via global hotkey (`Alt+R`) so subsequent setting clicks cannot overwrite the toggled state, and updated default `EnableOsd` to `true` and `PollingIntervalMs` to `500 ms`.
