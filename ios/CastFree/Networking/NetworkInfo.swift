//  NetworkInfo.swift
//  Enumerates local IPv4 addresses so the user can see which IP to target.

import Darwin
import Foundation

struct LocalAddress: Identifiable, Hashable {
    let interface: String
    let address: String

    var id: String { interface + "|" + address }

    /// iOS Personal Hotspot (USB / Wi-Fi / Bluetooth) uses 172.20.10.0/28 with the phone at .1.
    var isUSBTether: Bool { address.hasPrefix("172.20.10.") }

    var label: String {
        if isUSBTether { return "Personal Hotspot / USB tether" }
        if interface.hasPrefix("en0") { return "Wi-Fi" }
        if interface.hasPrefix("bridge") { return "Hotspot bridge" }
        if interface.hasPrefix("pdp_ip") { return "Cellular" }
        if interface.hasPrefix("en") { return "Ethernet" }
        return interface
    }
}

enum NetworkInfo {
    static func localIPv4Addresses() -> [LocalAddress] {
        var result: [LocalAddress] = []
        var ifaddrPtr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrPtr) == 0, let first = ifaddrPtr else { return [] }
        defer { freeifaddrs(ifaddrPtr) }

        var cursor: UnsafeMutablePointer<ifaddrs>? = first
        while let ifa = cursor {
            defer { cursor = ifa.pointee.ifa_next }
            let flags = Int32(ifa.pointee.ifa_flags)
            guard (flags & IFF_UP) != 0, (flags & IFF_LOOPBACK) == 0,
                  let sa = ifa.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET) else { continue }

            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            let rc = getnameinfo(sa, socklen_t(sa.pointee.sa_len), &host, socklen_t(host.count),
                                 nil, 0, NI_NUMERICHOST)
            guard rc == 0 else { continue }
            let name = String(cString: ifa.pointee.ifa_name)
            let addr = String(cString: host)
            if addr.hasPrefix("169.254.") { continue } // link-local noise
            result.append(LocalAddress(interface: name, address: addr))
        }
        // Tether address first, then by interface name.
        return Array(Set(result)).sorted {
            if $0.isUSBTether != $1.isUSBTether { return $0.isUSBTether }
            return $0.interface < $1.interface
        }
    }

    /// Formats a sockaddr_in as dotted-quad.
    static func ipString(_ addr: sockaddr_in) -> String {
        var a = addr.sin_addr
        var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        inet_ntop(AF_INET, &a, &buf, socklen_t(INET_ADDRSTRLEN))
        return String(cString: buf)
    }
}
