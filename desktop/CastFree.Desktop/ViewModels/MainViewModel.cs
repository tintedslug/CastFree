using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;
using CastFree.Protocol;
using CastFree.Services;

namespace CastFree.ViewModels;

public enum LinkState
{
    Idle,
    Connecting,
    Connected,   // session up, no audio flowing (nothing playing on the PC)
    Streaming,
    Reconnecting,
    Error,
}

public sealed record Choice<T>(T Value, string Name)
{
    public override string ToString() => Name;
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Dispatcher _ui;
    private readonly AppSettings _settings;
    private readonly AudioDevices _devices;
    private readonly DispatcherTimer _telemetryTimer;

    private StreamSession? _session;
    private CancellationTokenSource? _loopCts;
    private TaskCompletionSource<bool>? _wake;
    private bool _wantConnected;
    private bool _restartPending;
    private bool _suppressRestart;
    private bool _hasTelemetrySample;
    private long _lastBytes;
    private DateTime _lastTelemetry = DateTime.UtcNow;
    private double _bitrateKbps;

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Raised on the UI thread whenever <see cref="State"/> changes.</summary>
    public event Action? StateChanged;

    public ObservableCollection<AudioDeviceItem> Devices { get; } = new();
    public IReadOnlyList<Choice<LatencyPreset>> Presets { get; } =
        Enum.GetValues<LatencyPreset>().Select(p => new Choice<LatencyPreset>(p, p.DisplayName())).ToList();
    public IReadOnlyList<Choice<SampleFormat>> Formats { get; } = new List<Choice<SampleFormat>>
    {
        new(SampleFormat.Pcm16, "PCM 16-bit (~1.5 Mbps)"),
        new(SampleFormat.Float32, "PCM 32-bit float (~3 Mbps)"),
    };

    public MainViewModel(Dispatcher ui)
    {
        _ui = ui;
        _settings = AppSettings.Load();
        _devices = new AudioDevices();

        _ipAddress = _settings.IpAddress;
        _portText = _settings.Port.ToString();
        _autoDetect = _settings.AutoDetect;
        _autoReconnect = _settings.AutoReconnect;
        _connectOnLaunch = _settings.ConnectOnLaunch;
        _closeToTray = _settings.CloseToTray;
        _selectedPreset = Presets.First(p => p.Value == _settings.Preset);
        _selectedFormat = Formats.First(f => f.Value == _settings.Format);

        RefreshDevices();
        _devices.DevicesChanged += () => _ui.BeginInvoke(RefreshDevices);
        _devices.DefaultDeviceChanged += () => _ui.BeginInvoke(OnDefaultDeviceChanged);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        _telemetryTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
                                              (_, _) => UpdateTelemetry(), _ui);
        _telemetryTimer.Start();

        UpdateTetherHint();
        ResetTelemetry();
        SetState(LinkState.Idle, "Not connected", "Connect your iPhone with USB, turn on Personal Hotspot, open CastFree on the phone, then click Connect.");

        if (_connectOnLaunch) _ui.BeginInvoke(Connect);
    }

    // MARK: Bindable settings

    private string _ipAddress;
    public string IpAddress
    {
        get => _ipAddress;
        set { if (Set(ref _ipAddress, value)) { _settings.IpAddress = value.Trim(); _settings.Save(); } }
    }

    private string _portText;
    public string PortText
    {
        get => _portText;
        set
        {
            if (Set(ref _portText, value) && int.TryParse(value, out int p) && p is > 0 and < 65536)
            {
                _settings.Port = p;
                _settings.Save();
            }
        }
    }

    private AudioDeviceItem? _selectedDevice;
    public AudioDeviceItem? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (!Set(ref _selectedDevice, value) || value == null || _suppressRestart) return;
            _settings.DeviceId = value.Id;
            _settings.Save();
            RestartIfActive();
        }
    }

    private Choice<LatencyPreset> _selectedPreset;
    public Choice<LatencyPreset> SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (value == null || !Set(ref _selectedPreset, value)) return;
            _settings.Preset = value.Value;
            _settings.Save();
            RestartIfActive();
        }
    }

    private Choice<SampleFormat> _selectedFormat;
    public Choice<SampleFormat> SelectedFormat
    {
        get => _selectedFormat;
        set
        {
            if (value == null || !Set(ref _selectedFormat, value)) return;
            _settings.Format = value.Value;
            _settings.Save();
            RestartIfActive();
        }
    }

    private bool _autoDetect;
    public bool AutoDetect
    {
        get => _autoDetect;
        set { if (Set(ref _autoDetect, value)) { _settings.AutoDetect = value; _settings.Save(); UpdateTetherHint(); } }
    }

    private bool _autoReconnect;
    public bool AutoReconnect
    {
        get => _autoReconnect;
        set { if (Set(ref _autoReconnect, value)) { _settings.AutoReconnect = value; _settings.Save(); } }
    }

    private bool _connectOnLaunch;
    public bool ConnectOnLaunch
    {
        get => _connectOnLaunch;
        set { if (Set(ref _connectOnLaunch, value)) { _settings.ConnectOnLaunch = value; _settings.Save(); } }
    }

    private bool _closeToTray;
    public bool CloseToTray
    {
        get => _closeToTray;
        set { if (Set(ref _closeToTray, value)) { _settings.CloseToTray = value; _settings.Save(); } }
    }

    // MARK: Bindable status

    private LinkState _state;
    public LinkState State { get => _state; private set => Set(ref _state, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    private string _detailText = "";
    public string DetailText { get => _detailText; private set => Set(ref _detailText, value); }

    private string _tetherText = "";
    public string TetherText { get => _tetherText; private set => Set(ref _tetherText, value); }

    private Brush _statusBrush = Brushes.Gray;
    public Brush StatusBrush { get => _statusBrush; private set => Set(ref _statusBrush, value); }

    private bool _isDetecting;
    public bool IsDetecting
    {
        get => _isDetecting;
        private set
        {
            if (Set(ref _isDetecting, value))
                OnPropertyChanged(nameof(CanDetect));
        }
    }
    public bool CanDetect => !_isDetecting;

    public bool IsActive => _wantConnected;
    public string ConnectButtonText => _wantConnected ? "Disconnect" : "Connect";

    // Telemetry
    private string _tBitrate = "", _tPackets = "", _tLoss = "", _tBuffer = "", _tRtt = "", _tLatency = "", _tSignal = "", _tSource = "";
    public string TBitrate { get => _tBitrate; private set => Set(ref _tBitrate, value); }
    public string TPackets { get => _tPackets; private set => Set(ref _tPackets, value); }
    public string TLoss { get => _tLoss; private set => Set(ref _tLoss, value); }
    public string TBuffer { get => _tBuffer; private set => Set(ref _tBuffer, value); }
    public string TRtt { get => _tRtt; private set => Set(ref _tRtt, value); }
    public string TLatency { get => _tLatency; private set => Set(ref _tLatency, value); }
    public string TSignal { get => _tSignal; private set => Set(ref _tSignal, value); }
    public string TSource { get => _tSource; private set => Set(ref _tSource, value); }

    private double _signalLevel;
    public double SignalLevel { get => _signalLevel; private set => Set(ref _signalLevel, value); }

    // MARK: Commands

    public void ToggleConnect()
    {
        if (_wantConnected) Disconnect();
        else Connect();
    }

    public void Connect()
    {
        if (_wantConnected) return;
        _wantConnected = true;
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(ConnectButtonText));
        StartLoop();
    }

    public void Disconnect()
    {
        _wantConnected = false;
        _restartPending = false;
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(ConnectButtonText));
        _loopCts?.Cancel();
        var s = _session;
        _session = null;
        if (s != null)
        {
            s.Ended -= OnSessionEnded;
            s.Close("user disconnected");
            s.Dispose();
        }
        ResetTelemetry();
        SetState(LinkState.Idle, "Disconnected", "Click Connect to start streaming.");
    }

    public async Task DetectAsync()
    {
        if (IsDetecting) return;
        IsDetecting = true;
        try
        {
            var tether = TetherDetector.Detect();
            if (tether == null)
            {
                TetherText = "No iPhone USB tether found. Plug in the cable, tap \"Trust\", and turn on Personal Hotspot.";
                return;
            }
            TetherText = $"Tether found on {tether.AdapterName} ({tether.LocalAddress}). Looking for CastFree…";
            int port = int.TryParse(PortText, out var p) ? p : Wire.ControlPort;
            var found = await TetherDetector.FindReceiverAsync(tether, port, CancellationToken.None);
            if (found != null)
            {
                IpAddress = found.Address.ToString();
                TetherText = $"✓ CastFree is answering on \"{found.DeviceName}\" at {found.Address} via {tether.AdapterName}.";
            }
            else
            {
                IpAddress = tether.Gateway.ToString();
                TetherText = $"Tether is up ({tether.LocalAddress}), but CastFree isn't answering at {tether.Gateway}:{port}. Open the app on the iPhone.";
            }
        }
        finally
        {
            IsDetecting = false;
        }
    }

    public void RefreshDevices()
    {
        string? keepId = _selectedDevice?.Id ?? _settings.DeviceId;
        _suppressRestart = true;
        try
        {
            Devices.Clear();
            foreach (var d in _devices.List()) Devices.Add(d);
            SelectedDevice = Devices.FirstOrDefault(d => d.Id == keepId) ?? Devices.FirstOrDefault();
        }
        finally
        {
            _suppressRestart = false;
        }
    }

    // MARK: Connection management

    private void RestartIfActive()
    {
        if (!_wantConnected) return;
        if (_session != null)
        {
            _restartPending = true;
            _session.Close("settings changed");
        }
        else
        {
            Wake();
        }
    }

    private void StartLoop()
    {
        _loopCts?.Cancel();
        _loopCts = new CancellationTokenSource();
        _ = ConnectLoopAsync(_loopCts.Token);
    }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        bool first = true;
        while (!ct.IsCancellationRequested && _wantConnected && _session == null)
        {
            SetState(first ? LinkState.Connecting : LinkState.Reconnecting,
                     first ? "Connecting…" : "Reconnecting…", DetailText);

            string why;
            var target = ResolveTarget(out why);
            if (target != null)
            {
                SetState(State, $"{(first ? "Connecting" : "Reconnecting")} to {target}…", DetailText);
                int port = int.TryParse(PortText, out var p) ? p : Wire.ControlPort;
                var options = new SessionOptions(target, port, SelectedDevice?.Id, SelectedPreset.Value, SelectedFormat.Value);
                try
                {
                    var s = await StreamSession.ConnectAsync(options, _devices, ct); // resumes on UI thread
                    if (ct.IsCancellationRequested || !_wantConnected)
                    {
                        s.Close("cancelled");
                        s.Dispose();
                        return;
                    }
                    _session = s;
                    s.Ended += OnSessionEnded;
                    if (s.HasEnded) OnSessionEnded(s, "ended during setup");
                    _hasTelemetrySample = false;
                    _lastBytes = 0;
                    _lastTelemetry = DateTime.UtcNow;
                    TSource = $"{s.CaptureDeviceName} · {s.CaptureFormat}";
                    SetState(LinkState.Connected, $"Connected to {s.ReceiverName}",
                             $"{target}:{port} · {SelectedFormat.Name} · {SelectedPreset.Name}");
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    why = ex.Message;
                }
            }

            if (!AutoReconnect)
            {
                _wantConnected = false;
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(ConnectButtonText));
                SetState(LinkState.Error, "Connection failed", why);
                return;
            }

            first = false;
            SetState(LinkState.Reconnecting, "Waiting for iPhone…", why + "  (retrying automatically)");
            await WaitForRetryAsync(2000, ct);
        }
    }

    private IPAddress? ResolveTarget(out string why)
    {
        why = "";
        if (AutoDetect)
        {
            var tether = TetherDetector.Detect();
            if (tether != null)
            {
                if (IpAddress != tether.Gateway.ToString()) IpAddress = tether.Gateway.ToString();
                TetherText = $"USB tether: {tether.AdapterName} ({tether.LocalAddress}) → iPhone {tether.Gateway}";
                return tether.Gateway;
            }
        }
        if (IPAddress.TryParse(IpAddress.Trim(), out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return ip;

        why = AutoDetect
            ? "No iPhone USB tether found. Plug in the cable and turn on Personal Hotspot."
            : "Enter a valid IPv4 address for the iPhone.";
        return null;
    }

    private async Task WaitForRetryAsync(int ms, CancellationToken ct)
    {
        var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _wake = wake;
        try
        {
            await Task.WhenAny(Task.Delay(ms, ct), wake.Task);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_wake == wake) _wake = null;
        }
    }

    private void Wake() => _wake?.TrySetResult(true);

    private void OnSessionEnded(StreamSession s, string reason)
    {
        _ui.BeginInvoke(() =>
        {
            if (_session != s) return;
            _session = null;
            s.Ended -= OnSessionEnded;
            s.Dispose();
            ResetTelemetry();

            bool restart = _restartPending;
            _restartPending = false;
            if (_wantConnected && (restart || AutoReconnect))
            {
                SetState(LinkState.Reconnecting, restart ? "Applying settings…" : "Connection lost — reconnecting…", reason);
                StartLoop();
            }
            else
            {
                _wantConnected = false;
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(ConnectButtonText));
                SetState(LinkState.Error, "Disconnected", reason);
            }
        });
    }

    private void OnDefaultDeviceChanged()
    {
        RefreshDevices();
        if (SelectedDevice?.IsSystemDefault == true) RestartIfActive();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        _ui.BeginInvoke(() =>
        {
            UpdateTetherHint();
            Wake(); // USB tether plugged back in? retry right away
        });
    }

    private void UpdateTetherHint()
    {
        var t = TetherDetector.Detect();
        if (t != null)
        {
            TetherText = $"USB tether: {t.AdapterName} ({t.LocalAddress}) → iPhone {t.Gateway}";
            if (AutoDetect && _session == null && IpAddress != t.Gateway.ToString())
                IpAddress = t.Gateway.ToString();
        }
        else
        {
            TetherText = AutoDetect
                ? "No USB tether detected. Plug in the iPhone and turn on Personal Hotspot (or enter a Wi-Fi IP)."
                : "Auto-detect is off. Using the IP above.";
        }
    }

    // MARK: Telemetry

    private void UpdateTelemetry()
    {
        var s = _session;
        if (s == null) return;
        var t = s.GetTelemetry();
        var now = DateTime.UtcNow;
        double dt = (now - _lastTelemetry).TotalSeconds;
        if (_hasTelemetrySample && dt > 0)
        {
            long delta = Math.Max(0, t.BytesSent - _lastBytes);
            double kbps = delta * 8.0 / dt / 1000.0;
            _bitrateKbps = _bitrateKbps * 0.4 + kbps * 0.6;
        }
        else
        {
            _bitrateKbps = 0;
        }
        _hasTelemetrySample = true;
        _lastBytes = t.BytesSent;
        _lastTelemetry = now;

        bool flowing = _bitrateKbps > 50;
        TBitrate = flowing ? $"{_bitrateKbps:0} kbps" : "0 kbps (no audio playing)";
        TPackets = t.SendErrors > 0 ? $"{t.PacketsSent:N0} sent · {t.SendErrors:N0} errors" : $"{t.PacketsSent:N0} sent";
        if (t.ReceiverStatsValid)
        {
            long total = t.ReceiverLost + t.ReceiverReceived;
            double pct = total > 0 ? t.ReceiverLost * 100.0 / total : 0;
            TLoss = $"{t.ReceiverLost:N0} lost ({pct:0.00}%) · {t.ReceiverUnderruns:N0} underruns";
            TBuffer = $"{t.ReceiverBufferMs:0} / {t.ReceiverTargetMs} ms (+{t.ReceiverOutputLatencyMs:0} ms output)";
            TRtt = $"{t.RttMs:0.0} ms";
            TLatency = $"~{t.EstimatedLatencyMs:0} ms";
        }
        double peak = t.PeakLevel;
        SignalLevel = peak <= 0 ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1);
        TSignal = peak < 0.0001 ? "Silent" : $"{20 * Math.Log10(peak):0} dBFS";

        var desired = flowing ? LinkState.Streaming : LinkState.Connected;
        if (State != desired && State is LinkState.Connected or LinkState.Streaming)
        {
            SetState(desired, flowing ? $"Streaming to {s.ReceiverName}" : $"Connected to {s.ReceiverName}", DetailText);
        }
    }

    private void ResetTelemetry()
    {
        _hasTelemetrySample = false;
        _bitrateKbps = 0;
        _lastBytes = 0;
        TBitrate = TPackets = TLoss = TBuffer = TRtt = TLatency = TSignal = "—";
        TSource = "—";
        SignalLevel = 0;
    }

    private void SetState(LinkState state, string status, string detail)
    {
        bool changed = State != state;
        State = state;
        StatusText = status;
        DetailText = detail;
        StatusBrush = state switch
        {
            LinkState.Streaming => Frozen(0x16, 0xA3, 0x4A),
            LinkState.Connected => Frozen(0x25, 0x63, 0xEB),
            LinkState.Connecting or LinkState.Reconnecting => Frozen(0xD9, 0x77, 0x06),
            LinkState.Error => Frozen(0xDC, 0x26, 0x26),
            _ => Frozen(0x6B, 0x72, 0x80),
        };
        if (changed) StateChanged?.Invoke();
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // MARK: Plumbing

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _telemetryTimer.Stop();
        Disconnect();
        _devices.Dispose();
    }
}
