<div align="center">
  <img src=".github/assets/social-banner.png" alt="NiteMetrics Banner" width="100%" />

  # NiteMetrics

  **Lightweight, Anti-Cheat-Safe Hardware & ETW FPS Telemetry Companion for Playnite**

  [![CI](https://github.com/NiteForge/NiteMetrics/actions/workflows/ci.yml/badge.svg)](https://github.com/NiteForge/NiteMetrics/actions/workflows/ci.yml)
  [![GitHub Release](https://img.shields.io/github/v/release/NiteForge/NiteMetrics?include_prereleases&label=Version&color=brightgreen&logo=github)](https://github.com/NiteForge/NiteMetrics/releases/latest)
  [![.NET 10](https://img.shields.io/badge/.NET-10.0%20LTS-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
  [![License](https://img.shields.io/badge/License-MPL--2.0-blue.svg)](LICENSE)
  [![Support](https://img.shields.io/badge/Support-donate.goover.dev-ff69b4?logo=ko-fi&logoColor=white)](https://donate.goover.dev)
</div>

---

## Overview

**NiteMetrics** is a lightweight Windows `.NET 10` system-tray telemetry monitor designed specifically for **Playnite** (with native integration into [GameActivity Reforged](https://github.com/NiteForge/GameActivity)).

It delivers live **CPU, GPU, RAM, FPS, 1% Low, and 0.1% Low** metrics via zero-copy Shared Memory — **without DLL injection**, making it fully compatible with kernel anti-cheat systems (including Easy Anti-Cheat, BattlEye, and Vanguard).

## Key Features

- **Anti-Cheat-Safe ETW FPS Tracking:** Measures **FPS**, **1% Low**, **0.1% Low**, and **Frametime (ms)** directly from Windows kernel ETW Present events (`DXGI` / `D3D9` / `DxgKrnl`) via `Microsoft.Diagnostics.Tracing.TraceEvent` — zero DLL injection into game processes.
- **Hardened Hardware Sensor Engine:** Based on a stripped, security-hardened `.NET 10` fork of `LibreHardwareMonitorLib` using **PawnIO** / **NVAPI** / **NVML** / **ADL** / **Intel GCL** with:
  - Native `X86Base.CpuId` (zero RWX shellcode allocations) & strict W^X `RDTSC`
  - Fixed D3DKMT kernel handle leaks
  - Zero-allocation `PawnIo` IOCTL & `CpuLoad` polling
  - Thread-safe `Sensor` buffers with `TimeSpan.Zero` history by default (no 24h RAM bloat)
- **Zero-Copy Shared Memory (`NiteMetricsSharedMemory_v1`):** Lock-free seqlock binary snapshot with an explicit read-only DACL for Authenticated Users, allowing non-elevated Playnite plugins to read telemetry cleanly while NiteMetrics runs elevated.
- **Minimal System-Tray UI:** Modern Dark-Gold status & settings window with live telemetry cards, configurable polling interval, active module toggles, manual sensor overrides, and silent Windows Task Scheduler autostart (no UAC prompt at logon).

## Architecture

```
NiteMetrics.App (.NET 10, Elevated Tray App)
  ├── NiteMetrics.Hardware  (Hardened CPU / GPU / RAM sensor library)
  ├── NiteMetrics.Core      (ETW FPS Tracker + Zero-Copy Shared Memory Publisher)
  └── Shared Memory: "NiteMetricsSharedMemory_v1" (Read-Only DACL for Authenticated Users)
          │
          ▼
Playnite (Standard User) → GameActivity Reforged → NiteMetricsProvider
```

## Requirements

- Windows 10 / 11 (x64)
- [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)
- [PawnIO](https://pawnio.eu/) (recommended for full CPU temperature & power sensor support)

## Build & Test

```powershell
dotnet build NiteMetrics.sln -c Release -p:Platform=x64
dotnet test NiteMetrics.sln -c Release -p:Platform=x64
```

### Portable Single-File Executable (`dist/NiteMetrics.exe`)

```powershell
# Self-contained single-file executable (runs on any Windows 10/11 x64 PC)
./build-dist.ps1

# Smaller framework-dependent executable (requires .NET 10 Desktop Runtime)
./build-dist.ps1 -FrameworkDependent
```

## Contributors & License

See [CONTRIBUTORS.md](CONTRIBUTORS.md) and [CHANGELOG.md](CHANGELOG.md).  
Licensed under the **Mozilla Public License 2.0** ([LICENSE](LICENSE)).
