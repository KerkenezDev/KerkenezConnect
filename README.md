# Kerkenez Connect

A lightweight, native Windows KDE Connect Protocol v8 daemon and desktop client built in pure .NET 10 with zero external NuGet dependencies and a strictly sub-8 MB idle daemon footprint.

---

## Highlights

- **Sub-8 MB Idle Daemon**: Splits the headless Win32 system-tray daemon (`--daemon`) from the on-demand WinForms UI (`--ui`). The background daemon never loads `System.Windows.Forms` or `System.Drawing` and frees 100% of UI memory when the window closes.
- **Zero External Dependencies**: Built entirely on `.NET 10` (`net10.0-windows10.0.19041.0`) BCL sockets, TLS 1.2/1.3 (`SslStream`), 2048-bit RSA certificates with DPAPI key protection, and Win32 APIs.
- **KDE Connect Protocol v8 Compatible**:
  - **Devices & Pairing**: Automatic UDP LAN discovery (`1716`), TLS identity verification with SHA-256 fingerprints, custom static IP/port targets, fast reconnect loop, and per-device settings.
  - **SMS & Messaging**: View synced conversations/threads and send SMS replies directly from Windows.
  - **Notification Mirroring**: Live Android notification history, inline desktop toast banners, reply actions, and quiet mode controls.
  - **Clipboard Sync**: Bidirectional clipboard synchronization with optional password-sharing guard and size limits.
  - **File Sharing & Explorer Send-To**: Stream files over TLS directly from Windows Explorer (`Right-Click → Send to → Kerkenez Connect`), plus URL and plain-text sharing.
  - **Battery & Telephony**: Live battery/charging status in tray tooltip and status bar, plus optional media pause on incoming calls.
- **Google Quick Share & LocalSend v2.1**: Built-in clean-room driverless LAN file, folder, and text sharing via the unified `Quick Share` tab with 3-mode visibility (`Off` / `Open (10 min)` / `Always On`), staged multi-file/folder drawer, and Explorer *Send to → Send to nearby devices...* support.
- **Second Display (USB & Wi-Fi)**: Use an Android tablet or phone as a high-refresh-rate extended or mirrored monitor with hardware HEVC/H.264 encoding (Media Foundation), low-latency `KDU1` UDP streaming over Wi-Fi (with TCP fallback and adaptive bitrate), USB ADB transport, aspect-ratio accurate scaling, and Windows Ink S-Pen / stylus & multi-touch injection. Includes a built-in **For Android** setup guide linking to the companion app at [KerkenezConnect-Display-Android](https://github.com/KerkenezDev/KerkenezConnect-Display-Android).
- **LAN Share (Rclone)**: Optional Windows-to-Windows folder sharing (`krcl/1`) powered on demand by the slim MIT [KerkenezConnect-Rclone](https://github.com/KerkenezDev/KerkenezConnect-Rclone) engine (`~8.24 MB` download, never bundled inside `KerkenezConnect.exe`). Defaults to strict KC-to-KC mutual-TLS tunneling over loopback `serve/sftp`, plus an opt-in Read-Only Open LAN Web Serve with unguessable `/s/<token>` URLs, optional PIN, `disable_zip`, Public Wi-Fi warnings, and auto-expiry (bridged through `KerkenezConnect.exe` so `rclone-kc.exe` remains 100% loopback-only). Fully isolated under `%LocalAppData%\Programs\Kerkenez\connect\rclone\` and `%AppData%\Kerkenez\connect\rclone\`, dormant when idle, and surfaces a top-pinned expandable tray flyout card only while serving or transferring. See [docs/rclone-protocol-v1.md](docs/rclone-protocol-v1.md).
- **Native Frosted Tray Flyout**: Pure-Win32 DWM Acrylic frosted glass tray flyout (System / Frosted Dark / Frosted Light with adaptive background contrast) featuring a scrollable expandable device list, dynamic active LAN Share card, per-device actions, 3-mode Quick Share & LocalSend tiles, a quick Second Display status pill, and quick notification toggle.

---

## Prerequisites

- **Windows 10** (build 19041+) or **Windows 11** (`x64`)
- **.NET 10 Desktop Runtime** (`x64`) — releases ship as framework-dependent single-file executables (`--self-contained false`) to keep downloads small and fast.

---

## Installation

1. Download `KerkenezConnect.zip` (or `KerkenezConnect.exe`) from [GitHub Releases](https://github.com/KerkenezDev/KerkenezConnect/releases).
2. Extract and run `KerkenezConnect.exe`.
3. Optionally enable **Start with Windows** and **Create Desktop / Start Menu shortcuts** in **Settings** (also registers the Explorer *Send to* shortcut and Uninstall entry cleanly under HKCU).

---

## Building from Source

Requires the **.NET 10 SDK** on Windows:

```powershell
git clone https://github.com/KerkenezDev/KerkenezConnect.git
cd KerkenezConnect
dotnet build KerkenezConnect.csproj -c Release
dotnet test tests/KerkenezConnect.Tests/KerkenezConnect.Tests.csproj -c Release
```

To run locally:

```powershell
dotnet run --project KerkenezConnect.csproj -c Release
```

---

## License & Notices

Licensed under the **MIT License** — see [LICENSE](LICENSE) and [NOTICES.md](NOTICES.md).

Kerkenez Connect is an independent open-source project and is not affiliated with KDE e.V., KDE Connect, Google LLC, Microsoft Corporation, or Samsung Electronics Co., Ltd.
