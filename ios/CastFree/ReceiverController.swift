//  ReceiverController.swift
//  Glues the control server, UDP receiver, jitter buffer and audio output
//  together and publishes state for the SwiftUI views. Main-thread owned.

import Foundation
import UIKit

enum ConnectionState {
    case waiting, connected, streaming

    var title: String {
        switch self {
        case .waiting: return "Waiting for PC"
        case .connected: return "Connected"
        case .streaming: return "Streaming"
        }
    }
}

enum LatencyChoice: Int, CaseIterable, Identifiable {
    case followPC = 0
    case ms15 = 15
    case ms30 = 30
    case ms60 = 60
    case ms100 = 100
    case ms200 = 200

    var id: Int { rawValue }

    var title: String {
        switch self {
        case .followPC: return "Follow PC preset"
        case .ms15: return "Ultra-Low (15 ms)"
        case .ms30: return "Balanced (30 ms)"
        case .ms60: return "Stable (60 ms)"
        case .ms100: return "Safe (100 ms)"
        case .ms200: return "Max (200 ms)"
        }
    }
}

final class ReceiverController: ObservableObject {
    // MARK: Published state
    @Published private(set) var state: ConnectionState = .waiting
    @Published private(set) var peerIP: String?
    @Published private(set) var peerName: String?
    @Published private(set) var streamSampleRate: Int = 0
    @Published private(set) var streamFormat: SampleFormat = .s16
    @Published private(set) var bufferMs: Double = 0
    @Published private(set) var targetMs: Int = 30
    @Published private(set) var bufferFill: Double = 0   // 0...1 relative to 2x target
    @Published private(set) var packetsReceived: UInt64 = 0
    @Published private(set) var packetsLost: UInt64 = 0
    @Published private(set) var lossPercent: Double = 0
    @Published private(set) var bitrateKbps: Double = 0
    @Published private(set) var underruns: UInt64 = 0
    @Published private(set) var driftPpm: Int = 0
    @Published private(set) var outputLatencyMs: Double = 0
    @Published private(set) var route: String = ""
    @Published private(set) var localAddresses: [LocalAddress] = []
    @Published private(set) var errorMessage: String?

    // MARK: User settings (persisted in UserDefaults, which LiveContainer remaps per app)
    @Published var volume: Double { didSet { playback.volume = Float(volume); save() } }
    @Published var muted: Bool { didSet { playback.muted = muted; save() } }
    @Published var latencyChoice: LatencyChoice { didSet { applyTarget(); save() } }
    @Published var keepAwake: Bool { didSet { applyKeepAwake(); save() } }
    @Published var mixWithOthers: Bool { didSet { playback.mixWithOthers = mixWithOthers; save() } }

    var controlPort: UInt16 { Wire.controlPort }
    var audioPort: UInt16 { Wire.audioPort }

    // MARK: Internals
    private let jitter: OpaquePointer
    private let udp: UDPReceiver
    private let server: ControlServer
    private let playback: AudioPlayback
    private let sendQueue = DispatchQueue(label: "CastFree.control.send")
    private var activeClient: ControlClient?
    private var pcTargetMs = 30
    private var timer: Timer?
    private var lastBytes: UInt64 = 0
    private var lastTick: TimeInterval = 0
    private var lastAddressRefresh: TimeInterval = 0

    private let defaults = UserDefaults.standard

    init() {
        signal(SIGPIPE, SIG_IGN) // never die on a write to a closed socket

        guard let jb = cfjb_create(1 << 17) else { fatalError("Jitter buffer allocation failed") }
        jitter = jb
        udp = UDPReceiver(jitterBuffer: jb, port: Wire.audioPort)
        server = ControlServer(port: Wire.controlPort)
        playback = AudioPlayback(jitter: jb)

        let d = UserDefaults.standard
        d.register(defaults: [
            "volume": 1.0, "muted": false, "latencyChoice": LatencyChoice.followPC.rawValue,
            "keepAwake": false, "mixWithOthers": false,
        ])
        volume = d.double(forKey: "volume")
        muted = d.bool(forKey: "muted")
        latencyChoice = LatencyChoice(rawValue: d.integer(forKey: "latencyChoice")) ?? .followPC
        keepAwake = d.bool(forKey: "keepAwake")
        mixWithOthers = d.bool(forKey: "mixWithOthers")

        playback.volume = Float(volume)
        playback.muted = muted
        playback.mixWithOthers = mixWithOthers

        server.delegate = self
        start()
    }

    deinit {
        timer?.invalidate()
        server.stop()
        udp.stop()
        playback.stop()
        cfjb_destroy(jitter)
    }

    // MARK: Lifecycle

    private func start() {
        cfjb_set_sample_rate(jitter, 48_000)
        applyTarget()
        playback.start()
        if let err = udp.start() { errorMessage = err }
        server.start()
        applyKeepAwake()
        refreshAddresses()

        timer = Timer.scheduledTimer(withTimeInterval: 0.25, repeats: true) { [weak self] _ in self?.tick() }
        timer?.tolerance = 0.05
    }

    func appBecameActive() {
        refreshAddresses()
        playback.ensureRunning()
        applyKeepAwake()
    }

    private func save() {
        defaults.set(volume, forKey: "volume")
        defaults.set(muted, forKey: "muted")
        defaults.set(latencyChoice.rawValue, forKey: "latencyChoice")
        defaults.set(keepAwake, forKey: "keepAwake")
        defaults.set(mixWithOthers, forKey: "mixWithOthers")
    }

    private func applyKeepAwake() {
        UIApplication.shared.isIdleTimerDisabled = keepAwake
    }

    private func applyTarget() {
        let ms = latencyChoice == .followPC ? pcTargetMs : latencyChoice.rawValue
        targetMs = ms
        let rate = playback.streamSampleRate
        cfjb_set_target_frames(jitter, UInt32(Double(ms) * rate / 1000.0))
        playback.setIOBufferDuration(ms <= 15 ? 0.005 : 0.01)
    }

    func refreshAddresses() {
        localAddresses = NetworkInfo.localIPv4Addresses()
        lastAddressRefresh = ProcessInfo.processInfo.systemUptime
    }

    // MARK: Periodic stats

    private func tick() {
        let now = ProcessInfo.processInfo.systemUptime
        let u = udp.snapshot()
        var j = CFJitterStats()
        cfjb_get_stats(jitter, &j)

        let rate = Double(max(j.sampleRate, 1))
        bufferMs = Double(j.fillFrames) * 1000.0 / rate
        bufferFill = min(1.0, Double(j.fillFrames) / Double(max(j.targetFrames, 1) * 2))
        underruns = j.underruns
        driftPpm = Int(j.ratioPpm)
        packetsReceived = u.packetsReceived
        packetsLost = u.packetsLost
        let total = Double(u.packetsReceived + u.packetsLost)
        lossPercent = total > 0 ? Double(u.packetsLost) * 100.0 / total : 0
        if u.packetsReceived > 0 {
            streamFormat = u.lastFormat == Wire.formatF32 ? .f32 : .s16
        }

        if lastTick > 0, now > lastTick {
            let delta = u.bytesReceived >= lastBytes ? u.bytesReceived - lastBytes : 0
            let kbps = Double(delta) * 8.0 / (now - lastTick) / 1000.0
            bitrateKbps = bitrateKbps * 0.5 + kbps * 0.5
        }
        lastBytes = u.bytesReceived
        lastTick = now

        if activeClient == nil {
            state = .waiting
        } else {
            state = (u.lastPacketTime > 0 && now - u.lastPacketTime < 0.5) ? .streaming : .connected
        }

        outputLatencyMs = playback.outputLatency * 1000.0
        route = playback.routeDescription
        errorMessage = server.lastError ?? playback.lastError
        if now - lastAddressRefresh > 3 { refreshAddresses() }
        playback.ensureRunning()
    }

    // MARK: Control messages (main thread)

    private func send(_ client: ControlClient, _ message: [String: Any]) {
        sendQueue.async { client.send(message) }
    }

    private func handle(_ msg: [String: Any], from client: ControlClient) {
        guard let type = msg.string("type") else { return }
        switch type {
        case "probe":
            let name = UIDevice.current.name
            sendQueue.async {
                client.send(["type": "probe_ack", "version": Wire.version, "device": name])
                client.close()
            }

        case "hello":
            if let old = activeClient, old !== client {
                let oldClient = old
                sendQueue.async {
                    oldClient.send(["type": "bye", "reason": "replaced by another sender"])
                    oldClient.close()
                }
            }
            activeClient = client
            peerIP = client.peerIP
            peerName = msg.string("name")

            let rate = msg.int("sampleRate") ?? 48_000
            streamSampleRate = rate
            streamFormat = SampleFormat(rawValue: msg.string("format") ?? "s16") ?? .s16
            pcTargetMs = max(5, min(500, msg.int("targetBufferMs") ?? 30))

            playback.setStreamSampleRate(Double(rate))
            cfjb_set_sample_rate(jitter, UInt32(rate)) // also flushes
            applyTarget()
            udp.setAllowedSource(client.peerIP)
            udp.resetStats()
            lastBytes = 0
            state = .connected

            send(client, [
                "type": "welcome",
                "version": Wire.version,
                "udpPort": Int(Wire.audioPort),
                "device": UIDevice.current.name,
                "outputSampleRate": Int(playback.streamSampleRate),
            ])

        case "ping":
            guard client === activeClient else { return }
            var j = CFJitterStats()
            cfjb_get_stats(jitter, &j)
            let u = udp.snapshot()
            let rate = Double(max(j.sampleRate, 1))
            send(client, [
                "type": "pong",
                "t": msg["t"] ?? 0,
                "bufferMs": Double(j.fillFrames) * 1000.0 / rate,
                "targetMs": targetMs,
                "lost": u.packetsLost,
                "received": u.packetsReceived,
                "underruns": j.underruns,
                "outputLatencyMs": playback.outputLatency * 1000.0,
            ])

        case "config":
            guard client === activeClient else { return }
            if let t = msg.int("targetBufferMs") {
                pcTargetMs = max(5, min(500, t))
                applyTarget()
            }

        case "start", "stop":
            guard client === activeClient else { return }
            cfjb_request_reset(jitter)

        case "bye":
            client.close()

        default:
            break
        }
    }

    private func clientGone(_ client: ControlClient) {
        guard client === activeClient else { return }
        activeClient = nil
        peerIP = nil
        peerName = nil
        udp.setAllowedSource(nil)
        cfjb_request_reset(jitter)
        state = .waiting
    }
}

extension ReceiverController: ControlServerDelegate {
    func controlServer(_ server: ControlServer, client: ControlClient, didReceive message: [String: Any]) {
        DispatchQueue.main.async { [weak self] in self?.handle(message, from: client) }
    }

    func controlServer(_ server: ControlServer, clientDidDisconnect client: ControlClient) {
        DispatchQueue.main.async { [weak self] in self?.clientGone(client) }
    }
}
