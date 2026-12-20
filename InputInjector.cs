using System.Runtime.InteropServices;
using static RMRemote.Native;

namespace RMRemote;

/// <summary>Replays viewer mouse/keyboard events on this PC via SendInput.</summary>
sealed class InputInjector
{
    readonly int width, height;
    static readonly int InputSize = Marshal.SizeOf<INPUT>();
    readonly HashSet<ushort> keysDown = new();
    bool blockedReported;
    int lastX, lastY;

    // Diagnostics shown on the host window
    public int Sent, Failed, LastError, CursorOk, CursorMissed;
    public volatile string Diagnosis = "";
    IntPtr desk;
    string deskName = "";

    /// <summary>
    /// SendInput fails with error 5 (access denied) when this thread's desktop is not the one
    /// receiving input (lock screen, UAC prompt, disconnected RDP). Attach to the current input desktop.
    /// </summary>
    void SyncDesktop()
    {
        var d = OpenInputDesktop(0, false, GENERIC_ALL);
        if (d == IntPtr.Zero) { deskName = $"cannot open input desktop (error {Marshal.GetLastWin32Error()})"; return; }
        var sb = new System.Text.StringBuilder(64);
        GetUserObjectInformation(d, 2 /*UOI_NAME*/, sb, sb.Capacity * 2, out _);
        if (SetThreadDesktop(d))
        {
            if (desk != IntPtr.Zero) CloseDesktop(desk);
            desk = d; deskName = sb.ToString();
        }
        else { deskName = $"{sb} (switch failed, error {Marshal.GetLastWin32Error()})"; CloseDesktop(d); }
    }

    static string ForegroundProcess()
    {
        try
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            return pid == 0 ? "none" : System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
        }
        catch { return "unknown (protected process)"; }
    }

    /// <summary>Raised once if Windows refuses the injected input (usually an admin window is in front).</summary>
    public event Action Blocked;

    public InputInjector(int width, int height) { this.width = width; this.height = height; }

    public void Move(int x, int y)
    {
        Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, x, y, 0);
        // SendInput reports success even when Windows silently drops the input (UIPI, locked/secure desktop),
        // so check where the cursor really is.
        if (GetCursorPos(out var p) && Math.Abs(p.X - lastX) <= 2 && Math.Abs(p.Y - lastY) <= 2) CursorOk++;
        else CursorMissed++;
    }

    public void Button(byte button, bool down, int x, int y)
    {
        uint flag = button switch
        {
            1 => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            2 => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP
        };
        Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | flag, x, y, 0);
    }

    public void Wheel(int delta) => Mouse(MOUSEEVENTF_WHEEL, 0, 0, delta);

    void Mouse(uint flags, int x, int y, int data)
    {
        var input = new INPUT { type = INPUT_MOUSE };
        if ((flags & MOUSEEVENTF_ABSOLUTE) != 0)
        {
            x = Math.Clamp(x, 0, width - 1);
            y = Math.Clamp(y, 0, height - 1);
            lastX = x; lastY = y;
            input.U.mi.dx = x * 65535 / Math.Max(1, width - 1);
            input.U.mi.dy = y * 65535 / Math.Max(1, height - 1);
        }
        input.U.mi.mouseData = unchecked((uint)data);
        input.U.mi.dwFlags = flags;
        Inject(input);
    }

    public void Key(ushort vk, bool down)
    {
        if (down) keysDown.Add(vk); else keysDown.Remove(vk);
        var input = new INPUT { type = INPUT_KEYBOARD };
        input.U.ki.wVk = vk;
        input.U.ki.wScan = (ushort)MapVirtualKey(vk, 0);
        input.U.ki.dwFlags = (down ? 0 : KEYEVENTF_KEYUP) | (IsExtended(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
        Inject(input);
    }

    void Inject(INPUT input)
    {
        if (SendInput(1, new[] { input }, InputSize) != 0) { Sent++; return; }

        // Retry once after attaching to the current input desktop.
        SyncDesktop();
        if (SendInput(1, new[] { input }, InputSize) != 0) { Sent++; return; }

        Failed++;
        LastError = Marshal.GetLastWin32Error();
        Diagnosis = $"desktop: {deskName} · front window: {ForegroundProcess()}";

        // Fallback: older APIs (some security software blocks only SendInput)
        if (input.type == INPUT_MOUSE)
        {
            uint f = input.U.mi.dwFlags;
            if ((f & MOUSEEVENTF_ABSOLUTE) != 0) SetCursorPos(lastX, lastY);
            uint rest = f & ~(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE);
            if (rest != 0) mouse_event(rest, 0, 0, input.U.mi.mouseData, IntPtr.Zero);
        }
        else
        {
            keybd_event((byte)input.U.ki.wVk, (byte)input.U.ki.wScan, input.U.ki.dwFlags, IntPtr.Zero);
        }

        if (!blockedReported)
        {
            blockedReported = true;
            Blocked?.Invoke();
        }
    }

    /// <summary>Called when the viewer disconnects so no key stays stuck down.</summary>
    public void ReleaseAll()
    {
        foreach (var vk in keysDown.ToArray()) Key(vk, false);
    }

    static bool IsExtended(ushort vk) => vk switch
    {
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 => true, // PgUp PgDn End Home arrows
        0x2C or 0x2D or 0x2E => true,                                         // PrintScreen Insert Delete
        0x5B or 0x5C or 0x5D => true,                                         // Win keys, Apps
        0x6F or 0x90 or 0xA3 or 0xA5 => true,                                 // Num /, NumLock, RCtrl, RAlt
        _ => false
    };
}
