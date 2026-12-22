// The system clipboard (Go: internal/clipboard, and tea.SetClipboard in the TUI).
// pigo's TUI always goes through the terminal (OSC 52), which never says whether it
// worked. On Windows this asks Windows itself; elsewhere, and over SSH, where the
// clipboard is on another machine, the terminal is the only way.

using System.Runtime.InteropServices;

namespace PiNet.Cli.Tui;

/// <summary>Clipboard copies and pastes text.</summary>
/// <param name="Write">Copies a text; false when that failed.</param>
/// <param name="Read">Returns the text on the clipboard, or null when that cannot be known.</param>
internal sealed record Clipboard(Func<string, bool> Write, Func<string?> Read)
{
    /// <summary>For picks the clipboard for this process. viaTerminal copies with OSC 52.</summary>
    public static Clipboard For(Func<string, bool> viaTerminal) =>
        OperatingSystem.IsWindows() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION"))
            ? new(Windows.Write, Windows.Read)
            : new(viaTerminal, () => null);

    internal static class Windows
    {
        private const uint UnicodeText = 13;
        private const uint Moveable = 2;

        public static bool Write(string text)
        {
            var bytes = (nuint)((text.Length + 1) * sizeof(char));
            var memory = GlobalAlloc(Moveable, bytes);
            if (memory == 0)
            {
                return false;
            }
            var target = GlobalLock(memory);
            Marshal.Copy((text + '\0').ToCharArray(), 0, target, text.Length + 1);
            GlobalUnlock(memory);
            if (Open())
            {
                try
                {
                    if (EmptyClipboard() && SetClipboardData(UnicodeText, memory) != 0)
                    {
                        return true; // Windows owns the memory now
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            GlobalFree(memory);
            return false;
        }

        public static string? Read()
        {
            if (!Open())
            {
                return null;
            }
            try
            {
                var memory = GetClipboardData(UnicodeText);
                if (memory == 0 || GlobalLock(memory) is var source && source == 0)
                {
                    return ""; // something else than text
                }
                try
                {
                    // Up to the end of the block: other programs may forget the final zero.
                    var text = Marshal.PtrToStringUni(source, (int)(GlobalSize(memory) / sizeof(char)));
                    return text.IndexOf('\0') is var end and >= 0 ? text[..end] : text;
                }
                finally
                {
                    GlobalUnlock(memory);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        // Only one program can have the clipboard open; others hold it briefly.
        private static bool Open()
        {
            for (var i = 0; i < 10; i++)
            {
                if (OpenClipboard(0))
                {
                    return true;
                }
                Thread.Sleep(10);
            }
            return false;
        }

        [DllImport("user32.dll")]
        private static extern bool OpenClipboard(nint window);

        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll")]
        private static extern nint SetClipboardData(uint format, nint memory);

        [DllImport("user32.dll")]
        private static extern nint GetClipboardData(uint format);

        [DllImport("kernel32.dll")]
        private static extern nint GlobalAlloc(uint flags, nuint bytes);

        [DllImport("kernel32.dll")]
        private static extern nint GlobalFree(nint memory);

        [DllImport("kernel32.dll")]
        private static extern nint GlobalLock(nint memory);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(nint memory);

        [DllImport("kernel32.dll")]
        private static extern nuint GlobalSize(nint memory);
    }
}
