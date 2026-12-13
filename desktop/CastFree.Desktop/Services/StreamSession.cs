using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CastFree.Protocol;

namespace CastFree.Services;

public sealed record SessionOptions(
    IPAddress Address,
    int Port,
    string? DeviceId,
    LatencyPreset Preset,
    SampleFormat Format);

public sealed record TelemetrySnapshot(
    long PacketsSent,
    long BytesSent,
    long SendErrors,
    double RttMs,
    double ReceiverBufferMs,
    int ReceiverTargetMs,
    long ReceiverLost,
    long ReceiverReceived,
    long ReceiverUnderruns,
    double ReceiverOutputLatencyMs,
    float PeakLevel,
    double EstimatedLatencyMs,
    bool ReceiverStatsValid);

/// <summary>
/// One connection lifetime: TCP handshake + heartbeat, WASAPI capture, UDP packetizer.
/// Raises <see cref="Ended"/> exactly once when anything fails or Close() is called.
/// </summary>
public sealed class StreamSession : IDisposable
{
    private static readonly double TicksToMicros = 1_000_000.0 / Stopwatch.Frequency;

    private readonly SessionOptions _options;
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;
    private readonly Socket _udp;
    private readonly LoopbackCapture _capture;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sendLock = new();
    private readonly object _statsLock = new();

    private readonly int _framesPerPacket;
    private readonly byte[] _packet = new byte[Wire.HeaderSize + Wire.MaxPayload];
    private uint _sequence;
    private bool _firstPacket = true;

    private long _packetsSent, _bytesSent, _sendErrors;
    private long _lastHeardTicks;
    private int _ended;
    private float _peak;

    // Receiver stats (guarded by _statsLock).
    private double _rttMs, _rxBufferMs, _rxOutputLatencyMs;
    private int _rxTargetMs;
    private long _rxLost, _rxReceived, _rxUnderruns;
    private bool _rxValid;

    public event Action<StreamSession, string>? Ended;

    public string ReceiverName { get; }
    public string CaptureDeviceName => _capture.DeviceName;
    public string CaptureFormat => _capture.SourceFormatDescription;
    public int SampleRate => _capture.SampleRate;
    public SessionOptions Options => _options;
    public bool HasEnded => Volatile.Read(ref _ended) != 0;

    private StreamSession(SessionOptions options, TcpClient tcp, StreamReader reader, Socket udp,
                          LoopbackCapture capture, string receiverName)
    {
        _options = options;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _reader = reader;
        _udp = udp;
        _capture = capture;
        ReceiverName = receiverName;

        int bytesPerFrame = Wire.Channels * options.Format.BytesPerSample();
        int fiveMs = Math.Max(32, capture.SampleRate / 200);
        _framesPerPacket = Math.Min(fiveMs, Wire.MaxPayload / bytesPerFrame);
        _lastHeardTicks = Stopwatch.GetTimestamp();
    }

    private static ulong NowMicros() => (ulong)(Stopwatch.GetTimestamp() * TicksToMicros);

    // MARK: Connect / handshake

    public static async Task<StreamSession> ConnectAsync(SessionOptions options, AudioDevices devices, CancellationToken ct)
    {
        LoopbackCapture? capture = null;
        TcpClient? tcp = null;
        Socket? udp = null;
        try
        {
            // Open the capture first: the handshake advertises its sample rate.
            capture = new LoopbackCapture(devices.Resolve(options.DeviceId), options.Preset.CaptureBufferMs());

            tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(3000);
                try
                {
                    await tcp.ConnectAsync(options.Address, options.Port, connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException($"No answer from {options.Address}:{options.Port}. Is CastFree open on the iPhone?");
                }
                catch (SocketException ex)
                {
                    throw new IOException($"Can't reach {options.Address}:{options.Port} ({ex.SocketErrorCode}). Is CastFree open on the iPhone?");
                }
            }

            var stream = tcp.GetStream();
            var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);

            int bytesPerFrame = Wire.Channels * options.Format.BytesPerSample();
            var hello = ControlCodec.Message("hello");
            hello["version"] = Wire.Version;
            hello["name"] = Environment.MachineName;
            hello["sampleRate"] = capture.SampleRate;
            hello["channels"] = Wire.Channels;
            hello["format"] = options.Format.WireName();
            hello["framesPerPacket"] = Math.Min(Math.Max(32, capture.SampleRate / 200), Wire.MaxPayload / bytesPerFrame);
            hello["targetBufferMs"] = options.Preset.TargetBufferMs();
            var helloBytes = ControlCodec.Encode(hello);
            await stream.WriteAsync(helloBytes, ct).ConfigureAwait(false);

            JsonObject? welcome = null;
            using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hsCts.CancelAfter(3000);
                while (welcome == null)
                {
                    string? line;
                    try { line = await reader.ReadLineAsync(hsCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException("The iPhone accepted the connection but never answered the handshake.");
                    }
                    if (line == null) throw new IOException("The iPhone closed the connection during the handshake.");
                    var msg = ControlCodec.Decode(line);
                    var type = msg?.GetString("type");
                    if (type == "welcome") welcome = msg;
                    else if (type == "bye") throw new IOException("Receiver refused: " + (msg!.GetString("reason") ?? "unknown"));
                }
            }

            int udpPort = (int)(welcome.GetDouble("udpPort") ?? Wire.AudioPort);
            udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                SendBufferSize = 1 << 20,
            };
            try { udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xB8); } catch { }
            udp.Connect(new IPEndPoint(options.Address, udpPort));

            var session = new StreamSession(options, tcp, reader, udp, capture,
                                            welcome.GetString("device") ?? "iPhone");
            session.Begin();
            return session;
        }
        catch
        {
            capture?.Dispose();
            udp?.Dispose();
            tcp?.Dispose();
            throw;
        }
    }

    private void Begin()
    {
        _capture.FramesCaptured += OnFramesCaptured;
        _capture.Stopped += ex =>
        {
            if (ex != null) End("Audio device stopped: " + ex.Message);
        };
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(HeartbeatLoopAsync);
        SendControl(ControlCodec.Message("start"));
        _capture.Start();
    }

    // MARK: Audio path (runs on the WASAPI capture thread)

    private void OnFramesCaptured(float[] stereo, int frames)
    {
        if (Volatile.Read(ref _ended) != 0) return;

        float peak = 0;
        for (int i = 0; i < frames * 2; i++)
        {
            float a = MathF.Abs(stereo[i]);
            if (a > peak) peak = a;
        }
        if (peak > _peak) _peak = peak;

        // Send everything we have right away (a short last packet costs nothing
        // and avoids holding samples back until the next capture callback).
        int offset = 0;
        while (offset < frames)
        {
            int count = Math.Min(_framesPerPacket, frames - offset);
            SendPacket(stereo, offset, count);
            offset += count;
        }
    }

    private void SendPacket(float[] stereo, int startFrame, int frames)
    {
        var span = _packet.AsSpan();
        byte flags = _options.Format.WireFlag();
        if (_firstPacket)
        {
            flags |= Wire.FlagDiscontinuity;
            _firstPacket = false;
        }
        Wire.WriteHeader(span, flags, _sequence++, NowMicros(), (ushort)frames);

        var src = stereo.AsSpan(startFrame * 2, frames * 2);
        var payload = span.Slice(Wire.HeaderSize);
        int payloadBytes;
        if (_options.Format == SampleFormat.Float32)
        {
            payloadBytes = frames * 2 * 4;
            MemoryMarshal.Cast<float, byte>(src).CopyTo(payload);
        }
        else
        {
            payloadBytes = frames * 2 * 2;
            for (int i = 0; i < src.Length; i++)
            {
                float s = src[i] * 32767f;
                if (s > 32767f) s = 32767f;
                else if (s < -32768f) s = -32768f;
                BinaryPrimitives.WriteInt16LittleEndian(payload.Slice(i * 2, 2), (short)MathF.Round(s));
            }
        }

        int length = Wire.HeaderSize + payloadBytes;
        try
        {
            _udp.Send(_packet, 0, length, SocketFlags.None);
            Interlocked.Increment(ref _packetsSent);
            Interlocked.Add(ref _bytesSent, length);
        }
        catch (Exception)
        {
            // Typically ICMP "port unreachable" bounced back while the app restarts.
            Interlocked.Increment(ref _sendErrors);
        }
    }

    // MARK: Control channel

    private bool SendControl(object message)
    {
        var bytes = ControlCodec.Encode(message);
        try
        {
            lock (_sendLock) _stream.Write(bytes, 0, bytes.Length);
            return true;
        }
        catch (Exception ex)
        {
            End("Connection lost: " + ex.Message);
            return false;
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line == null)
                {
                    End("The iPhone closed the connection.");
                    return;
                }
                Interlocked.Exchange(ref _lastHeardTicks, Stopwatch.GetTimestamp());
                var msg = ControlCodec.Decode(line);
                switch (msg?.GetString("type"))
                {
                    case "pong":
                        HandlePong(msg!);
                        break;
                    case "bye":
                        End("The iPhone ended the session: " + (msg!.GetString("reason") ?? "bye"));
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            End("Connection lost: " + ex.Message);
        }
    }

    private void HandlePong(JsonObject msg)
    {
        double now = NowMicros();
        double sent = msg.GetDouble("t") ?? now;
        lock (_statsLock)
        {
            _rttMs = Math.Max(0, (now - sent) / 1000.0);
            _rxBufferMs = msg.GetDouble("bufferMs") ?? 0;
            _rxTargetMs = (int)(msg.GetDouble("targetMs") ?? 0);
            _rxLost = (long)(msg.GetDouble("lost") ?? 0);
            _rxReceived = (long)(msg.GetDouble("received") ?? 0);
            _rxUnderruns = (long)(msg.GetDouble("underruns") ?? 0);
            _rxOutputLatencyMs = msg.GetDouble("outputLatencyMs") ?? 0;
            _rxValid = true;
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(1000, _cts.Token).ConfigureAwait(false);
                var ping = ControlCodec.Message("ping");
                ping["t"] = NowMicros();
                if (!SendControl(ping)) return;

                long last = Interlocked.Read(ref _lastHeardTicks);
                double silentSec = (Stopwatch.GetTimestamp() - last) / (double)Stopwatch.Frequency;
                if (silentSec > 5)
                {
                    End("The iPhone stopped responding (USB unplugged or app closed?).");
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // MARK: Telemetry

    public TelemetrySnapshot GetTelemetry()
    {
        float peak = _peak;
        _peak = 0;
        lock (_statsLock)
        {
            double captureMs = _options.Preset.CaptureBufferMs() / 2.0;
            double est = captureMs + _rttMs / 2 + _rxBufferMs + _rxOutputLatencyMs;
            return new TelemetrySnapshot(
                Interlocked.Read(ref _packetsSent),
                Interlocked.Read(ref _bytesSent),
                Interlocked.Read(ref _sendErrors),
                _rttMs, _rxBufferMs, _rxTargetMs, _rxLost, _rxReceived, _rxUnderruns,
                _rxOutputLatencyMs, peak, est, _rxValid);
        }
    }

    // MARK: Shutdown

    public void Close(string reason = "user") => End(reason, notifyPeer: true);

    private void End(string reason, bool notifyPeer = false)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        _cts.Cancel();
        _capture.FramesCaptured -= OnFramesCaptured;
        _capture.Stop();
        if (notifyPeer)
        {
            try
            {
                var bye = ControlCodec.Message("bye");
                bye["reason"] = reason;
                var bytes = ControlCodec.Encode(bye);
                lock (_sendLock) _stream.Write(bytes, 0, bytes.Length);
            }
            catch { }
        }
        try { _tcp.Close(); } catch { }
        try { _udp.Close(); } catch { }
        ThreadPool.QueueUserWorkItem(_ => Ended?.Invoke(this, reason));
    }

    public void Dispose()
    {
        End("disposed", notifyPeer: true);
        _capture.Dispose();
        _reader.Dispose();
        _tcp.Dispose();
        _udp.Dispose();
        _cts.Dispose();
    }
}
