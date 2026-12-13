using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CastFree.Services;

/// <summary>
/// WASAPI loopback capture of a render device with a configurable (small) buffer.
/// NAudio's stock WasapiLoopbackCapture hardcodes a 100 ms buffer and therefore
/// polls every ~50 ms; we subclass WasapiCapture to poll every few ms instead.
/// </summary>
internal sealed class LowLatencyLoopbackCapture : WasapiCapture
{
    public LowLatencyLoopbackCapture(MMDevice device, int bufferMs)
        : base(device, false, bufferMs) { }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}

/// <summary>
/// Captures system audio and delivers it as interleaved stereo float32 frames,
/// down-mixing multichannel layouts and converting integer formats as needed.
/// </summary>
public sealed class LoopbackCapture : IDisposable
{
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly LowLatencyLoopbackCapture _capture;
    private readonly MMDevice _device;
    private readonly int _channels;
    private readonly int _bitsPerSample;
    private readonly bool _isFloat;
    private readonly int _blockAlign;
    private float[] _stereo = new float[4096];
    private bool _threadTuned;

    /// <summary>Stereo float frames (buffer is reused; consume synchronously).</summary>
    public event Action<float[], int>? FramesCaptured;
    public event Action<Exception?>? Stopped;

    public int SampleRate { get; }
    public string DeviceName { get; }
    public string SourceFormatDescription { get; }

    public LoopbackCapture(MMDevice device, int bufferMs)
    {
        _device = device;
        DeviceName = device.FriendlyName;
        _capture = new LowLatencyLoopbackCapture(device, bufferMs);

        var wf = _capture.WaveFormat;
        SampleRate = wf.SampleRate;
        _channels = wf.Channels;
        _bitsPerSample = wf.BitsPerSample;
        _blockAlign = wf.BlockAlign;
        _isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat ||
                   (wf is WaveFormatExtensible ext && ext.SubFormat == SubtypeIeeeFloat);
        bool isPcm = wf.Encoding == WaveFormatEncoding.Pcm ||
                     (wf is WaveFormatExtensible ext2 && ext2.SubFormat == SubtypePcm);
        if (!_isFloat && !isPcm)
            throw new NotSupportedException($"Unsupported mix format: {wf}");
        if (_isFloat && _bitsPerSample != 32)
            throw new NotSupportedException($"Unsupported float width: {_bitsPerSample}");
        if (!_isFloat && _bitsPerSample is not (16 or 24 or 32))
            throw new NotSupportedException($"Unsupported PCM width: {_bitsPerSample}");

        SourceFormatDescription = $"{SampleRate} Hz · {_channels} ch · {(_isFloat ? "float" : "int")}{_bitsPerSample}";

        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += (_, e) => Stopped?.Invoke(e.Exception);
    }

    public void Start() => _capture.StartRecording();

    public void Stop()
    {
        try { _capture.StopRecording(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _capture.DataAvailable -= OnDataAvailable;
        try { _capture.Dispose(); } catch { }
        _device.Dispose();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_threadTuned)
        {
            _threadTuned = true;
            TuneCaptureThread();
        }

        int frames = e.BytesRecorded / _blockAlign;
        if (frames <= 0) return;
        if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];

        var src = e.Buffer.AsSpan(0, frames * _blockAlign);
        var dst = _stereo.AsSpan(0, frames * 2);

        if (_isFloat && _channels == 2)
        {
            MemoryMarshal.Cast<byte, float>(src).CopyTo(dst);
        }
        else
        {
            int bytesPerSample = _bitsPerSample / 8;
            for (int f = 0; f < frames; f++)
            {
                var frame = src.Slice(f * _blockAlign, _blockAlign);
                float l = Read(frame, 0, bytesPerSample);
                float r = _channels > 1 ? Read(frame, 1, bytesPerSample) : l;
                if (_channels >= 3)
                {
                    // ITU-style fold-down: FL FR C [LFE] [BL BR] [SL SR]
                    const float k = 0.7071f;
                    float c = Read(frame, 2, bytesPerSample) * k;
                    l += c;
                    r += c;
                    if (_channels >= 6)
                    {
                        l += Read(frame, 4, bytesPerSample) * k;
                        r += Read(frame, 5, bytesPerSample) * k;
                    }
                    if (_channels >= 8)
                    {
                        l += Read(frame, 6, bytesPerSample) * k;
                        r += Read(frame, 7, bytesPerSample) * k;
                    }
                }
                dst[f * 2] = l;
                dst[f * 2 + 1] = r;
            }
        }

        FramesCaptured?.Invoke(_stereo, frames);
    }

    private float Read(ReadOnlySpan<byte> frame, int channel, int bytesPerSample)
    {
        int o = channel * bytesPerSample;
        if (_isFloat) return BitConverter.ToSingle(frame.Slice(o, 4));
        return bytesPerSample switch
        {
            2 => BitConverter.ToInt16(frame.Slice(o, 2)) / 32768f,
            3 => ((frame[o] << 8 | frame[o + 1] << 16 | frame[o + 2] << 24) >> 8) / 8388608f,
            _ => BitConverter.ToInt32(frame.Slice(o, 4)) / 2147483648f,
        };
    }

    // Promote NAudio's capture thread: MMCSS "Pro Audio" + high priority.
    private static void TuneCaptureThread()
    {
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            uint taskIndex = 0;
            AvSetMmThreadCharacteristics("Pro Audio", ref taskIndex);
        }
        catch { /* best effort */ }
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, EntryPoint = "AvSetMmThreadCharacteristicsW")]
    private static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);
}
