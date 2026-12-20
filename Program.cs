namespace RMRemote;

static class Program
{
    const string MutexName = @"Local\RMRemote.SingleInstance";
    const string ShowEventName = @"Local\RMRemote.ShowWindow";

    [STAThread]
    static void Main(string[] args)
    {
        // "Run as admin" starts a new copy while the old one is closing: let it wait for the old one.
        bool restarted = args.Contains("--restarted");
        Mutex mutex;
        bool owned;
        try
        {
            mutex = new Mutex(false, MutexName);
            owned = mutex.WaitOne(restarted ? TimeSpan.FromSeconds(10) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException) { mutex = null; owned = true; }   // old copy crashed; we own it now
        catch (UnauthorizedAccessException) { mutex = null; owned = false; } // held by an admin copy

        if (!owned)
        {
            // Ask the running copy to show its window.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                ev.Set();
            }
            catch
            {
                MessageBox.Show("RM Remote is already running (as administrator).", "RM Remote");
            }
            return;
        }

        ApplicationConfiguration.Initialize();
        var form = new MainForm();

        // Wait for "show yourself" requests from later copies.
        var showEvent = CreateShowEvent();
        if (showEvent != null)
        {
            new Thread(() =>
            {
                while (showEvent.WaitOne())
                {
                    try { form.BeginInvoke(form.ShowFromOtherInstance); } catch { return; }
                }
            }) { IsBackground = true, Name = "RM single instance" }.Start();
        }

        Application.Run(form);
        GC.KeepAlive(mutex);
    }

    static EventWaitHandle CreateShowEvent()
    {
        try
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            // Let a non-admin copy signal an admin copy (same user session).
            var sec = new System.Security.AccessControl.EventWaitHandleSecurity();
            sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null),
                System.Security.AccessControl.EventWaitHandleRights.Synchronize | System.Security.AccessControl.EventWaitHandleRights.Modify,
                System.Security.AccessControl.AccessControlType.Allow));
            try { ev.SetAccessControl(sec); } catch { }
            return ev;
        }
        catch { return null; }
    }
}
