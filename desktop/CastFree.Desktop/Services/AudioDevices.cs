using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace CastFree.Services;

public sealed record AudioDeviceItem(string Id, string Name)
{
    /// <summary>Empty Id = follow the Windows default playback device.</summary>
    public bool IsSystemDefault => string.IsNullOrEmpty(Id);
    public override string ToString() => Name;
}

/// <summary>Enumerates render endpoints and reports device changes.</summary>
public sealed class AudioDevices : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly NotificationClient _notifications;

    /// <summary>Raised (on a COM thread) when the default render device or the device set changes.</summary>
    public event Action? DevicesChanged;
    public event Action? DefaultDeviceChanged;

    public AudioDevices()
    {
        _notifications = new NotificationClient(this);
        try { _enumerator.RegisterEndpointNotificationCallback(_notifications); }
        catch { /* notifications are a nicety */ }
    }

    public List<AudioDeviceItem> List()
    {
        var items = new List<AudioDeviceItem>();
        string defaultName = "";
        try
        {
            using var def = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultName = def.FriendlyName;
        }
        catch { /* no output devices */ }

        items.Add(new AudioDeviceItem("", string.IsNullOrEmpty(defaultName)
            ? "System default"
            : $"System default ({defaultName})"));

        try
        {
            foreach (var d in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (d) items.Add(new AudioDeviceItem(d.ID, d.FriendlyName));
            }
        }
        catch { }
        return items;
    }

    /// <summary>Resolves an item to a live MMDevice (caller disposes).</summary>
    public MMDevice Resolve(string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            try
            {
                var d = _enumerator.GetDevice(id);
                if (d.State == DeviceState.Active) return d;
                d.Dispose();
            }
            catch { /* fall through to default */ }
        }
        return _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    public void Dispose()
    {
        try { _enumerator.UnregisterEndpointNotificationCallback(_notifications); } catch { }
        _enumerator.Dispose();
    }

    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly AudioDevices _owner;
        public NotificationClient(AudioDevices owner) => _owner = owner;

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _owner.DevicesChanged?.Invoke();
        public void OnDeviceAdded(string pwstrDeviceId) => _owner.DevicesChanged?.Invoke();
        public void OnDeviceRemoved(string deviceId) => _owner.DevicesChanged?.Invoke();

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia)
                _owner.DefaultDeviceChanged?.Invoke();
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
