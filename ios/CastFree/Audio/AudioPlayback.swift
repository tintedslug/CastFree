//  AudioPlayback.swift
//  AVAudioSession + AVAudioEngine output. An AVAudioSourceNode pulls straight
//  from the C jitter buffer on the real-time thread; the main mixer resamples
//  the stream rate to the hardware rate and applies volume.

import AVFoundation

final class AudioPlayback {
    private let jitter: OpaquePointer
    private var engine = AVAudioEngine()
    private var sourceNode: AVAudioSourceNode?
    private var configObserver: NSObjectProtocol?
    private var lastRestartAttempt: TimeInterval = 0

    private(set) var streamSampleRate: Double = 48_000
    private(set) var isInterrupted = false
    private(set) var lastError: String?

    var volume: Float = 1.0 { didSet { applyVolume() } }
    var muted = false { didSet { applyVolume() } }
    var mixWithOthers = false {
        didSet { if mixWithOthers != oldValue { configureSession(); ensureRunning(force: true) } }
    }
    private var ioBufferDuration: TimeInterval = 0.01

    var isRunning: Bool { engine.isRunning }

    /// Hardware output latency plus one IO buffer (what the jitter buffer can't see).
    var outputLatency: TimeInterval {
        let s = AVAudioSession.sharedInstance()
        return s.outputLatency + s.ioBufferDuration
    }

    var routeDescription: String {
        let outputs = AVAudioSession.sharedInstance().currentRoute.outputs
        return outputs.map { $0.portName }.joined(separator: ", ")
    }

    init(jitter: OpaquePointer) {
        self.jitter = jitter
        let nc = NotificationCenter.default
        nc.addObserver(self, selector: #selector(handleInterruption(_:)),
                       name: AVAudioSession.interruptionNotification, object: nil)
        nc.addObserver(self, selector: #selector(handleRouteChange(_:)),
                       name: AVAudioSession.routeChangeNotification, object: nil)
        nc.addObserver(self, selector: #selector(handleMediaServicesReset(_:)),
                       name: AVAudioSession.mediaServicesWereResetNotification, object: nil)
        observeEngineConfiguration()
    }

    deinit {
        NotificationCenter.default.removeObserver(self)
        if let o = configObserver { NotificationCenter.default.removeObserver(o) }
    }

    // MARK: Session

    private func configureSession() {
        let session = AVAudioSession.sharedInstance()
        do {
            try session.setCategory(.playback, mode: .default,
                                    options: mixWithOthers ? [.mixWithOthers] : [])
            try? session.setPreferredSampleRate(48_000)
            try? session.setPreferredIOBufferDuration(ioBufferDuration)
            try session.setActive(true)
            lastError = nil
        } catch {
            lastError = "Audio session: \(error.localizedDescription)"
        }
    }

    func setIOBufferDuration(_ seconds: TimeInterval) {
        guard abs(seconds - ioBufferDuration) > 0.0001 else { return }
        ioBufferDuration = seconds
        try? AVAudioSession.sharedInstance().setPreferredIOBufferDuration(seconds)
    }

    // MARK: Engine graph

    private func observeEngineConfiguration() {
        if let o = configObserver { NotificationCenter.default.removeObserver(o) }
        configObserver = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main
        ) { [weak self] _ in
            // The engine stops itself on hardware/route reconfiguration.
            self?.ensureRunning(force: true)
        }
    }

    private func buildGraph() {
        if let node = sourceNode {
            engine.disconnectNodeOutput(node)
            engine.detach(node)
            sourceNode = nil
        }
        guard let format = AVAudioFormat(standardFormatWithSampleRate: streamSampleRate, channels: 2) else {
            lastError = "Unsupported sample rate \(streamSampleRate)"
            return
        }
        let jb = jitter
        let node = AVAudioSourceNode(format: format) { _, _, frameCount, ablPointer -> OSStatus in
            // Real-time thread: no locks, no allocation, no Swift/ObjC runtime calls.
            let abl = UnsafeMutableAudioBufferListPointer(ablPointer)
            guard abl.count >= 2,
                  let left = abl[0].mData?.assumingMemoryBound(to: Float.self),
                  let right = abl[1].mData?.assumingMemoryBound(to: Float.self) else {
                return noErr
            }
            cfjb_render(jb, left, right, frameCount)
            return noErr
        }
        engine.attach(node)
        engine.connect(node, to: engine.mainMixerNode, format: format)
        sourceNode = node
        applyVolume()
    }

    private func applyVolume() {
        engine.mainMixerNode.outputVolume = muted ? 0 : max(0, min(1, volume))
    }

    /// Activates the session and starts the engine. Safe to call repeatedly.
    func start() {
        configureSession()
        if sourceNode == nil { buildGraph() }
        startEngine()
    }

    func stop() {
        engine.stop()
    }

    private func startEngine() {
        guard !engine.isRunning else { return }
        do {
            engine.prepare()
            try engine.start()
            lastError = nil
        } catch {
            lastError = "Audio engine: \(error.localizedDescription)"
        }
    }

    /// Rebuilds the source node if the PC's sample rate changed.
    func setStreamSampleRate(_ rate: Double) {
        guard rate >= 8_000, rate <= 384_000, rate != streamSampleRate || sourceNode == nil else { return }
        streamSampleRate = rate
        let wasRunning = engine.isRunning
        engine.stop()
        buildGraph()
        if wasRunning || !isInterrupted { start() }
    }

    /// Restarts the engine if something (route change, interruption, reset) stopped it.
    func ensureRunning(force: Bool = false) {
        guard !isInterrupted else { return }
        let now = ProcessInfo.processInfo.systemUptime
        if engine.isRunning && !force { return }
        if !force && now - lastRestartAttempt < 2 { return }
        lastRestartAttempt = now
        if force {
            // Reconnect so the graph picks up the new hardware format.
            engine.stop()
            buildGraph()
        }
        start()
    }

    // MARK: Notifications

    @objc private func handleInterruption(_ note: Notification) {
        guard let raw = note.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt,
              let type = AVAudioSession.InterruptionType(rawValue: raw) else { return }
        DispatchQueue.main.async {
            switch type {
            case .began:
                // Phone call, Siri, alarm... the system has paused us.
                self.isInterrupted = true
                cfjb_request_reset(self.jitter)
            case .ended:
                self.isInterrupted = false
                // A streaming receiver should always come back, regardless of .shouldResume.
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) {
                    cfjb_request_reset(self.jitter)
                    self.ensureRunning(force: true)
                }
            @unknown default:
                break
            }
        }
    }

    @objc private func handleRouteChange(_ note: Notification) {
        // Headphones/AirPods/speaker switches. Keep playing on the new route
        // (CastFree is a live sink, so pausing on unplug isn't wanted).
        DispatchQueue.main.async {
            cfjb_request_reset(self.jitter) // re-prebuffer so the new route's latency settles cleanly
            if !self.engine.isRunning { self.ensureRunning(force: true) }
        }
    }

    @objc private func handleMediaServicesReset(_ note: Notification) {
        DispatchQueue.main.async {
            // All audio objects are invalid; start from scratch.
            self.sourceNode = nil
            self.engine = AVAudioEngine()
            self.observeEngineConfiguration()
            self.isInterrupted = false
            self.start()
        }
    }
}
