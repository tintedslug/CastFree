using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CastFree.Protocol;

namespace CastFree.Services;

public sealed record TetherInfo(string AdapterName, string Description, IPAddress LocalAddress, IPAddress SubnetMask, IPAddress Gateway)
{
    public override string ToString() => $"{AdapterName} ({LocalAddress} → {Gateway})";
}

public sealed record ProbeResult(IPAddress Address, string DeviceName);

/// <summary>
/// Finds the iPhone USB-tethering adapter ("Apple Mobile Device Ethernet", 172.20.10.0/28)
/// and confirms the CastFree receiver is listening with a lightweight TCP probe.
/// </summary>
public static class TetherDetector
{
    public static readonly IPAddress DefaultIPhoneAddress = IPAddress.Parse("172.20.10.1");

    public static TetherInfo? Detect()
    {
        TetherInfo? fallback = null;
        foreach (var ni in SafeInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); } catch { continue; }

            bool appleAdapter =
                ni.Description.Contains("Apple Mobile Device Ethernet", StringComparison.OrdinalIgnoreCase) ||
                ni.Description.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
                ni.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase);

            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                bool tetherSubnet = b[0] == 172 && b[1] == 20 && b[2] == 10;
                if (!appleAdapter && !tetherSubnet) continue;
                if (b[0] == 169 && b[1] == 254) continue; // APIPA: DHCP not done yet

                var gateway = props.GatewayAddresses
                    .Select(g => g.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any))
                    ?? (tetherSubnet ? DefaultIPhoneAddress : null);
                if (gateway == null) continue;

                var mask = ua.IPv4Mask ?? IPAddress.Parse("255.255.255.240");
                var info = new TetherInfo(ni.Name, ni.Description, ua.Address, mask, gateway);
                if (appleAdapter) return info; // strongest signal
                fallback ??= info;
            }
        }
        return fallback;
    }

    private static IEnumerable<NetworkInterface> SafeInterfaces()
    {
        try { return NetworkInterface.GetAllNetworkInterfaces(); }
        catch { return Array.Empty<NetworkInterface>(); }
    }

    /// <summary>Sends a "probe" over TCP; the receiver answers "probe_ack" and closes.</summary>
    public static async Task<ProbeResult?> ProbeAsync(IPAddress address, int port, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await client.ConnectAsync(address, port, cts.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            var probe = ControlCodec.Message("probe");
            probe["version"] = Wire.Version;
            await stream.WriteAsync(ControlCodec.Encode(probe), cts.Token).ConfigureAwait(false);

            using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
            string? line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            if (line == null) return null;
            var msg = ControlCodec.Decode(line);
            if (msg?.GetString("type") != "probe_ack") return null;
            return new ProbeResult(address, msg.GetString("device") ?? "iPhone");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Probes the tether gateway first, then every host in the tether subnet.</summary>
    public static async Task<ProbeResult?> FindReceiverAsync(TetherInfo tether, int port, CancellationToken ct)
    {
        var first = await ProbeAsync(tether.Gateway, port, 800, ct).ConfigureAwait(false);
        if (first != null) return first;

        var candidates = SubnetHosts(tether.LocalAddress, tether.SubnetMask)
            .Where(a => !a.Equals(tether.LocalAddress) && !a.Equals(tether.Gateway))
            .Take(62) // never sweep more than a /26
            .ToList();
        if (candidates.Count == 0) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = candidates.Select(a => ProbeAsync(a, port, 800, cts.Token)).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(done);
            var result = await done.ConfigureAwait(false);
            if (result != null)
            {
                cts.Cancel();
                return result;
            }
        }
        return null;
    }

    private static IEnumerable<IPAddress> SubnetHosts(IPAddress local, IPAddress mask)
    {
        uint ip = ToUInt(local);
        uint m = ToUInt(mask);
        if (m == 0 || m == 0xFFFFFFFF) yield break;
        uint network = ip & m;
        uint broadcast = network | ~m;
        for (uint h = network + 1; h < broadcast; h++)
            yield return FromUInt(h);
    }

    private static uint ToUInt(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static IPAddress FromUInt(uint v) =>
        new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
}
