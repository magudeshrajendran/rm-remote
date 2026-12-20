# RM Relay (for a VPS)

Lets two PCs connect when neither can reach the other directly (different networks, CGNAT, no port forwarding).
Both PCs connect **out** to the relay; it pairs them by the host's 9-digit relay ID and copies bytes between them.
The password check stays end to end (HMAC challenge-response); the relay never sees the password.

## Build

```
dotnet publish relay/RMRelay.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o publish-relay
```

## Install on the VPS (Ubuntu/Debian)

```
scp publish-relay/rmrelay root@YOUR_VPS:/usr/local/bin/rmrelay
ssh root@YOUR_VPS
chmod +x /usr/local/bin/rmrelay

cat > /etc/systemd/system/rmrelay.service <<'EOF'
[Unit]
Description=RM Remote relay
After=network-online.target

[Service]
ExecStart=/usr/local/bin/rmrelay 47080
Restart=always
DynamicUser=yes

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable --now rmrelay
ufw allow 47080/tcp        # if ufw is on; also open TCP 47080 in the VPS provider's firewall
journalctl -u rmrelay -f   # live log: hosts online, pairings
```

## Install on a Windows VPS

Build with `-r win-x64` instead (gives `rmrelay.exe`). Copy it to `C:\RMRelay\rmrelay.exe` on the VPS
(Remote Desktop lets you copy and paste files), then in an **administrator** PowerShell on the VPS:

```
New-NetFirewallRule -DisplayName "RM Relay" -Direction Inbound -Protocol TCP -LocalPort 47080 -Action Allow
$a = New-ScheduledTaskAction -Execute "C:\RMRelay\rmrelay.exe" -Argument "47080"
$t = New-ScheduledTaskTrigger -AtStartup
$s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit 0 -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName "RM Relay" -Action $a -Trigger $t -Settings $s -User SYSTEM -RunLevel Highest
Start-ScheduledTask -TaskName "RM Relay"
Test-NetConnection 127.0.0.1 -Port 47080      # TcpTestSucceeded : True
```

Also open TCP 47080 in the VPS provider's firewall / security group, if it has one.

## Point RM Remote at it

Put a file `relay.txt` next to `RMRemote.exe` on **both** PCs containing:

```
YOUR_VPS_IP:47080
```

Restart RM Remote. The ID changes to 9 digits ("Your ID (Relay)"). On the other PC, type that 9-digit ID and the password.
