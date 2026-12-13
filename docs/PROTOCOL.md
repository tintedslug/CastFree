# CastFree Design & Wire Protocol (v1)

## Roles

| Side | Role | Why |
|------|------|-----|
| iPhone (receiver) | **Server**: TCP `47800` (control) + UDP `47801` (audio) | With USB tethering the iPhone is the hotspot and always owns `172.20.10.1`, so it is a stable target. |
| Windows (sender) | **Client**: connects out to the iPhone | Outbound traffic only, so Windows Firewall normally needs no inbound rule. |

Discovery needs no mDNS or broadcast. iOS 14+ apps need the restricted multicast entitlement to send broadcasts, so the desktop does this instead:

1. It finds the tether adapter: a NIC whose description contains `Apple Mobile Device Ethernet`, or any IPv4 address in `172.20.10.0/28`.
2. It probes the adapter's gateway (`172.20.10.1`) and, if that fails, the other hosts in the subnet, using a TCP `probe` message.

## TCP control channel (port 47800)

The channel carries UTF-8 JSON, one object per line (`\n`-terminated).

| Direction | `type` | Fields |
|-----------|--------|--------|
| PC → iOS | `probe` | — (iOS replies `probe_ack` and closes) |
| iOS → PC | `probe_ack` | `device`, `version` |
| PC → iOS | `hello` | `version`, `name`, `sampleRate`, `channels` (=2), `format` (`s16`/`f32`), `framesPerPacket`, `targetBufferMs` |
| iOS → PC | `welcome` | `version`, `udpPort`, `device` |
| PC → iOS | `start` / `stop` | — |
| PC → iOS | `config` | `targetBufferMs` |
| PC → iOS | `ping` | `t` (sender µs) |
| iOS → PC | `pong` | `t` (echo), `bufferMs`, `targetMs`, `lost`, `received`, `underruns`, `outputLatencyMs` |
| either | `bye` | `reason` |

Heartbeat: the PC sends a `ping` every second. Each side drops the connection after 5 s without hearing from the other. A new `hello` replaces any existing session.

## UDP audio packet (port 47801)

All fields are little-endian.

```
offset size  field
0      2     magic 'C' 'F' (0x43 0x46)
2      1     version = 1
3      1     flags: bits0-1 sample format (0 = s16le, 1 = f32le)
                    bit7    discontinuity (first packet of a stream)
4      4     sequence  uint32 (wraps)
8      8     timestamp uint64, sender monotonic clock in µs
16     2     frameCount uint16 (frames in payload)
18     1     channels (always 2 in v1)
19     1     reserved (0)
20     N     payload: interleaved PCM, N = frameCount * channels * bytesPerSample (≤ 1400)
```

The payload is capped at 1400 bytes so packets don't get IP-fragmented. At 48 kHz stereo:
- s16: 240 frames (5 ms) per packet, about 1.54 Mbit/s
- f32: 175 frames (3.6 ms) per packet, about 3.1 Mbit/s

The sample rate is the Windows mix rate (usually 48 kHz) and is sent in `hello`. iOS's mixer resamples it to the hardware rate, so the PC never resamples. Multichannel sources are downmixed to stereo on the PC.

## Jitter buffer (iOS)

The buffer is a C11 lock-free single-producer/single-consumer ring of Float32 stereo frames (2¹⁷ frames). The UDP thread writes to it. The `AVAudioSourceNode` render callback reads from it without locks, allocations, or Objective-C calls.

- **Prebuffer:** output silence until fill ≥ target (15 / 30 / 60 ms preset, or a value picked on the phone).
- **Drift control:** smooth the fill level and set playback rate = `1 + clamp(k·(fill − target), ±0.5%)`, applied with linear interpolation. This absorbs PC/iPhone clock drift (tens of ppm) inaudibly.
- **Overrun:** if fill > 2·target + 40 ms, skip the oldest frames back to the target.
- **Underrun:** go back to the prebuffer state. This is also how silence is handled: Windows sends nothing while no audio plays, and the phone fades out and waits quietly.
- **Declick:** every jump (underrun, overrun skip, stream start, reset) records the last output sample as a "tail" that decays over about 4 ms, while new audio fades in over about 3 ms.

## Latency presets

| Preset | iOS target buffer | WASAPI buffer | iOS IO buffer |
|--------|-------------------|---------------|---------------|
| Ultra-Low | 15 ms | 20 ms | 5 ms |
| Balanced | 30 ms | 30 ms | 10 ms |
| Stable | 60 ms | 50 ms | 10 ms |
