# RM Remote — light PC-to-PC remote desktop

AnyDesk-style remote control for your own PCs. No server: the access ID **is** the PC's IP address written as a number.

## Build (on Windows)

Install the .NET 8 SDK, then open a terminal in this folder:

```
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

You get `publish\RMRemote.exe` (about 200 KB). The other PC needs the free **.NET 8 Desktop Runtime**.
If you want one exe with no runtime needed (~150 MB), use `--self-contained true` instead.

## Use

1. Install **Tailscale** on both PCs and sign in with the same account (free for personal use). This makes the PCs reachable from anywhere, even on Jio/Airtel CGNAT.
2. Run `RMRemote.exe` on both PCs. The first time, Windows Firewall asks: tick **Private networks** → Allow.
3. The PC you want to control shows **Your ID** (8 digits with Tailscale) and a 6-digit **password**.
4. On your PC, type that ID → **Connect** → enter the password.

Without Tailscale it still works on the same Wi-Fi/LAN (10-digit LAN ID), or over the internet if you forward TCP port 47070 on the router and have a real public IP.

## How it's fast and light

- Plain TCP with Nagle off (`NoDelay`), straight PC to PC.
- Screen capture by BitBlt into shared memory; the screen is compared in 64×64 tiles and **only changed areas** are JPEG-encoded and sent. A still screen sends nothing.
- The host waits for the viewer's ACK before sending the next frame, so the frame rate adapts to the connection on its own (capped at 30 fps). The viewer's title bar shows fps and kbps.
- No third-party libraries.

## Security

- The password is never sent: login is HMAC-SHA256 challenge-response with a fresh random challenge.
- 5 wrong passwords lock the host for 1 minute. One session at a time.
- New random password on every launch (or click **New password**).
- The host window title shows **BEING CONTROLLED** with a Disconnect button.
- Screen data is not encrypted by the app itself. Tailscale encrypts everything between the PCs (WireGuard), so use Tailscale when going over the internet.

## Clipboard

Copied text syncs both ways automatically during a session (up to 1 MB).

## Mouse/keyboard not working?

- **An admin window is in front** (Task Manager, installers, apps opened "as administrator"): Windows blocks input from a normal app. Click **Run as admin** in RM Remote on the controlled PC. The viewer's title bar shows a ⚠ warning when this happens.
- **UAC prompt / lock screen:** these can't be controlled in this light version.
- **Testing on one PC** (connecting to itself): the remote cursor *is* your own cursor, so it fights with you. Test between two PCs.

## Limits of this light version

- Primary monitor only.
- Doesn't work at the Windows lock screen, UAC prompts, or apps running as admin (that needs a Windows Service — next step).
- Ctrl+Alt+Del and the Win key can't be sent.
- No file transfer yet.

## Files

| File | What it does |
|---|---|
| `MainForm.cs` | Home window: your ID + password, connect box |
| `HostServer.cs` | Listens on TCP 47070, checks the password, streams the screen, applies input |
| `ScreenCapture.cs` | BitBlt capture, tile diff, JPEG strips |
| `InputInjector.cs` | Mouse/keyboard via SendInput |
| `ViewerForm.cs` | Shows the remote screen, sends your mouse/keyboard |
| `Protocol.cs` | ID ↔ IP encoding, password auth, message codes |
| `ClipText.cs` | Safe clipboard read/write |
| `Native.cs` | Win32 declarations |
