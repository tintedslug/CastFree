//  UDPReceiver.swift
//  Dedicated high-priority thread receiving audio datagrams via BSD sockets and
//  feeding the lock-free jitter buffer.

import Darwin
import Foundation

struct UDPStats {
    var packetsReceived: UInt64 = 0
    var packetsLost: UInt64 = 0
    var packetsLate: UInt64 = 0
    var bytesReceived: UInt64 = 0
    var lastPacketTime: TimeInterval = 0
    var lastFormat: UInt8 = 0
}

final class UDPReceiver {
    private let jitter: OpaquePointer
    private let port: UInt16
    private let lock = NSLock()

    // Guarded by `lock`.
    private var running = false
    private var generation = 0
    private var fd: Int32 = -1
    private var stats = UDPStats()
    private var allowedSource: in_addr_t? = nil
    private var expectedSeq: UInt32? = nil

    /// Called (on the receive thread) when the first packet of a stream or a
    /// discontinuity arrives. Must be cheap.
    var onStreamActivity: (() -> Void)?

    init(jitterBuffer: OpaquePointer, port: UInt16) {
        self.jitter = jitterBuffer
        self.port = port
    }

    deinit { stop() }

    /// Only accept datagrams from this IPv4 address (the PC that did the TCP handshake).
    func setAllowedSource(_ ip: String?) {
        lock.lock(); defer { lock.unlock() }
        if let ip = ip {
            var addr = in_addr()
            allowedSource = inet_pton(AF_INET, ip, &addr) == 1 ? addr.s_addr : nil
        } else {
            allowedSource = nil
        }
        expectedSeq = nil
    }

    func resetStats() {
        lock.lock(); defer { lock.unlock() }
        stats = UDPStats()
        expectedSeq = nil
    }

    func snapshot() -> UDPStats {
        lock.lock(); defer { lock.unlock() }
        return stats
    }

    @discardableResult
    func start() -> String? {
        lock.lock()
        if running { lock.unlock(); return nil }
        lock.unlock()

        let s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard s >= 0 else { return "UDP socket() failed: \(String(cString: strerror(errno)))" }

        var yes: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(s, SOL_SOCKET, SO_REUSEPORT, &yes, socklen_t(MemoryLayout<Int32>.size))
        var rcvBuf: Int32 = 1 << 20
        setsockopt(s, SOL_SOCKET, SO_RCVBUF, &rcvBuf, socklen_t(MemoryLayout<Int32>.size))
        var tv = timeval(tv_sec: 0, tv_usec: 250_000)
        setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        // Low-delay DSCP (EF) hint; harmless if ignored.
        var tos: Int32 = 0xB8
        setsockopt(s, IPPROTO_IP, IP_TOS, &tos, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = in_addr_t(0) // INADDR_ANY
        let rc = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard rc == 0 else {
            let msg = "UDP bind(:\(port)) failed: \(String(cString: strerror(errno)))"
            close(s)
            return msg
        }

        lock.lock()
        generation += 1
        let gen = generation
        fd = s
        running = true
        lock.unlock()

        let t = Thread { [weak self] in
            self?.receiveLoop(socket: s, generation: gen)
            close(s) // the thread owns the socket, so the fd can't be reused under it
        }
        t.name = "CastFree.UDPReceiver"
        t.qualityOfService = .userInteractive
        t.stackSize = 1 << 20
        t.start()
        return nil
    }

    func stop() {
        lock.lock()
        let wasRunning = running
        running = false
        generation += 1
        let s = fd
        fd = -1
        lock.unlock()
        // Wake the blocked recvfrom; the receive thread closes the fd on exit.
        if wasRunning, s >= 0 { shutdown(s, SHUT_RDWR) }
    }

    private func isCurrent(_ gen: Int) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return running && generation == gen
    }

    private func receiveLoop(socket s: Int32, generation gen: Int) {
        let capacity = 2048
        let buffer = UnsafeMutableRawPointer.allocate(byteCount: capacity, alignment: 16)
        defer { buffer.deallocate() }
        var from = sockaddr_in()
        var fromLen = socklen_t(MemoryLayout<sockaddr_in>.size)

        while isCurrent(gen) {
            fromLen = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &from) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    recvfrom(s, buffer, capacity, 0, $0, &fromLen)
                }
            }
            if n <= 0 { continue } // timeout, EINTR, or socket closed (loop condition exits)
            handleDatagram(buffer, length: n, from: from)
        }
    }

    private func handleDatagram(_ buffer: UnsafeMutableRawPointer, length: Int, from: sockaddr_in) {
        let raw = UnsafeRawBufferPointer(start: buffer, count: length)
        guard let header = AudioPacketHeader.parse(raw, length: length) else { return }

        lock.lock()
        if let allowed = allowedSource, allowed != from.sin_addr.s_addr {
            lock.unlock()
            return
        }
        // Sequence tracking (wrap-safe via signed distance).
        var accept = true
        if header.discontinuity || expectedSeq == nil {
            expectedSeq = header.sequence &+ 1
        } else if let expected = expectedSeq {
            let delta = Int32(bitPattern: header.sequence &- expected)
            if delta == 0 {
                expectedSeq = expected &+ 1
            } else if delta > 0 {
                if delta < 10_000 {
                    stats.packetsLost += UInt64(delta)
                }
                expectedSeq = header.sequence &+ 1
            } else {
                // Late / duplicate packet: its slot already played or was skipped.
                stats.packetsLate += 1
                accept = false
            }
        }
        if accept {
            stats.packetsReceived += 1
            stats.bytesReceived += UInt64(length)
            stats.lastPacketTime = ProcessInfo.processInfo.systemUptime
            stats.lastFormat = header.format
        }
        lock.unlock()

        guard accept else { return }
        let payload = UnsafeRawPointer(buffer.advanced(by: Wire.headerSize))
        let frames = UInt32(header.frameCount)
        if header.discontinuity {
            onStreamActivity?()
        }
        if header.format == Wire.formatF32 {
            cfjb_write_f32(jitter, payload, frames)
        } else {
            cfjb_write_s16(jitter, payload, frames)
        }
    }
}
