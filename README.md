# GUARD+ v1.1 — Dell G15 Fan Control, Hardware Monitor & Custom AI Cleaner

[![GitHub release](https://img.shields.io/github/v/release/basic-4dude/GUARDplus?style=flat-square&color=4ade80&label=Release)](https://github.com/basic-4dude/GUARDplus/releases)
[![License: MIT](https://img.shields.io/github/license/basic-4dude/GUARDplus?style=flat-square&color=7dd3fc)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20(x64)-18191d?style=flat-square)](https://github.com/basic-4dude/GUARDplus/releases)
[![Runtime](https://img.shields.io/badge/.NET-10%20WPF-c4b5fd?style=flat-square)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

A lightweight (~5.1 MB), 100% offline Windows 10/11 desktop utility built for **Dell G15 Series** laptops (**5510, 5511, 5515, 5520, 5521, 5525, 5530, 5535** — Intel & AMD). Serves as a fast, bloat-free **Alienware Command Center (AWCC) thermal/fan alternative** paired with live hardware telemetry, an **offline custom-trainable AI junk & Windows Update cleaner**, and an installed apps inventory.

> **Unofficial Community Utility:** GUARD+ is an independent open-source project for Dell G15 laptops and is not affiliated with, endorsed by, or supported by Dell Inc. or Alienware.

---

## Quick Navigation
- [Download & Install](#download--install)
- [Bring & Train Your Own Cleanup AI](#bring--train-your-own-cleanup-ai-filesafetyai)
- [Supported Dell G15 Models](#supported-dell-g15-series-laptops)
- [Core Features](#core-features)
- [FAQ](#frequently-asked-questions)
- [Build from Source](#build-from-source)

---

## Download & Install
1. Install the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) if not already installed.
2. Download the latest `GUARDplus-v*.zip` from the [Releases page](https://github.com/basic-4dude/GUARDplus/releases).
3. Extract **all files together** into a folder and double-click `GUARD_plus.exe` *(Administrator privileges are requested for hardware sensors and Dell AWCC fan control)*.

---

## Bring & Train Your Own Cleanup AI (`FileSafetyAI`)
Instead of relying on static rules or uploading file paths to cloud AI APIs, **GUARD+** lets you **customize, retrain, and swap your own local cleanup AI model** completely offline:

- **One-Click Feedback Teaching:** Mark any scanned item as **Safe**, **Caut**, or **Keep** directly in the `Teach Model` column, or click **`Teach File...`** to label custom files anywhere on disk.
- **Live In-App Retraining (`Train AI Model`):** Retrains the 40-feature multinomial logistic regression classifier locally in milliseconds, blending the built-in curriculum with your feedback samples.
- **Swappable Custom Model Weights:** Automatically saves and loads your custom model (`custom_ai_model.json` and `training_feedback.jsonl`) in `%LocalAppData%\GUARD_plus\` — drop in your own compatible 40-feature `ModelWeights` JSON file or click **`Reset AI`** anytime to restore factory defaults.
- **Hard OS Safety Guardrails:** Critical directories (`DriverStore`, `System32`, `SysWOW64`, `WinSxS`, `Package Cache`), actively locked files, and referenced Windows Installer packages remain strictly protected regardless of custom labels.

---

## Supported Dell G15 Series Laptops
GUARD+ probes `root\WMI\AWCCWmiMethodFunction`, active CPU/GPU fan IDs (`0x32` / `0x33` or fallback `0x31` / `0x34`), and both AMD (`0x9701`) and Intel (`0xA001`) Balanced thermal profile codes automatically:

| Dell G15 Model | Platform | Memory Detection | AWCC G-Mode (`0xAB01`) & Balanced Probing |
| :--- | :--- | :--- | :--- |
| **G15 5510 / 5511** | Intel Core 10th / 11th Gen | Auto (`DDR4`) | Supported via AWCC WMI (`0xA001` / `0x9701` + `0xAB01`) |
| **G15 5515** | AMD Ryzen 5000 | Auto (`DDR4`) | Supported via AWCC WMI (`0x9701` + `0xAB01`) |
| **G15 5520 / 5521** | Intel Core 12th Gen | Auto (`DDR5`) | Supported via AWCC WMI (`0xA001` / `0x9701` + `0xAB01`) |
| **G15 5525** | AMD Ryzen 6000 | Auto (`DDR5`) | Supported via AWCC WMI (`0x9701` + `0xAB01`) |
| **G15 5530** | Intel Core 13th Gen | Auto (`DDR5`) | Supported via AWCC WMI (`0xA001` / `0x9701` + `0xAB01`) |
| **G15 5535** | AMD Ryzen 7000 | Auto (`DDR5`) | Supported via AWCC WMI (`0x9701` + `0xAB01`) |

> Custom percentage fan offsets (`0x0001` profile) depend on your specific Dell BIOS / Embedded Controller firmware; if AWCC OC Controls are missing or run on a non-Dell PC, **Hardware Telemetry**, **PC Specs**, **AI Cleaner**, and **Apps** stay fully functional while fan toggles display a clear notice.

---

## Core Features
- **Live Hardware Telemetry & Graphs:** Real-time 60-sample sparklines for CPU temperature/load/clock/package power, NVIDIA dGPU metrics via `nvml.dll` (with AMD/Intel iGPU fallback when dGPU sleeps), DDR4/DDR5 RAM usage & commit pools, battery wear/rate, and dynamic OS SSD temperature & capacity.
- **Detailed PC Specifications:** Complete read-only audit of System Model/SKU, Motherboard, BIOS version/date, CPU topology & L2/L3 cache, GPU adapters/VRAM, per-slot RAM DIMMs, NVMe drives/volumes, battery design vs full capacity, NICs, and one-click **Copy Report**.
- **Dell AWCC Thermal & Fan Control:** Instant toggle between **100% Max Fan Boost (G-Mode `0xAB01`)** and **Balanced Auto**, manual CPU/GPU fan sliders, plus optional **Auto Full-Fan on AC Power** scheduled task (`GuardPlusDellFanAuto` — switches automatically when plugging/unplugging AC).
- **Safe Windows Update & Driver Cleanup:** Scans Windows Update downloads, Delivery Optimization, Windows Temp, crash/WER dumps, shader caches, extracted driver installers (`NVIDIA` / `AMD` / `Intel` / `Dell`), orphaned `.msp` patches, and runs built-in **DISM WinSxS** cleanup (`StartComponentCleanup`) with Recycle Bin support.
- **Installed, System & Default Apps Inventory:** Fast registry-backed view of Win32 programs, Microsoft Store/UWP packages, Windows SystemApps, and default file/URL handlers with async folder size calculation, folder launch, and official uninstall trigger.

---

## Frequently Asked Questions
- **Does GUARD+ collect or upload my PC specs?**  
  **No.** GUARD+ has zero telemetry, zero analytics, and zero network/upload code — everything runs 100% locally on your machine.
- **Does Alienware Command Center (AWCC) UI need to stay open?**  
  No. GUARD+ talks directly to Dell's WMI thermal interface (`AWCCWmiMethodFunction`) as long as Dell AWCC / OC Controls drivers are installed on your system.
- **How do I contribute test feedback for my Dell G15 model?**  
  Open a [G15 Compatibility Report](https://github.com/basic-4dude/GUARDplus/issues/new/choose) sharing your G15 model number and BIOS version!

---

## Build from Source
```powershell
dotnet restore GuardPlus.csproj
dotnet build GuardPlus.csproj -c Release
dotnet publish GuardPlus.csproj -c Release -o dist
```

## License
Distributed under the **MIT License**. See [LICENSE](LICENSE) for details and third-party attributions (`LibreHardwareMonitorLib` MPL-2.0, `System.Management` MIT).
