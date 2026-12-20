namespace RMRemote;

/// <summary>Safe clipboard text access (the clipboard can be briefly locked by other apps).</summary>
static class ClipText
{
    public static string Get()
    {
        for (int i = 0; i < 5; i++)
        {
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch { Thread.Sleep(40); }
        }
        return null;
    }

    public static void Set(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetText(text); return; }
            catch { Thread.Sleep(40); }
        }
    }
}
