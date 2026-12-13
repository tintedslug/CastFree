//  ControlServer.swift
//  TCP control-channel server (BSD sockets, one thread per connection).
//  Messages are newline-delimited JSON; see docs/PROTOCOL.md.

import Darwin
import Foundation

final class ControlClient {
    let id = UUID()
    let peerIP: String
    private let fd: Int32
    private let lock = NSLock()
    private var closed = false

    init(fd: Int32, peerIP: String) {
        self.fd = fd
        self.peerIP = peerIP
    }

    /// Thread-safe, blocking write of one JSON line. Returns false if the socket is dead.
    @discardableResult
    func send(_ message: [String: Any]) -> Bool {
        guard let data = ControlCodec.encode(message) else { return false }
        lock.lock(); defer { lock.unlock() }
        if closed { return false }
        return data.withUnsafeBytes { raw -> Bool in
            guard let base = raw.baseAddress else { return false }
            var offset = 0
            while offset < raw.count {
                let n = Darwin.send(fd, base + offset, raw.count - offset, 0)
                if n < 0 {
                    if errno == EINTR { continue }
                    return false
                }
                offset += n
            }
            return true
        }
    }

    /// Wakes the reader thread, which then closes the descriptor.
    func close() {
        lock.lock(); defer { lock.unlock() }
        if closed { return }
        closed = true
        shutdown(fd, SHUT_RDWR)
    }

    var isClosed: Bool {
        lock.lock(); defer { lock.unlock() }
        return closed
    }
}

protocol ControlServerDelegate: AnyObject {
    /// Called on the connection's reader thread.
    func controlServer(_ server: ControlServer, client: ControlClient, didReceive message: [String: Any])
    /// Called on the connection's reader thread after the socket is gone.
    func controlServer(_ server: ControlServer, clientDidDisconnect client: ControlClient)
}

final class ControlServer {
    weak var delegate: ControlServerDelegate?
    let port: UInt16

    private let lock = NSLock()
    private var running = false
    private var generation = 0
    private var listenFD: Int32 = -1
    private(set) var lastError: String?

    init(port: UInt16) { self.port = port }

    deinit { stop() }

    func start() {
        lock.lock()
        if running { lock.unlock(); return }
        running = true
        generation += 1
        let gen = generation
        lock.unlock()

        let t = Thread { [weak self] in self?.acceptLoop(generation: gen) }
        t.name = "CastFree.ControlServer"
        t.qualityOfService = .userInitiated
        t.start()
    }

    func stop() {
        lock.lock()
        running = false
        generation += 1
        let s = listenFD
        listenFD = -1
        lock.unlock()
        if s >= 0 { shutdown(s, SHUT_RDWR) }
    }

    private func isCurrent(_ gen: Int) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return running && generation == gen
    }

    private func setError(_ message: String?) {
        lock.lock(); lastError = message; lock.unlock()
    }

    // MARK: Listening socket

    private func makeListenSocket() -> Int32 {
        let s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        guard s >= 0 else {
            setError("TCP socket() failed: \(String(cString: strerror(errno)))")
            return -1
        }
        var yes: Int32 = 1
        setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = in_addr_t(0) // INADDR_ANY: reachable on USB tether, Wi-Fi, etc.
        let rc = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(s, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard rc == 0, listen(s, 8) == 0 else {
            setError("TCP bind/listen(:\(port)) failed: \(String(cString: strerror(errno)))")
            Darwin.close(s)
            return -1
        }
        setError(nil)
        return s
    }

    private func acceptLoop(generation gen: Int) {
        while isCurrent(gen) {
            let s = makeListenSocket()
            if s < 0 {
                Thread.sleep(forTimeInterval: 1.0)
                continue
            }
            lock.lock()
            if generation == gen { listenFD = s }
            lock.unlock()

            // Serve until the socket breaks (e.g. reclaimed by iOS after suspension) or we stop.
            while isCurrent(gen) {
                var pfd = pollfd(fd: s, events: Int16(POLLIN), revents: 0)
                let pr = poll(&pfd, 1, 500)
                if pr == 0 { continue }
                if pr < 0 {
                    if errno == EINTR { continue }
                    break
                }
                if (pfd.revents & Int16(POLLERR | POLLHUP | POLLNVAL)) != 0 { break }

                var peer = sockaddr_in()
                var len = socklen_t(MemoryLayout<sockaddr_in>.size)
                let c = withUnsafeMutablePointer(to: &peer) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { accept(s, $0, &len) }
                }
                if c < 0 {
                    if errno == EINTR || errno == EAGAIN || errno == ECONNABORTED { continue }
                    break
                }
                spawnClient(fd: c, peer: peer)
            }

            lock.lock()
            if listenFD == s { listenFD = -1 }
            lock.unlock()
            Darwin.close(s)
            if isCurrent(gen) { Thread.sleep(forTimeInterval: 0.5) } // rebind after failure
        }
    }

    // MARK: Connections

    private func spawnClient(fd: Int32, peer: sockaddr_in) {
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &yes, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_KEEPALIVE, &yes, socklen_t(MemoryLayout<Int32>.size))

        let client = ControlClient(fd: fd, peerIP: NetworkInfo.ipString(peer))
        let t = Thread { [weak self] in
            self?.readLoop(client: client, fd: fd)
            Darwin.close(fd)
            if let self = self { self.delegate?.controlServer(self, clientDidDisconnect: client) }
        }
        t.name = "CastFree.ControlClient"
        t.qualityOfService = .userInitiated
        t.start()
    }

    private func readLoop(client: ControlClient, fd: Int32) {
        var pending = Data()
        var chunk = [UInt8](repeating: 0, count: 4096)
        var lastHeard = ProcessInfo.processInfo.systemUptime

        while !client.isClosed {
            var pfd = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
            let pr = poll(&pfd, 1, 500)
            let now = ProcessInfo.processInfo.systemUptime
            if pr == 0 {
                if now - lastHeard > Wire.heartbeatTimeout { break } // dead peer
                continue
            }
            if pr < 0 {
                if errno == EINTR { continue }
                break
            }
            let n = chunk.withUnsafeMutableBytes { recv(fd, $0.baseAddress, $0.count, 0) }
            if n <= 0 {
                if n < 0 && (errno == EINTR || errno == EAGAIN) { continue }
                break // orderly close or error
            }
            lastHeard = now
            pending.append(contentsOf: chunk[0..<n])

            while let nl = pending.firstIndex(of: 0x0A) {
                let line = pending.subdata(in: pending.startIndex..<nl)
                pending.removeSubrange(pending.startIndex...nl)
                if let msg = ControlCodec.decode(line) {
                    delegate?.controlServer(self, client: client, didReceive: msg)
                }
            }
            if pending.count > 64 * 1024 { break } // garbage / abuse
        }
        client.close()
    }
}
