//  WireProtocol.swift
//  Constants and packet parsing for the CastFree v1 protocol (see docs/PROTOCOL.md).

import Foundation

enum Wire {
    static let controlPort: UInt16 = 47800
    static let audioPort: UInt16 = 47801
    static let version = 1

    static let magic0: UInt8 = 0x43 // 'C'
    static let magic1: UInt8 = 0x46 // 'F'
    static let headerSize = 20

    static let formatS16: UInt8 = 0
    static let formatF32: UInt8 = 1
    static let flagFormatMask: UInt8 = 0x03
    static let flagDiscontinuity: UInt8 = 0x80

    /// Seconds without any control traffic before a session is considered dead.
    static let heartbeatTimeout: TimeInterval = 5
}

enum SampleFormat: String {
    case s16
    case f32

    var bytesPerSample: Int { self == .s16 ? 2 : 4 }
    var displayName: String { self == .s16 ? "16-bit PCM" : "32-bit float PCM" }
}

struct AudioPacketHeader {
    let format: UInt8
    let discontinuity: Bool
    let sequence: UInt32
    let timestampMicros: UInt64
    let frameCount: Int
    let channels: Int

    /// Parses a header from a raw datagram. Returns nil for anything malformed.
    static func parse(_ p: UnsafeRawBufferPointer, length: Int) -> AudioPacketHeader? {
        guard length >= Wire.headerSize,
              p[0] == Wire.magic0, p[1] == Wire.magic1,
              p[2] == UInt8(Wire.version) else { return nil }
        let flags = p[3]
        let seq = UInt32(littleEndian: p.loadUnaligned(fromByteOffset: 4, as: UInt32.self))
        let ts = UInt64(littleEndian: p.loadUnaligned(fromByteOffset: 8, as: UInt64.self))
        let frames = Int(UInt16(littleEndian: p.loadUnaligned(fromByteOffset: 16, as: UInt16.self)))
        let channels = Int(p[18])
        let format = flags & Wire.flagFormatMask
        guard channels == 2, format <= Wire.formatF32 else { return nil }
        let bps = format == Wire.formatS16 ? 2 : 4
        guard length - Wire.headerSize >= frames * channels * bps else { return nil }
        return AudioPacketHeader(format: format,
                                 discontinuity: flags & Wire.flagDiscontinuity != 0,
                                 sequence: seq,
                                 timestampMicros: ts,
                                 frameCount: frames,
                                 channels: channels)
    }
}

/// Newline-delimited JSON helpers for the control channel.
enum ControlCodec {
    static func encode(_ object: [String: Any]) -> Data? {
        guard JSONSerialization.isValidJSONObject(object),
              var data = try? JSONSerialization.data(withJSONObject: object) else { return nil }
        data.append(0x0A)
        return data
    }

    static func decode(_ line: Data) -> [String: Any]? {
        guard !line.isEmpty,
              let obj = try? JSONSerialization.jsonObject(with: line),
              let dict = obj as? [String: Any] else { return nil }
        return dict
    }
}

extension Dictionary where Key == String, Value == Any {
    func int(_ key: String) -> Int? {
        if let v = self[key] as? Int { return v }
        if let v = self[key] as? Double { return Int(v) }
        if let v = self[key] as? NSNumber { return v.intValue }
        return nil
    }

    func string(_ key: String) -> String? { self[key] as? String }
}
