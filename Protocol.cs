using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RMRemote;

/// <summary>Wire protocol constants. Everything is little-endian (BinaryWriter default).</summary>
static class Proto
{
    public const int Port = 47070;

    // Handshake status bytes (host -> viewer)
    public const byte Ready = 0, WrongPassword = 1, Locked = 2, Busy = 3, Accepted = 0;

    // Host -> viewer
    public const byte MsgFrame = 1;

    // Viewer -> host
    public const byte MsgMouseMove = 10, MsgMouseDown = 11, MsgMouseUp = 12, MsgWheel = 13;
    public const byte MsgKeyDown = 20, MsgKeyUp = 21;
    public const byte MsgAck = 30;

    // Both directions
    public const byte MsgClipboard = 40;   // int length + UTF-8 text
    // Host -> viewer
    public const byte MsgNotice = 41;      // int length + UTF-8 text (warnings shown in the viewer)
    public const int MaxClipboardBytes = 1 << 20;
}

static class Auth
{
    public static string NewPassword() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// <summary>Challenge-response: the password itself never goes over the wire.</summary>
    public static byte[] Response(string password, byte[] nonce)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(password ?? ""));
        return h.ComputeHash(nonce);
    }

    public static bool Verify(string password, byte[] nonce, byte[] response) =>
        response != null && response.Length == 32 &&
        CryptographicOperations.FixedTimeEquals(Response(password, nonce), response);
}

/// <summary>
/// The access ID is the PC's IP address written as a number, so no server is needed.
///   8 digits  = Tailscale address 100.x.y.z (stable, works anywhere, even behind CGNAT)
///   10 digits = any IPv4 address (LAN or public)
/// A plain IP like 192.168.1.20 can also be typed directly.
/// </summary>
static class IdCodec
{
    public static bool IsTailscale(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && b[1] >= 64 && b[1] <= 127;
    }

    public static string Encode(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (IsTailscale(ip))
            return ((b[1] << 16) | (b[2] << 8) | b[3]).ToString("D8");
        uint v = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        return v.ToString("D10");
    }

    public static string Pretty(string id) => id.Length switch
    {
        8 => $"{id[..4]} {id[4..]}",
        10 => $"{id[..1]} {id.Substring(1, 3)} {id.Substring(4, 3)} {id[7..]}",
        _ => id
    };

    public static bool TryDecode(string input, out IPAddress ip)
    {
        ip = null;
        var s = (input ?? "").Replace(" ", "").Replace("-", "").Trim();
        if (s.Contains('.'))
            return IPAddress.TryParse(s, out ip) && ip.AddressFamily == AddressFamily.InterNetwork;
        if (s.Length == 0 || !s.All(char.IsDigit)) return false;

        if (s.Length == 8)
        {
            int v = int.Parse(s);
            if (v > 0xFFFFFF) return false;
            ip = new IPAddress(new byte[] { 100, (byte)(v >> 16), (byte)(v >> 8), (byte)v });
            return IsTailscale(ip);
        }
        if (s.Length == 10)
        {
            ulong v = ulong.Parse(s);
            if (v > uint.MaxValue) return false;
            ip = new IPAddress(new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
            return true;
        }
        return false;
    }

    /// <summary>Returns (Tailscale IP or null, best LAN IP or null).</summary>
    public static (IPAddress tailscale, IPAddress lan) LocalAddresses()
    {
        IPAddress ts = null, lanWithGateway = null, lanAny = null;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = ni.GetIPProperties();
            bool hasGateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var ua in props.UnicastAddresses)
            {
                var a = ua.Address;
                if (a.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a)) continue;
                if (a.GetAddressBytes()[0] == 169) continue; // APIPA, no network
                if (IsTailscale(a)) { ts ??= a; continue; }
                if (hasGateway) lanWithGateway ??= a; else lanAny ??= a;
            }
        }
        return (ts, lanWithGateway ?? lanAny);
    }
}

static class StreamExt
{
    public static byte[] ReadExact(this BinaryReader br, int n)
    {
        var buf = br.ReadBytes(n);
        if (buf.Length != n) throw new EndOfStreamException();
        return buf;
    }
}
