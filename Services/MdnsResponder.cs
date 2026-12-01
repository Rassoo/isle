using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Isle.Services;

/// <summary>
/// Answers "where is isle.local?" on the home network (multicast DNS, the way AirPrint and Chromecast are found),
/// so the phone opens http://isle.local instead of a number like 192.168.1.23 — and keeps working when the
/// router hands the PC a different address.
/// </summary>
public sealed class MdnsResponder : IDisposable
{
    public const string Name = "isle.local";
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private UdpClient _udp;
    private readonly IPAddress _ip;
    private CancellationTokenSource _cts;

    public MdnsResponder(IPAddress ip) => _ip = ip;

    public bool Start()
    {
        try
        {
            _udp = new UdpClient { ExclusiveAddressUse = false };
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            _udp.JoinMulticastGroup(Group, _ip);
            _udp.MulticastLoopback = false;
            _cts = new CancellationTokenSource();
            _ = Loop(_cts.Token);
            return true;
        }
        catch { Dispose(); return false; }
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct); } catch { break; }
            try
            {
                if (!AsksForUs(r.Buffer, out ushort id)) continue;
                var answer = Answer(r.RemoteEndPoint.Port == 5353 ? (ushort)0 : id);
                // normal mDNS answers go to everyone; "legacy" one-shot queries get a direct reply
                if (r.RemoteEndPoint.Port == 5353) await _udp.SendAsync(answer, answer.Length, new IPEndPoint(Group, 5353));
                else await _udp.SendAsync(answer, answer.Length, r.RemoteEndPoint);
            }
            catch { }
        }
    }

    private static bool AsksForUs(byte[] b, out ushort id)
    {
        id = 0;
        if (b.Length < 12) return false;
        id = (ushort)(b[0] << 8 | b[1]);
        if ((b[2] & 0x80) != 0) return false;                    // a response, not a question
        int qd = b[4] << 8 | b[5], o = 12;
        for (int q = 0; q < qd && o < b.Length; q++)
        {
            var name = ReadName(b, ref o);
            if (o + 4 > b.Length) return false;
            int type = b[o] << 8 | b[o + 1];
            o += 4;
            if (string.Equals(name, Name, StringComparison.OrdinalIgnoreCase) && type is 1 or 255) return true;
        }
        return false;
    }

    private static string ReadName(byte[] b, ref int o)
    {
        var sb = new StringBuilder();
        int jumps = 0, end = -1;
        while (o < b.Length && b[o] != 0)
        {
            if ((b[o] & 0xC0) == 0xC0)
            {
                if (end < 0) end = o + 2;
                o = (b[o] & 0x3F) << 8 | b[o + 1];
                if (++jumps > 10) break;
                continue;
            }
            int len = b[o++];
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(b, o, Math.Min(len, b.Length - o)));
            o += len;
        }
        o = end >= 0 ? end : o + 1;
        return sb.ToString();
    }

    private byte[] Answer(ushort id)
    {
        var m = new List<byte> { (byte)(id >> 8), (byte)id, 0x84, 0x00, 0, 0, 0, 1, 0, 0, 0, 0 };
        foreach (var label in Name.Split('.')) { m.Add((byte)label.Length); m.AddRange(Encoding.ASCII.GetBytes(label)); }
        m.Add(0);
        m.AddRange(new byte[] { 0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4 });   // A, IN + cache-flush, TTL 120, 4 bytes
        m.AddRange(_ip.GetAddressBytes());
        return m.ToArray();
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Dispose(); } catch { }
        _udp = null;
    }
}
