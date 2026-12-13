using System;
using System.IO;
using System.Text.Json;
using CastFree.Protocol;

namespace CastFree.Services;

public sealed class AppSettings
{
    public string IpAddress { get; set; } = "172.20.10.1";
    public int Port { get; set; } = Wire.ControlPort;
    public string DeviceId { get; set; } = "";
    public LatencyPreset Preset { get; set; } = LatencyPreset.Balanced;
    public SampleFormat Format { get; set; } = SampleFormat.Pcm16;
    public bool AutoDetect { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool ConnectOnLaunch { get; set; } = false;
    public bool CloseToTray { get; set; } = true;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CastFree", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { /* corrupt file: start fresh */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* non-fatal */ }
    }
}
