// RM Remote relay: pairs a host and a viewer that both connect OUT to this server, then
// copies bytes between them. It never sees the password (auth is HMAC challenge-response
// end to end) and does not parse the RM protocol.
//
// Wire (client -> relay): "RMR1" + role ('H' host / 'V' viewer) + uint32 relay ID (little-endian)
// Relay -> host:   'K' keep-alive every 30 s while waiting, 'P' when a viewer is paired
// Relay -> viewer: 'P' paired, or 'N' no such host online
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

int port = args.Length > 0 ? int.Parse(args[0]) : 47080;
var waiting = new ConcurrentDictionary<uint, Waiting>();
var listener = new TcpListener(IPAddress.Any, port);
listener.Start();
Log($"RM relay listening on TCP {port}");

_ = Task.Run(async () =>
{
    var k = new[] { (byte)'K' };
    while (true)
    {
        await Task.Delay(30_000);
        foreach (var kv in waiting)
        {
            try { lock (kv.Value.Lock) kv.Value.Stream.Write(k); }
            catch
            {
                if (waiting.TryRemove(new KeyValuePair<uint, Waiting>(kv.Key, kv.Value))) kv.Value.Client.Dispose();
            }
        }
    }
});

while (true)
{
    var c = await listener.AcceptTcpClientAsync();
    _ = Handle(c);
}

async Task Handle(TcpClient c)
{
    string from = (c.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
    try
    {
        c.NoDelay = true;
        var s = c.GetStream();
        var hdr = new byte[9];
        using (var cts = new CancellationTokenSource(10_000)) await s.ReadExactlyAsync(hdr, cts.Token);
        if (hdr[0] != 'R' || hdr[1] != 'M' || hdr[2] != 'R' || hdr[3] != '1') { c.Dispose(); return; }
        uint id = BitConverter.ToUInt32(hdr, 5);

        if (hdr[4] == 'H')
        {
            var w = new Waiting(c, s);
            if (waiting.TryRemove(id, out var old)) old.Client.Dispose();   // same host reconnected
            waiting[id] = w;
            Log($"host {id} online from {from}");
            return;                                                          // stays open, waiting
        }
        if (hdr[4] == 'V')
        {
            if (!waiting.TryRemove(id, out var h))
            {
                await s.WriteAsync(new[] { (byte)'N' });
                c.Dispose();
                Log($"viewer {from} asked for {id}: not online");
                return;
            }
            var p = new[] { (byte)'P' };
            lock (h.Lock) h.Stream.Write(p);
            await s.WriteAsync(p);
            Log($"paired viewer {from} with host {id}");
            await Task.WhenAny(Pipe(s, h.Stream), Pipe(h.Stream, s));
            c.Dispose(); h.Client.Dispose();
            Log($"session with host {id} ended");
            return;
        }
        c.Dispose();
    }
    catch { c.Dispose(); }
}

static async Task Pipe(NetworkStream from, NetworkStream to)
{
    try { await from.CopyToAsync(to, 81920); } catch { }
}

static void Log(string s) => Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {s}");

sealed record Waiting(TcpClient Client, NetworkStream Stream)
{
    public object Lock { get; } = new();
}
