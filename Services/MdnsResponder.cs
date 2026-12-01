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
            _udp.MulticastLoopback = true;     // the PC itself can find isle.local too (and it can be tested here)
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
                Seen++;
                if (!AsksForUs(r.Buffer, out ushort id, out bool unicast, out int qtype)) continue;
                Asked++;
                LastAsker = r.RemoteEndPoint.Address.ToString();
                bool legacy = r.RemoteEndPoint.Port != 5353;
                if (legacy && qtype == 28) continue;            // one-shot "IPv6 address?" — we only have an IPv4 one
                var answer = Answer(legacy ? id : (ushort)0, legacy);
                // normal mDNS answers go to everyone; "legacy" one-shot queries and "answer me directly" (QU) ones get a direct reply
                if (r.RemoteEndPoint.Port == 5353) await _udp.SendAsync(answer, answer.Length, new IPEndPoint(Group, 5353));
                if (r.RemoteEndPoint.Port != 5353 || unicast) await _udp.SendAsync(answer, answer.Length, r.RemoteEndPoint);
            }
            catch { }
        }
    }

    public int Seen { get; private set; }
    public int Asked { get; private set; }
    public string LastAsker { get; private set; }

    private static bool AsksForUs(byte[] b, out ushort id, out bool unicast, out int qtype)
    {
        id = 0; unicast = false; qtype = 0;
        if (b.Length < 12) return false;
        id = (ushort)(b[0] << 8 | b[1]);
        if ((b[2] & 0x80) != 0) return false;                    // a response, not a question
        int qd = b[4] << 8 | b[5], o = 12;
        for (int q = 0; q < qd && o < b.Length; q++)
        {
            var name = ReadName(b, ref o);
            if (o + 4 > b.Length) return false;
            int type = b[o] << 8 | b[o + 1];
            unicast = (b[o + 2] & 0x80) != 0;
            o += 4;
            if (string.Equals(name, Name, StringComparison.OrdinalIgnoreCase) && type is 1 or 255 or 28) { qtype = type; return true; }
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

    /// <summary>The answer; a one-shot ("legacy") question must get its question back and a short lifetime, or it's ignored.</summary>
    private byte[] Answer(ushort id, bool legacy)
    {
        var m = new List<byte> { (byte)(id >> 8), (byte)id, 0x84, 0x00, 0, (byte)(legacy ? 1 : 0), 0, 1, 0, 0, 0, 0 };
        void NameBytes() { foreach (var label in Name.Split('.')) { m.Add((byte)label.Length); m.AddRange(Encoding.ASCII.GetBytes(label)); } m.Add(0); }
        if (legacy) { NameBytes(); m.AddRange(new byte[] { 0, 1, 0, 1 }); }        // the question: A, IN
        NameBytes();
        m.AddRange(legacy ? new byte[] { 0, 1, 0, 1, 0, 0, 0, 10, 0, 4 }           // A, IN, TTL 10
                          : new byte[] { 0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4 });   // A, IN + cache-flush, TTL 120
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
