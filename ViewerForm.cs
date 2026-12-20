using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RMRemote;

/// <summary>Shows the remote screen and sends mouse/keyboard input back.</summary>
sealed class ViewerForm : Form
{
    readonly TcpClient client;
    readonly NetworkStream ns;
    readonly int remoteW, remoteH;
    readonly Bitmap screen;
    readonly object screenLock = new(), sendLock = new();
    readonly MemoryStream sendBuf = new(64);
    readonly BinaryWriter sendWriter;
    readonly string baseTitle;
    string notice = "";
    string lastClipboard;
    int inputsSent;
    Rectangle dest;
    volatile bool closing;
    int framesThisSecond; long bytesThisSecond;
    readonly System.Windows.Forms.Timer statsTimer = new() { Interval = 1000 };

    /// <summary>Connects and authenticates. Throws with a readable message on failure.</summary>
    public static ViewerForm Connect(IPAddress ip, string password, string label)
    {
        var c = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
        try
        {
            if (!c.ConnectAsync(ip, Proto.Port).Wait(TimeSpan.FromSeconds(8)))
                throw new Exception("Could not reach that PC. Check the ID, that RM Remote is open there, and the firewall.");
        }
        catch (AggregateException ae) when (ae.InnerException != null)
        {
            c.Close();
            throw new Exception("Could not connect: " + ae.InnerException.Message);
        }
        catch { c.Close(); throw; }
        return Handshake(c, password, label);
    }

    /// <summary>Connects through the relay server to the host with this 9-digit relay ID.</summary>
    public static ViewerForm ConnectViaRelay(uint relayId, string password, string label)
    {
        var c = Relay.ConnectToRelay();
        try
        {
            var s = c.GetStream();
            s.Write(Relay.Header('V', relayId));
            c.ReceiveTimeout = 10000;
            int r = s.ReadByte();
            if (r != 'P') throw new Exception("That PC is not online on the relay (RM Remote closed, already in a session, or wrong ID).");
        }
        catch (IOException) { c.Close(); throw new Exception("The relay server closed the connection."); }
        catch { c.Close(); throw; }
        return Handshake(c, password, label);
    }

    static ViewerForm Handshake(TcpClient c, string password, string label)
    {
        try
        {
            c.ReceiveTimeout = 10000;
            var ns = c.GetStream();
            var br = new BinaryReader(ns);

            switch (br.ReadByte())
            {
                case Proto.Ready: break;
                case Proto.Busy: throw new Exception("That PC is already in a session.");
                case Proto.Locked: throw new Exception("Too many wrong passwords. Try again in a minute.");
                default: throw new Exception("Unexpected reply.");
            }
            var nonce = br.ReadExact(16);
            ns.Write(Auth.Response(password, nonce));
            if (br.ReadByte() != Proto.Accepted) throw new Exception("Wrong password.");
            int w = br.ReadInt32(), h = br.ReadInt32();
            c.ReceiveTimeout = 0;
            return new ViewerForm(c, w, h, label);
        }
        catch (EndOfStreamException)
        {
            c.Close();
            throw new Exception("The other PC closed the connection.");
        }
        catch
        {
            c.Close();
            throw;
        }
    }

    ViewerForm(TcpClient c, int w, int h, string label)
    {
        client = c; ns = c.GetStream(); remoteW = w; remoteH = h;
        sendWriter = new BinaryWriter(sendBuf);
        screen = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        baseTitle = $"RM Remote — {label}";
        Text = baseTitle;
        BackColor = Color.Black;
        DoubleBuffered = true;
        KeyPreview = false;
        StartPosition = FormStartPosition.CenterScreen;
        var wa = Screen.PrimaryScreen.WorkingArea;
        ClientSize = new Size((int)(wa.Width * 0.85), (int)(wa.Height * 0.85));
        if (w <= wa.Width && h <= wa.Height - 40) WindowState = FormWindowState.Maximized;

        statsTimer.Tick += (_, _) =>
        {
            Text = $"{baseTitle}   {framesThisSecond} fps · {bytesThisSecond * 8 / 1000} kbps · input sent {inputsSent}{notice}";
            framesThisSecond = 0; bytesThisSecond = 0;
        };
        statsTimer.Start();

        new Thread(ReceiveLoop) { IsBackground = true, Name = "RM receive" }.Start();
    }

    // ---------------- Receiving frames ----------------

    void ReceiveLoop()
    {
        var br = new BinaryReader(ns);
        try
        {
            while (!closing)
            {
                byte type = br.ReadByte();
                if (type == Proto.MsgClipboard || type == Proto.MsgNotice)
                {
                    int len = br.ReadInt32();
                    if (len < 0 || len > Proto.MaxClipboardBytes) throw new InvalidDataException();
                    var text = Encoding.UTF8.GetString(br.ReadExact(len));
                    if (type == Proto.MsgClipboard)
                        BeginInvoke(() => { lastClipboard = text; ClipText.Set(text); });
                    else
                        BeginInvoke(() => notice = "   ⚠ " + text);
                    continue;
                }
                if (type != Proto.MsgFrame) throw new InvalidDataException();
                int n = br.ReadInt32();
                long bytes = 0;
                var strips = new (int x, int y, int w, int h, byte[] jpg)[n];
                for (int i = 0; i < n; i++)
                {
                    int x = br.ReadInt16(), y = br.ReadInt16(), w = br.ReadInt16(), h = br.ReadInt16();
                    int len = br.ReadInt32();
                    strips[i] = (x, y, w, h, br.ReadExact(len));
                    bytes += len;
                }

                lock (screenLock)
                {
                    using var g = Graphics.FromImage(screen);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    foreach (var s in strips)
                    {
                        using var ms = new MemoryStream(s.jpg);
                        using var img = Image.FromStream(ms, false, false);
                        g.DrawImage(img, new Rectangle(s.x, s.y, s.w, s.h)); // exact size, no DPI scaling
                    }
                }
                Send(Proto.MsgAck, null);          // ready for the next frame
                framesThisSecond++; bytesThisSecond += bytes;
                BeginInvoke(new Action(Invalidate));
            }
        }
        catch
        {
            if (!closing)
                BeginInvoke(() =>
                {
                    closing = true;
                    MessageBox.Show(this, "Connection closed.", "RM Remote");
                    Close();
                });
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var cs = ClientSize;
        if (cs.Width <= 0 || cs.Height <= 0) return;
        float scale = Math.Min((float)cs.Width / remoteW, (float)cs.Height / remoteH);
        if (scale > 1f) scale = 1f;                        // never upscale (stays sharp)
        int dw = (int)(remoteW * scale), dh = (int)(remoteH * scale);
        dest = new Rectangle((cs.Width - dw) / 2, (cs.Height - dh) / 2, dw, dh);

        var g = e.Graphics;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = scale == 1f ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        lock (screenLock) g.DrawImage(screen, dest);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Only clear the black borders, not the picture area (avoids flicker).
        using var region = new Region(ClientRectangle);
        region.Exclude(dest);
        e.Graphics.FillRegion(Brushes.Black, region);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

    // ---------------- Sending input ----------------

    void Send(byte type, Action<BinaryWriter> body)
    {
        if (type != Proto.MsgAck && type != Proto.MsgClipboard) inputsSent++;
        lock (sendLock)
        {
            sendBuf.SetLength(0);
            sendWriter.Write(type);
            body?.Invoke(sendWriter);
            try { ns.Write(sendBuf.GetBuffer(), 0, (int)sendBuf.Length); } catch { }
        }
    }

    (int x, int y) ToRemote(Point p)
    {
        if (dest.Width <= 0 || dest.Height <= 0) return (0, 0);
        int x = (p.X - dest.X) * remoteW / dest.Width;
        int y = (p.Y - dest.Y) * remoteH / dest.Height;
        return (Math.Clamp(x, 0, remoteW - 1), Math.Clamp(y, 0, remoteH - 1));
    }

    static byte ButtonCode(MouseButtons b) => b switch
    {
        MouseButtons.Right => 1,
        MouseButtons.Middle => 2,
        _ => 0
    };

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var (x, y) = ToRemote(e.Location);
        Send(Proto.MsgMouseMove, w => { w.Write(x); w.Write(y); });
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        var (x, y) = ToRemote(e.Location);
        Send(Proto.MsgMouseDown, w => { w.Write(ButtonCode(e.Button)); w.Write(x); w.Write(y); });
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var (x, y) = ToRemote(e.Location);
        Send(Proto.MsgMouseUp, w => { w.Write(ButtonCode(e.Button)); w.Write(x); w.Write(y); });
    }

    protected override void OnMouseWheel(MouseEventArgs e) =>
        Send(Proto.MsgWheel, w => w.Write(e.Delta));

    // Send every key (Tab, arrows, Alt+F4…) to the remote PC instead of handling it here.
    protected override bool IsInputKey(Keys keyData) => true;
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) => false;
    protected override bool ProcessDialogKey(Keys keyData) => false;

    const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;

    // ---- Clipboard: text copied on this PC goes to the remote PC ----
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.AddClipboardFormatListener(Handle);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Native.RemoveClipboardFormatListener(Handle);
        base.OnHandleDestroyed(e);
    }

    void OnLocalClipboardChanged()
    {
        var text = ClipText.Get();
        if (text == null || text == lastClipboard) return;
        lastClipboard = text;
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > Proto.MaxClipboardBytes) return;
        Send(Proto.MsgClipboard, w => { w.Write(data.Length); w.Write(data); });
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case Native.WM_CLIPBOARDUPDATE:
                if (!closing) OnLocalClipboardChanged();
                break;
            case WM_KEYDOWN or WM_SYSKEYDOWN:
                { ushort vk = (ushort)m.WParam; Send(Proto.MsgKeyDown, w => w.Write(vk)); return; }
            case WM_KEYUP or WM_SYSKEYUP:
                { ushort vk = (ushort)m.WParam; Send(Proto.MsgKeyUp, w => w.Write(vk)); return; }
        }
        base.WndProc(ref m);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        // Alt+Tab away: release modifiers so nothing stays stuck on the remote PC.
        foreach (ushort vk in new ushort[] { 0x10, 0x11, 0x12, 0x5B })
            Send(Proto.MsgKeyUp, w => w.Write(vk));
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        closing = true;
        statsTimer.Dispose();
        try { client.Close(); } catch { }
        lock (screenLock) screen.Dispose();
        base.OnFormClosed(e);
    }
}
