using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RMRemote;

/// <summary>
/// Listens for viewers on TCP 47070. One session at a time.
/// Flow control: the host sends a frame, then waits for the viewer's ACK before the next one,
/// so the frame rate adapts to the link by itself (fast on LAN, gentle on mobile data). Capped at ~30 fps.
/// </summary>
sealed class HostServer
{
    public event Action<string> StatusChanged;
    /// <summary>Text the viewer copied; the UI thread puts it on this PC's clipboard.</summary>
    public event Action<string> ClipboardReceived;

    public volatile string Password = Auth.NewPassword();

    TcpListener listener;
    volatile bool running;
    int busy;                    // 0 = idle, 1 = session active
    int failedAttempts;
    DateTime lockedUntil = DateTime.MinValue;
    volatile TcpClient current;
    volatile NetworkStream currentStream;
    readonly object writeLock = new();
    public bool InSession => currentStream != null;
    const int FrameIntervalMs = 33;

    public void Start()
    {
        // Retry briefly: after "Run as administrator" the old copy may still be releasing the port.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, Proto.Port);
                listener.Start();
                break;
            }
            catch (SocketException) when (attempt < 15) { Thread.Sleep(300); }
        }
        running = true;
        new Thread(AcceptLoop) { IsBackground = true, Name = "RM accept" }.Start();
        StatusChanged?.Invoke("Ready for connections");
    }

    public void Stop()
    {
        running = false;
        try { listener?.Stop(); } catch { }
        Disconnect();
    }

    public void Disconnect() { try { current?.Close(); } catch { } }

    /// <summary>Sends this PC's copied text to the connected viewer.</summary>
    public void SendClipboard(string text) => SendText(Proto.MsgClipboard, text);

    void SendText(byte type, string text)
    {
        var s = currentStream;
        if (s == null || string.IsNullOrEmpty(text)) return;
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > Proto.MaxClipboardBytes) return;
        var buf = new byte[5 + data.Length];
        buf[0] = type;
        BitConverter.TryWriteBytes(buf.AsSpan(1, 4), data.Length);
        data.CopyTo(buf, 5);
        lock (writeLock) { try { s.Write(buf); } catch { } }
    }

    void AcceptLoop()
    {
        while (running)
        {
            TcpClient c;
            try { c = listener.AcceptTcpClient(); }
            catch { if (!running) return; continue; }

            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            {
                try { c.GetStream().WriteByte(Proto.Busy); } catch { }
                c.Close();
                continue;
            }
            new Thread(() => RunSession(c)) { IsBackground = true, Name = "RM session" }.Start();
        }
    }

    /// <summary>Runs one session on a connected client (direct or relayed). Caller has set busy = 1.</summary>
    void RunSession(TcpClient c)
    {
        try { Session(c); }
        catch (Exception ex) { Debug.WriteLine(ex); }
        finally
        {
            c.Close();
            current = null;
            currentStream = null;
            Interlocked.Exchange(ref busy, 0);
            if (running) StatusChanged?.Invoke("Ready for connections");
        }
    }

    /// <summary>
    /// Keeps a connection open to the relay server so viewers can reach this PC through it.
    /// The relay sends 'K' keep-alives while waiting and 'P' when a viewer is paired.
    /// </summary>
    public void StartRelay()
    {
        if (!Relay.Enabled) return;
        new Thread(RelayLoop) { IsBackground = true, Name = "RM relay" }.Start();
    }

    public volatile bool RelayOnline;

    void RelayLoop()
    {
        while (running)
        {
            if (Volatile.Read(ref busy) != 0) { Thread.Sleep(1000); continue; }
            TcpClient c = null;
            try
            {
                c = Relay.ConnectToRelay();
                var s = c.GetStream();
                s.Write(Relay.Header('H', Relay.MyId));
                c.ReceiveTimeout = 90_000;          // relay pings every 30 s; silence means the link died
                RelayOnline = true;
                while (true)
                {
                    int b = s.ReadByte();
                    if (b < 0) throw new EndOfStreamException();
                    if (b == 'P') break;
                }
                RelayOnline = false;
                if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) { c.Close(); continue; } // a direct session is active
                RunSession(c);
            }
            catch
            {
                RelayOnline = false;
                c?.Close();
                if (running) Thread.Sleep(5000);
            }
        }
    }

    void Session(TcpClient c)
    {
        c.NoDelay = true;
        c.ReceiveTimeout = 10000;
        c.SendBufferSize = 1 << 20;
        var ns = c.GetStream();
        var br = new BinaryReader(ns);
        var remote = ((IPEndPoint)c.Client.RemoteEndPoint).Address;

        // ---- Handshake ----
        if (DateTime.UtcNow < lockedUntil) { ns.WriteByte(Proto.Locked); return; }
        var nonce = RandomNumberGenerator.GetBytes(16);
        ns.WriteByte(Proto.Ready);
        ns.Write(nonce);
        var response = br.ReadExact(32);
        if (!Auth.Verify(Password, nonce, response))
        {
            if (++failedAttempts >= 5) { lockedUntil = DateTime.UtcNow.AddMinutes(1); failedAttempts = 0; }
            ns.WriteByte(Proto.WrongPassword);
            StatusChanged?.Invoke($"Wrong password from {remote}");
            return;
        }
        failedAttempts = 0;

        using var cap = new ScreenCapture();
        var inj = new InputInjector(cap.Width, cap.Height);
        using (var hello = new MemoryStream())
        using (var hw = new BinaryWriter(hello))
        {
            hw.Write(Proto.Accepted); hw.Write(cap.Width); hw.Write(cap.Height);
            ns.Write(hello.GetBuffer(), 0, (int)hello.Length);
        }
        c.ReceiveTimeout = 0;
        current = c;
        currentStream = ns;
        StatusChanged?.Invoke($"● Being controlled from {remote}");
        inj.Blocked += () =>
        {
            SendText(Proto.MsgNotice, "Remote PC blocked mouse/keyboard (an admin window is in front). Click 'Run as admin' in RM Remote on that PC.");
        };

        // ---- Input thread: viewer -> host ----
        var acks = new SemaphoreSlim(0);
        bool alive = true;
        int inputCount = 0;
        var inputThread = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    byte msg = br.ReadByte();
                    if (msg != Proto.MsgAck) inputCount++;
                    switch (msg)
                    {
                        case Proto.MsgAck: acks.Release(); break;
                        case Proto.MsgMouseMove: inj.Move(br.ReadInt32(), br.ReadInt32()); break;
                        case Proto.MsgMouseDown: { var b = br.ReadByte(); inj.Button(b, true, br.ReadInt32(), br.ReadInt32()); break; }
                        case Proto.MsgMouseUp: { var b = br.ReadByte(); inj.Button(b, false, br.ReadInt32(), br.ReadInt32()); break; }
                        case Proto.MsgWheel: inj.Wheel(br.ReadInt32()); break;
                        case Proto.MsgKeyDown: inj.Key(br.ReadUInt16(), true); break;
                        case Proto.MsgKeyUp: inj.Key(br.ReadUInt16(), false); break;
                        case Proto.MsgClipboard:
                            {
                                int len = br.ReadInt32();
                                if (len < 0 || len > Proto.MaxClipboardBytes) throw new InvalidDataException();
                                ClipboardReceived?.Invoke(Encoding.UTF8.GetString(br.ReadExact(len)));
                                break;
                            }
                        default: throw new InvalidDataException("Unknown message");
                    }
                }
            }
            catch { }
            finally
            {
                alive = false;
                inj.ReleaseAll();
                acks.Release();
            }
        }) { IsBackground = true, Name = "RM input" };
        inputThread.Start();

        // ---- Frame loop: host -> viewer ----
        var frame = new MemoryStream(512 * 1024);
        var fw = new BinaryWriter(frame);
        var clock = Stopwatch.StartNew();
        bool first = true;
        long lastStatus = 0;

        while (alive && running)
        {
            long t0 = clock.ElapsedMilliseconds;
            if (t0 - lastStatus >= 1000)
            {
                lastStatus = t0;
                var err = inj.Failed > 0 ? $" (Windows error {inj.LastError})\n{inj.Diagnosis}" : "";
                StatusChanged?.Invoke($"● Controlled from {remote}\nInput received {inputCount} · applied {inj.Sent} · refused {inj.Failed}{err}\nCursor moved {inj.CursorOk} · did not move {inj.CursorMissed}");
            }
            var strips = cap.CaptureChanged(first);
            first = false;

            if (strips.Count > 0)
            {
                frame.SetLength(0);
                fw.Write(Proto.MsgFrame);
                fw.Write(strips.Count);
                foreach (var (r, jpg) in strips)
                {
                    fw.Write((short)r.X); fw.Write((short)r.Y);
                    fw.Write((short)r.Width); fw.Write((short)r.Height);
                    fw.Write(jpg.Length); fw.Write(jpg);
                }
                lock (writeLock) ns.Write(frame.GetBuffer(), 0, (int)frame.Length);
                acks.Wait();                 // wait until the viewer has drawn it
                if (!alive) break;
            }

            int wait = FrameIntervalMs - (int)(clock.ElapsedMilliseconds - t0);
            if (wait > 0) Thread.Sleep(wait);
        }
    }
}
