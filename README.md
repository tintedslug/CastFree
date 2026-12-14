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

Theres a lot more to write but I'm not gonna. Figure it out yourself, this is a personal project so I wont be much of support.
