# CastFree

Free, open-source, unlimited low-latency Windows PC-to-iPhone audio streaming over **USB Tethering** (and local Wi-Fi).

Built specifically so the iOS receiver runs cleanly inside **LiveContainer** with **zero paid Apple Developer account**, **zero restricted entitlements**, **zero third-party iOS dependencies**, and **uncompressed PCM** over wired USB.

---

## Features

- **Zero encoding latency**: Streams uncompressed stereo PCM (`16-bit` default at ~1.5 Mbps, optional `32-bit float` at ~3.1 Mbps) at your Windows output device's native mix sample rate (typically 48 kHz).
- **LiveContainer-ready iOS app**: Pure Apple frameworks (`SwiftUI`, `AVFoundation`, POSIX BSD sockets + C11 lock-free jitter buffer), no restricted entitlements, no hardcoded bundle ID or container paths, background audio enabled (`UIBackgroundModes = audio`), and direct IP connectivity (no mDNS/Bonjour dependency).
- **Click-free jitter buffer with drift compensation**: Lock-free single-producer/single-consumer ring buffer on iOS with smooth ±0.5% clock-drift resampling and ~3–4 ms exponential declick fades on underrun, overrun, or silence pauses.
- **Native Windows sender (`CastFree.exe`)**: .NET 8 WPF + `NAudio.Wasapi` single-file executable. Captures system audio directly via **WASAPI Loopback** (no VB-Cable needed), auto-detects the Apple USB Tethering adapter (`172.20.10.x` → `172.20.10.1`), minimizes to the system tray, auto-reconnects when USB is replugged, and displays live telemetry.

---

## Repository Layout

```text
CastFree/
├── ios/                              # Xcode project (SwiftUI + AVAudioEngine + C11 jitter buffer)
│   ├── CastFree.xcodeproj/
│   └── CastFree/
├── desktop/CastFree.Desktop/         # .NET 8 WPF + NAudio WASAPI loopback sender
├── docs/PROTOCOL.md                  # Wire protocol, packet header, and buffering spec
└── .github/workflows/
    ├── build-ipa.yml                 # Builds unsigned CastFree-unsigned.ipa on macos-latest
    └── build-windows.yml             # Builds single-file CastFree.exe on windows-latest
```

See [docs/PROTOCOL.md](docs/PROTOCOL.md) for the complete binary header, JSON control messages, and jitter-buffer design.

---

## 1. Get the iOS App (`.ipa`) and Import into LiveContainer

You do **not** need a Mac or a paid Apple Developer account.

### Option A: Build automatically with GitHub Actions (Recommended)
1. Push this repository to GitHub (private or public).
2. Open the **Actions** tab → select **Build Unsigned iOS IPA (LiveContainer)** → click **Run workflow**.
3. Once finished (~1–2 minutes), download the **`CastFree-iOS-unsigned-ipa`** artifact and unzip it to get `CastFree-unsigned.ipa`.

### Option B: Build locally on a Mac
```bash
cd ios
xcodebuild -project CastFree.xcodeproj -target CastFree -configuration Release \
  -sdk iphoneos -derivedDataPath build \
  CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO CODE_SIGN_IDENTITY="" clean build
mkdir -p Payload && cp -R build/Build/Products/Release-iphoneos/CastFree.app Payload/
zip -qry CastFree-unsigned.ipa Payload && rm -rf Payload
```

### Install into LiveContainer
1. Transfer `CastFree-unsigned.ipa` to your iPhone (Files app, AirDrop, iCloud Drive, or USB file transfer).
2. Open **LiveContainer** on your iPhone.
3. Tap **+** → **Import from Files** → select `CastFree-unsigned.ipa`.
4. Launch **CastFree** inside LiveContainer.
   - When iOS prompts for **Local Network** permission, tap **Allow**.
   - You do **not** need JIT enabled for CastFree.

---

## 2. Get the Windows Desktop App (`CastFree.exe`)

### Option A: Download from GitHub Actions
1. Open the **Actions** tab → select **Build Windows Desktop App** → **Run workflow**.
2. Download the **`CastFree-Windows-x64`** artifact and extract `CastFree.exe` (self-contained single file; no .NET installation required to run).

### Option B: Build locally on Windows
Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet publish desktop/CastFree.Desktop/CastFree.Desktop.csproj `
  -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/win-x64
```

The standalone executable will be at `dist/win-x64/CastFree.exe`.

---

## 3. Connect via USB Tethering (iPhone 15 + Windows 10/11)

1. **Install Apple USB drivers on Windows (one-time)**:
   - Install **Apple Devices** from the Microsoft Store (Windows 11/10) or **iTunes for Windows** (desktop installer from Apple). This provides the *Apple Mobile Device Ethernet* driver required for USB tethering.
2. **Connect your iPhone 15** to your PC with a USB-C data cable.
   - If prompted on the iPhone, tap **Trust** and enter your passcode.
3. **Enable Personal Hotspot on the iPhone**:
   - Go to **Settings → Personal Hotspot → Allow Others to Join** = **ON**.
   - Your PC should get an **Apple Mobile Device Ethernet** adapter on `172.20.10.x` with gateway `172.20.10.1`.
   - *(Tip: If you don't want Windows to route your PC's internet traffic through your iPhone's cellular data, set a lower interface metric on your main Ethernet/Wi-Fi adapter or a higher metric—e.g. `500`—on the Apple Mobile Device Ethernet adapter in Windows Network Connections → IPv4 Properties → Advanced.)*
4. **Open CastFree on your iPhone** (inside LiveContainer):
   - Confirm **`172.20.10.1`** appears in green under **This iPhone**.
5. **Run `CastFree.exe` on Windows**:
   - It automatically detects the USB tether and fills in `172.20.10.1` (port `47800`).
   - Optionally click **Detect** to confirm CastFree is answering on the iPhone.
   - Choose your Windows output device (or leave on **System default**) and latency preset (**Ultra-Low ~15 ms**, **Balanced ~30 ms**, or **Stable ~60 ms**).
   - Click **Connect** and play any audio on your PC!

---

## Troubleshooting

### Windows Firewall (TCP 47800 / UDP 47801)
CastFree's desktop app connects **outbound** to the iPhone, so Windows Firewall normally allows it automatically. However, if you use a strict outbound firewall or third-party security suite, allow:
- **TCP port `47800`** (control channel)
- **UDP port `47801`** (audio stream)

Quick PowerShell rules (run as Administrator if needed):
```powershell
New-NetFirewallRule -DisplayName "CastFree TCP Control" -Direction Outbound -Protocol TCP -RemotePort 47800 -Action Allow
New-NetFirewallRule -DisplayName "CastFree UDP Audio"   -Direction Outbound -Protocol UDP -RemotePort 47801 -Action Allow
```

### "No iPhone USB tether found" on Windows
- Make sure you're using a **data-capable USB-C cable** (some charging-only cables lack data pins).
- Unlock the iPhone, replug the cable, and tap **Trust This Computer** when prompted.
- Toggle **Settings → Personal Hotspot → Allow Others to Join** off and back on while plugged in.
- If the hotspot interface still doesn't show up, toggle **Settings → Personal Hotspot → Maximize Compatibility** (mainly for Wi-Fi, but cycling Personal Hotspot settings often resets the hotspot daemon).
- Open **Device Manager → Network adapters** and verify **Apple Mobile Device Ethernet** appears without a warning icon. If it's missing, install or repair the **Apple Devices** app (Microsoft Store) or Apple's standalone iTunes installer.

### "Can't reach 172.20.10.1:47800"
- Confirm **CastFree** is open and showing `Waiting for PC` on the iPhone.
- On the iPhone, verify **Settings → Privacy & Security → Local Network** is enabled for **LiveContainer**.
- If your iPhone shows a different IP under **This iPhone** (for example, when streaming over local Wi-Fi instead of USB), uncheck **Auto-detect USB tether** on Windows and type that IP manually.

### Background Audio / Screen Lock in LiveContainer
- CastFree configures `UIBackgroundModes = audio` and `AVAudioSession` with `.playback`, so audio continues playing when you lock the screen or switch away.
- Note that LiveContainer shares the host app's process lifecycle: if iOS suspends LiveContainer while **no audio is playing** (idle), open LiveContainer briefly before starting a new stream, or enable **Keep screen awake** inside CastFree when leaving it waiting for a connection.

### Crackling or Occasional Underruns
- Switch the latency preset from **Ultra-Low (~15 ms)** to **Balanced (~30 ms)** or **Stable (~60 ms)** (or override the buffer target directly in the iPhone app).
- Over Wi-Fi (higher jitter than USB), **Stable (60 ms)** or **Safe (100 ms)** is recommended.
