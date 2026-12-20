using System.Net;
using System.Diagnostics;
using System.Security.Principal;

namespace RMRemote;

/// <summary>The AnyDesk-style home window: this PC's ID + password on the left, connect box on the right.</summary>
sealed class MainForm : Form
{
    readonly HostServer host = new();
    readonly Label idLabel, idKind, lanLabel, pwLabel, statusLabel;
    readonly TextBox remoteBox;
    readonly Button connectBtn, newPwBtn, kickBtn, adminBtn;
    string lastClipboard;
    static readonly bool IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    string BaseTitle => IsAdmin ? "RM Remote (Administrator)" : "RM Remote";

    static readonly Font Big = new("Segoe UI", 20f, FontStyle.Bold);
    static readonly Font Small = new("Segoe UI", 9f);
    static readonly Color Accent = Color.FromArgb(220, 60, 50);

    public MainForm()
    {
        Text = BaseTitle;
        Font = new Font("Segoe UI", 10f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(640, 310);
        BackColor = Color.White;

        // ---- Left: this PC ----
        var left = new Panel { Location = new Point(0, 0), Size = new Size(330, 310), BackColor = Color.FromArgb(246, 247, 249) };
        left.Controls.Add(new Label { Text = "This PC", Font = new Font("Segoe UI", 11f, FontStyle.Bold), Location = new Point(20, 16), AutoSize = true });
        idKind = new Label { Text = "Your ID", Font = Small, ForeColor = Color.DimGray, Location = new Point(20, 50), AutoSize = true };
        idLabel = new Label { Font = Big, ForeColor = Accent, Location = new Point(16, 68), AutoSize = true, Cursor = Cursors.Hand };
        lanLabel = new Label { Font = Small, ForeColor = Color.DimGray, Location = new Point(20, 108), AutoSize = true, Visible = false };
        var pwCaption = new Label { Text = "Password", Font = Small, ForeColor = Color.DimGray, Location = new Point(20, 138), AutoSize = true };
        pwLabel = new Label { Font = Big, Location = new Point(16, 156), AutoSize = true };
        newPwBtn = new Button { Text = "New password", Location = new Point(20, 204), Size = new Size(130, 30), FlatStyle = FlatStyle.System };
        kickBtn = new Button { Text = "Disconnect", Location = new Point(160, 204), Size = new Size(110, 30), FlatStyle = FlatStyle.System, Enabled = false };
        adminBtn = new Button
        {
            Text = IsAdmin ? "Running as administrator" : "Run as admin (control admin windows)",
            Location = new Point(20, 240), Size = new Size(250, 30), FlatStyle = FlatStyle.System, Enabled = !IsAdmin
        };
        statusLabel = new Label { Font = Small, ForeColor = Color.DimGray, Location = new Point(20, 278), Size = new Size(305, 24) };
        left.Controls.AddRange(new Control[] { idKind, idLabel, lanLabel, pwCaption, pwLabel, newPwBtn, kickBtn, adminBtn, statusLabel });

        // ---- Right: connect to another PC ----
        var right = new Panel { Location = new Point(330, 0), Size = new Size(310, 310) };
        right.Controls.Add(new Label { Text = "Remote PC", Font = new Font("Segoe UI", 11f, FontStyle.Bold), Location = new Point(24, 16), AutoSize = true });
        right.Controls.Add(new Label { Text = "Enter the other PC's ID (or an IP address)", Font = Small, ForeColor = Color.DimGray, Location = new Point(24, 50), AutoSize = true });
        remoteBox = new TextBox { Font = new Font("Segoe UI", 16f), Location = new Point(24, 74), Size = new Size(260, 36) };
        connectBtn = new Button
        {
            Text = "Connect", Location = new Point(24, 124), Size = new Size(260, 40),
            BackColor = Accent, ForeColor = Color.White, FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 11f, FontStyle.Bold)
        };
        connectBtn.FlatAppearance.BorderSize = 0;
        right.Controls.Add(remoteBox);
        right.Controls.Add(connectBtn);
        right.Controls.Add(new Label
        {
            Text = "8-digit ID = Tailscale (works anywhere)\n10-digit ID = LAN / public IP\nPort: TCP " + Proto.Port,
            Font = Small, ForeColor = Color.Gray, Location = new Point(24, 184), AutoSize = true, Visible = false
        });

        Controls.Add(left);
        Controls.Add(right);
        AcceptButton = connectBtn;

        // ---- Wiring ----
        newPwBtn.Click += (_, _) => { host.Password = Auth.NewPassword(); ShowPassword(); };
        kickBtn.Click += (_, _) => host.Disconnect();
        adminBtn.Click += (_, _) => RestartAsAdmin();
        host.ClipboardReceived += text => BeginInvoke(() => { lastClipboard = text; ClipText.Set(text); });
        connectBtn.Click += (_, _) => DoConnect();
        idLabel.Click += (_, _) => { Clipboard.SetText(idLabel.Text.Replace(" ", "")); SetStatus("ID copied"); };
        host.StatusChanged += s => BeginInvoke(() =>
        {
            SetStatus(s);
            kickBtn.Enabled = s.StartsWith("●");
            statusLabel.ForeColor = kickBtn.Enabled ? Accent : Color.DimGray;
            Text = kickBtn.Enabled ? BaseTitle + " — BEING CONTROLLED" : BaseTitle;
        });

        ShowIds();
        ShowPassword();
        // Start listening once the window exists: status updates use BeginInvoke, which needs a handle.
        Load += (_, _) =>
        {
            try { host.Start(); host.StartRelay(); }
            catch (Exception ex) { SetStatus("Can't listen on port " + Proto.Port + ": " + ex.Message); }
        };
    }

    void ShowIds()
    {
        var (ts, lan) = IdCodec.LocalAddresses();
        if (Relay.Enabled)
        {
            idKind.Text = "Your ID (Relay)";
            idLabel.Text = IdCodec.Pretty(Relay.MyId.ToString());
            lanLabel.Text = "";
        }
        else if (ts != null)
        {
            idKind.Text = "Your ID (Tailscale)";
            idLabel.Text = IdCodec.Pretty(IdCodec.Encode(ts));
            lanLabel.Text = lan != null ? $"LAN ID: {IdCodec.Pretty(IdCodec.Encode(lan))}   ({lan})" : "";
        }
        else if (lan != null)
        {
            idKind.Text = "Your ID (LAN)";
            idLabel.Text = IdCodec.Pretty(IdCodec.Encode(lan));
            lanLabel.Text = $"{lan}  ·  install Tailscale to connect from anywhere";
        }
        else
        {
            idLabel.Text = "No network";
            lanLabel.Text = "";
        }
    }

    void ShowPassword() => pwLabel.Text = host.Password[..3] + " " + host.Password[3..];

    void SetStatus(string s) => statusLabel.Text = s.Split('\n')[0];   // diagnostics lines stay hidden

    async void DoConnect()
    {
        uint relayId = 0;
        bool viaRelay = Relay.Enabled && Relay.IsRelayId(remoteBox.Text, out relayId);
        IPAddress ip = null;
        if (!viaRelay && !IdCodec.TryDecode(remoteBox.Text, out ip))
        {
            MessageBox.Show(this, Relay.Enabled ? "That ID doesn't look right. It should be 9 digits (relay), 8 or 10 digits, or an IP address." : "That ID doesn't look right. It should be 8 or 10 digits, or an IP address.", "RM Remote");
            return;
        }
        var pw = PasswordPrompt.Ask(this, IdCodec.Pretty(remoteBox.Text.Replace(" ", "")));
        if (pw == null) return;

        connectBtn.Enabled = false;
        connectBtn.Text = "Connecting…";
        try
        {
            var label = remoteBox.Text.Trim();
            var viewer = await Task.Run(() => viaRelay
                ? ViewerForm.ConnectViaRelay(relayId, pw, label)
                : ViewerForm.Connect(ip, pw, label));
            viewer.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "RM Remote");
        }
        finally
        {
            connectBtn.Enabled = true;
            connectBtn.Text = "Connect";
        }
    }

    /// <summary>Shows this window in front (called when the app is started a second time).</summary>
    public void ShowFromOtherInstance()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Show();
        TopMost = true; TopMost = false;   // reliably jump in front of other windows
        Activate();
    }

    void RestartAsAdmin()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--restarted") { UseShellExecute = true, Verb = "runas" });
        }
        catch { return; }               // user said No to the UAC prompt
        Close();
    }

    // ---- Clipboard: when this PC copies text during a session, send it to the viewer ----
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

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_CLIPBOARDUPDATE && host.InSession)
        {
            var text = ClipText.Get();
            if (text != null && text != lastClipboard)
            {
                lastClipboard = text;
                host.SendClipboard(text);
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        host.Stop();
        base.OnFormClosing(e);
    }
}

static class PasswordPrompt
{
    public static string Ask(IWin32Window owner, string id)
    {
        using var f = new Form
        {
            Text = "Password", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(300, 130), Font = new Font("Segoe UI", 10f),
            AutoScaleMode = AutoScaleMode.Dpi
        };
        var lbl = new Label { Text = $"Password for {id}", Location = new Point(16, 14), AutoSize = true };
        var box = new TextBox { Location = new Point(16, 40), Size = new Size(268, 30), UseSystemPasswordChar = true, Font = new Font("Segoe UI", 14f) };
        var ok = new Button { Text = "Connect", DialogResult = DialogResult.OK, Location = new Point(118, 88), Size = new Size(80, 30) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(204, 88), Size = new Size(80, 30) };
        f.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        return f.ShowDialog(owner) == DialogResult.OK ? box.Text.Replace(" ", "") : null;
    }
}
