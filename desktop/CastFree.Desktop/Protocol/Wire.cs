using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CastFree.Protocol;

/// <summary>CastFree v1 wire constants. See docs/PROTOCOL.md.</summary>
public static class Wire
{
    public const int ControlPort = 47800;
    public const int AudioPort = 47801;
    public const int Version = 1;

    public const byte Magic0 = 0x43; // 'C'
    public const byte Magic1 = 0x46; // 'F'
    public const int HeaderSize = 20;
    public const int MaxPayload = 1400; // keeps datagrams below a 1500-byte MTU

    public const byte FormatS16 = 0;
    public const byte FormatF32 = 1;
    public const byte FlagDiscontinuity = 0x80;

    public const int Channels = 2;

    /// <summary>Writes the 20-byte little-endian audio header.</summary>
    public static void WriteHeader(Span<byte> dst, byte flags, uint sequence, ulong timestampMicros, ushort frames)
    {
        dst[0] = Magic0;
        dst[1] = Magic1;
        dst[2] = Version;
        dst[3] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(8, 8), timestampMicros);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(16, 2), frames);
        dst[18] = Channels;
        dst[19] = 0;
    }
}

public enum SampleFormat
{
    Pcm16,
    Float32,
}

public static class SampleFormatExtensions
{
    public static int BytesPerSample(this SampleFormat f) => f == SampleFormat.Pcm16 ? 2 : 4;
    public static string WireName(this SampleFormat f) => f == SampleFormat.Pcm16 ? "s16" : "f32";
    public static byte WireFlag(this SampleFormat f) => f == SampleFormat.Pcm16 ? Wire.FormatS16 : Wire.FormatF32;
}

public enum LatencyPreset
{
    UltraLow,
    Balanced,
    Stable,
}

public static class LatencyPresetExtensions
{
    /// <summary>Target depth of the iPhone jitter buffer.</summary>
    public static int TargetBufferMs(this LatencyPreset p) => p switch
    {
        LatencyPreset.UltraLow => 15,
        LatencyPreset.Balanced => 30,
        _ => 60,
    };

    /// <summary>WASAPI loopback buffer length (the capture thread polls at half of it).</summary>
    public static int CaptureBufferMs(this LatencyPreset p) => p switch
    {
        LatencyPreset.UltraLow => 20,
        LatencyPreset.Balanced => 30,
        _ => 50,
    };

    public static string DisplayName(this LatencyPreset p) => p switch
    {
        LatencyPreset.UltraLow => "Ultra-Low (~15 ms)",
        LatencyPreset.Balanced => "Balanced (~30 ms)",
        _ => "Stable (~60 ms)",
    };
}

/// <summary>Newline-delimited JSON framing for the TCP control channel.</summary>
public static class ControlCodec
{
    public static byte[] Encode(object message)
    {
        string json = JsonSerializer.Serialize(message);
        return Encoding.UTF8.GetBytes(json + "\n");
    }

    public static JsonObject? Decode(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? GetString(this JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static double? GetDouble(this JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var n) || n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        return null;
    }

    public static Dictionary<string, object> Message(string type) => new() { ["type"] = type };
}
