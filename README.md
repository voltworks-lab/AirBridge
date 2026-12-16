<p align="center">
  <img src="assets/airbridge_icon.png" alt="AirBridge icon" width="120" />
</p>

<h1 align="center">AirBridge</h1>

<p align="center">
  High-speed, bidirectional file transfer between <b>Android</b> and <b>Windows</b> over Wi-Fi or hotspot.
</p>

<p align="center">
  Windows 10/11 &nbsp;·&nbsp; Android 8.0+ (API 26) &nbsp;·&nbsp; MIT License
</p>

<p align="center">
  <a href="https://github.com/voltworks-lab/AirBridge/releases/latest"><b>⬇ Download the latest release</b></a>
</p>

AirBridge is a local Wi-Fi / Hotspot file-transfer suite engineered for high throughput, seamless hotspot transfers, and resilience against mobile/desktop OS network restrictions.
## Quick Start

1. **Windows:** download `AirBridge.exe`(requires the .NET 8 Desktop Runtime) and run it.
2. **Android:** install `AirBridge.apk` on your phone.
3. Put both on the same Wi-Fi/hotspot, enter the 6-digit PIN shown on the other device, and transfer.

## Screenshots

| Windows | Android |
| :---: | :---: |
| <img src="assets/screenshots/windows-connected.png" width="480" alt="AirBridge for Windows - connected to the phone"> | <img src="assets/screenshots/android-home.png" width="240" alt="AirBridge for Android - home"> |
| <img src="assets/screenshots/windows-transfer.png" width="480" alt="Windows transfer queue and protocol log"> | <img src="assets/screenshots/android-connect.png" width="240" alt="Android connection details and transfer log"> |
| <img src="assets/screenshots/windows-theme.png" width="480" alt="Windows theme personalization"> | |

## Key Features

- **Direct Hotspot & LAN Transfers (PIN required by default):** Devices pair with the 6-digit PIN (QR or manual entry) and stay trusted for the current session; restarting the server or rotating the PIN revokes all pairings. PIN enforcement can be disabled in Settings if you explicitly prefer an open LAN share.
- **Share Sheet Target (Android):** AirBridge appears next to Quick Share, WhatsApp and Bluetooth in Android's share sheet. Pick files anywhere, tap AirBridge, and they upload to the last verified Windows PC (IP/PIN can be entered inline on first use).
- **Live Connection Status (Both Apps):** A status card on Android and Windows performs a real authenticated `/api/info` round-trip and shows the peer name, address, band and latency — "Connected" means the link was verified, not just that a beacon was seen. Both sides also report incoming peer activity.
- **Single Deduplicated Active Device List:** Merges UDP discovery beacons (`57891`) and HTTP peer activity by IP so each device appears once.
- **Keep-Alive Multi-Stream Turbo Engine:** Uses persistent HTTP/1.1 keep-alive TCP connections, 4 MB socket windows, 1 MB buffered disk I/O, `Os.ftruncate` preallocation on Android, and adaptive 4–8 MB parallel slices.
- **Hotspot Wi-Fi Profile Guard (Windows):** Snapshots active Wi-Fi profiles (`wlanapi.dll`) before switching to a phone hotspot and automatically restores the previous Wi-Fi profile afterward.
- **Android Power & Wi-Fi Locks:** Holds `PARTIAL_WAKE_LOCK` + `WIFI_MODE_FULL_LOW_LATENCY` / `HIGH_PERF` during both client and server-side transfers, plus a foreground service notification (`dataSync`).
- **5 GHz vs 2.4 GHz Link Telemetry:** Displays live Wi-Fi band and PHY link rate (Mbps), warning if the hotspot falls back to 2.4 GHz (`<= 150 Mbps`).
- **Browser Fallback:** Embedded web UI on `http://<windows-ip>:57890/` for transferring files without installing the Android app.

---

## Downloads

Prebuilt binaries live in [`release/`](release/):

| File | Description |
| --- | --- |
| `AirBridge.exe` | Windows desktop app (framework-dependent, needs .NET 8) |
| `AirBridge.apk` | Android app, signed with the debug key (installable for testing) |

The Windows app and the Android app must be on the same Wi-Fi network or the same hotspot.

---
<p align="center">
  <img src="assets/demo.gif" alt="AirBridge sending a file from Windows to Android" width="720" />
</p>

## Project Layout

```text
AirBridge/
├── android/                     # Android Studio Kotlin project (minSdk 26, targetSdk 35)
├── windows/                     # .NET 8 WPF desktop app + test suite
│   ├── AirBridge.sln
│   ├── AirBridge.Windows/       # Desktop WPF application
│   ├── AirBridge.Windows.Tests/ # Unit & loopback transfer integration tests
│   └── scripts/                 # Firewall rule helper
├── release/                     # Ready-to-distribute executables, APK and icons
├── assets/                      # High-resolution AirBridge icon
├── build-release.ps1            # One-command test, build and release packager
├── CODE_REVIEW.md               # Engineering audit notes
└── README.md
```

---

## Building & Testing

### One-Command Full Build (Windows + Android)

```powershell
.\build-release.ps1
```

To build a zero-dependency portable Windows `.exe` (bundles .NET 8 runtime):
```powershell
.\build-release.ps1 -SelfContained
```

### Windows Only

Requirements: .NET 8 SDK.

```powershell
cd windows
dotnet run --project AirBridge.Windows.Tests\AirBridge.Windows.Tests.csproj -c Release
dotnet publish AirBridge.Windows\AirBridge.Windows.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

### Android Only

Open `android/` in **Android Studio** (JDK 17, Android SDK 35) or build with Gradle 8.13:

```powershell
cd android
gradle assembleDebug assembleRelease
```

> **Note on Android Release Signing:** `AirBridge.apk` is already signed with the Android debug key and can be installed directly for testing/personal release. For Google Play or public production distribution, sign `:app:assembleRelease` (`AirBridge-release-unsigned.apk`) with your own release keystore via Android Studio (**Build → Generate Signed App Bundle / APK**) or `apksigner`.

---

## Security & Privacy

- Everything runs on your local network. AirBridge does not send your files to any cloud service.
- The transfer server only accepts loopback, RFC1918, link-local, CGNAT and IPv6 ULA/link-local peers, so an accidentally forwarded port is not reachable from the internet.
- Pairing uses a 6-digit PIN with per-IP attempt throttling; the PIN rotates every time the server starts.
- Traffic is plain HTTP on the LAN **by design** (no TLS) for maximum transfer speed. Do not use AirBridge on an untrusted public network.

---

## License

Released under the [MIT License](LICENSE).

Copyright (c) 2026 AirBridge contributors.
