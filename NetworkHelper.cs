using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace XdpUdpSender;

public sealed record AdapterInfo(
    uint IfIndex,
    string Name,
    string Description,
    IPAddress IpAddress,
    IPAddress SubnetMask,
    IPAddress? Gateway,
    byte[] MacAddress);

public static class NetworkHelper
{
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint physicalAddrLen);

    public static List<AdapterInfo> GetIpv4Adapters()
    {
        var result = new List<AdapterInfo>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            var ipProps = nic.GetIPProperties();
            var v4Props = ipProps.GetIPv4Properties();

            uint ifIndex = 0;
            if (OperatingSystem.IsLinux())
                ifIndex = LinuxXdp.if_nametoindex(nic.Name);
            if (ifIndex == 0 && v4Props is not null)
                ifIndex = (uint)v4Props.Index;
            if (ifIndex == 0)
                continue;

            var mac = nic.GetPhysicalAddress().GetAddressBytes();
            if (mac.Length != 6)
                continue;

            IPAddress? gateway = ipProps.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));

            foreach (var unicast in ipProps.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                result.Add(new AdapterInfo(
                    ifIndex,
                    nic.Name,
                    nic.Description,
                    unicast.Address,
                    unicast.IPv4Mask ?? IPAddress.Parse("255.255.255.0"),
                    gateway,
                    mac));
                break;
            }
        }

        return result;
    }

    public static bool IsSameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        uint m = ToHostUInt32(mask);
        return (ToHostUInt32(a) & m) == (ToHostUInt32(b) & m);
    }

    public static AdapterInfo? FindAdapterForTarget(List<AdapterInfo> adapters, IPAddress dstIp)
    {
        foreach (var a in adapters)
        {
            if (IsSameSubnet(a.IpAddress, dstIp, a.SubnetMask))
                return a;
        }
        return adapters.FirstOrDefault(a => a.Gateway is not null) ?? adapters.FirstOrDefault();
    }

    public static (byte[] Mac, IPAddress NextHop) ResolveNextHopMac(AdapterInfo adapter, IPAddress dstIp)
    {
        IPAddress nextHop = IsSameSubnet(adapter.IpAddress, dstIp, adapter.SubnetMask)
            ? dstIp
            : (adapter.Gateway ?? dstIp);

        byte[] mac = ResolveMacViaArp(nextHop, adapter.IpAddress, adapter.Name);
        return (mac, nextHop);
    }

    public static byte[] ResolveMacViaArp(IPAddress dstIp, IPAddress srcIp, string ifName)
    {
        if (OperatingSystem.IsWindows())
        {
            uint dst = BitConverter.ToUInt32(dstIp.GetAddressBytes(), 0);
            uint src = BitConverter.ToUInt32(srcIp.GetAddressBytes(), 0);
            byte[] mac = new byte[6];
            uint len = (uint)mac.Length;

            int err = SendARP(dst, src, mac, ref len);
            if (err != 0 || len != 6)
            {
                throw new InvalidOperationException(
                    $"SendARP failed for {dstIp} (Win32 error {err}). " +
                    $"Make sure {dstIp} is reachable on the local subnet, or specify --dst-mac manually.");
            }
            return mac;
        }

        if (OperatingSystem.IsLinux())
        {
            return ResolveMacLinux(dstIp, ifName);
        }

        throw new PlatformNotSupportedException("ARP resolution is only supported on Windows and Linux. Specify --dst-mac manually.");
    }

    private static byte[] ResolveMacLinux(IPAddress dstIp, string ifName)
    {
        string target = dstIp.ToString();

        byte[]? mac = TryReadProcNetArp(target, ifName);
        if (mac is not null)
            return mac;

        // Trigger kernel ARP resolution with a single 1-byte UDP probe
        try
        {
            using var probe = new UdpClient();
            probe.Send(new byte[] { 0 }, 1, new IPEndPoint(dstIp, 9));
        }
        catch
        {
            // Ignore send errors; we only wanted the kernel to emit an ARP request
        }

        for (int attempt = 0; attempt < 10; attempt++)
        {
            Thread.Sleep(50);
            mac = TryReadProcNetArp(target, ifName);
            if (mac is not null)
                return mac;
        }

        throw new InvalidOperationException(
            $"Could not resolve MAC for {dstIp} in /proc/net/arp on {ifName}. " +
            $"Ping {dstIp} first or pass --dst-mac <aa:bb:cc:dd:ee:ff> manually (required for off-subnet/gateway targets).");
    }

    private static byte[]? TryReadProcNetArp(string targetIp, string ifName)
    {
        if (!File.Exists("/proc/net/arp"))
            return null;

        byte[]? fallback = null;
        foreach (string line in File.ReadLines("/proc/net/arp").Skip(1))
        {
            var cols = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 6)
                continue;
            if (!cols[0].Equals(targetIp, StringComparison.Ordinal))
                continue;
            if (cols[3].Equals("00:00:00:00:00:00", StringComparison.Ordinal))
                continue;

            byte[] parsed = ParseMac(cols[3]);
            if (cols[5].Equals(ifName, StringComparison.Ordinal))
                return parsed;
            fallback ??= parsed;
        }
        return fallback;
    }

    public static byte[] ParseMac(string value)
    {
        var parts = value.Split(':', '-');
        if (parts.Length != 6)
            throw new ArgumentException($"Invalid MAC address '{value}'. Expected format: aa:bb:cc:dd:ee:ff");

        byte[] mac = new byte[6];
        for (int i = 0; i < 6; i++)
            mac[i] = Convert.ToByte(parts[i], 16);
        return mac;
    }

    public static string FormatMac(byte[] mac)
        => string.Join(":", mac.Select(b => b.ToString("x2")));

    /// <summary>
    /// Builds a raw Ethernet + IPv4 + UDP frame matching mausezahn's UDP output.
    /// </summary>
    public static byte[] BuildUdpFrame(
        byte[] srcMac,
        byte[] dstMac,
        IPAddress srcIp,
        IPAddress dstIp,
        ushort srcPort,
        ushort dstPort,
        int payloadLen,
        bool padToMinEthernetFrame)
    {
        int rawLen = 14 + 20 + 8 + payloadLen;
        int frameLen = padToMinEthernetFrame ? Math.Max(rawLen, 60) : rawLen;
        byte[] buf = new byte[frameLen];

        // Ethernet header (14 bytes)
        dstMac.CopyTo(buf, 0);
        srcMac.CopyTo(buf, 6);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 0x0800); // IPv4

        // IPv4 header (20 bytes)
        buf[14] = 0x45; // Version 4, IHL 5
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), (ushort)(20 + 8 + payloadLen));
        buf[22] = 64;   // TTL
        buf[23] = 17;   // Protocol = UDP
        srcIp.GetAddressBytes().CopyTo(buf, 26);
        dstIp.GetAddressBytes().CopyTo(buf, 30);

        // IPv4 header checksum
        uint sum = 0;
        for (int i = 14; i < 34; i += 2)
            sum += BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(i, 2));
        while ((sum >> 16) != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), (ushort)~sum);

        // UDP header (8 bytes; checksum 0 is valid/optional for IPv4 UDP)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(34, 2), srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), dstPort);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(38, 2), (ushort)(8 + payloadLen));

        // Payload bytes
        for (int i = 0; i < payloadLen; i++)
            buf[42 + i] = 0x41; // 'A'

        return buf;
    }

    private static uint ToHostUInt32(IPAddress ip)
        => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
}
