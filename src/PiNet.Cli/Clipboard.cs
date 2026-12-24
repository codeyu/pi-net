// The system clipboard (Go: internal/clipboard, and tea.SetClipboard in the TUI).
// pigo's TUI always goes through the terminal (OSC 52), which never says whether it
// worked. On Windows this asks Windows itself; elsewhere, and over SSH, where the
// clipboard is on another machine, the terminal is the only way.

using System.Runtime.InteropServices;

namespace PiNet.Cli;

/// <summary>Clipboard copies and pastes text, and pastes images.</summary>
/// <param name="Write">Copies a text; false when that failed.</param>
/// <param name="Read">Returns the text on the clipboard, or null when that cannot be known.</param>
/// <param name="ReadImage">Returns the image on the clipboard as a PNG, or null.</param>
internal sealed record Clipboard(Func<string, bool> Write, Func<string?> Read, Func<byte[]?>? ReadImage = null)
{
    /// <summary>For picks the clipboard for this process. viaTerminal copies with OSC 52.</summary>
    public static Clipboard For(Func<string, bool> viaTerminal) =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION")) ? new(viaTerminal, () => null)
        : OperatingSystem.IsWindows() ? new(Windows.Write, Windows.Read, Windows.ReadImage)
        : new(viaTerminal, () => null, Unix.ReadImage);

    // The programs pigo uses (Go: clipimage.go).
    private static class Unix
    {
        private const string MacScript = """
            on run argv
              set data to (the clipboard as «class PNGf»)
              set f to open for access (POSIX file (item 1 of argv)) with write permission
              set eof f to 0
              write data to f
              close access f
            end run
            """;

        public static byte[]? ReadImage()
        {
            if (!OperatingSystem.IsMacOS())
            {
                return Run("wl-paste", "--type", "image/png") ?? Run("xclip", "-selection", "clipboard", "-t", "image/png", "-o");
            }
            var file = Path.GetTempFileName();
            try
            {
                return Run("osascript", "-e", MacScript, file) is not null && File.ReadAllBytes(file) is { Length: > 0 } image ? image : null;
            }
            finally
            {
                File.Delete(file);
            }
        }

        // Null when the program is not there, fails or hangs. Without a PNG on the
        // clipboard these fail.
        private static byte[]? Run(string program, params string[] arguments)
        {
            try
            {
                using var process = System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
                process.ErrorDataReceived += (_, _) => { };
                process.BeginErrorReadLine();
                var output = new MemoryStream();
                var reading = process.StandardOutput.BaseStream.CopyToAsync(output);
                if (!reading.Wait(3000) || !process.WaitForExit(1000))
                {
                    process.Kill();
                    return null;
                }
                return process.ExitCode == 0 ? output.ToArray() : null;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException)
            {
                return null;
            }
        }
    }

    internal static class Windows
    {
        private const uint UnicodeText = 13;
        private const uint DeviceIndependentBitmap = 8;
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

        // Browsers and the snipping tool put a PNG there. Others put a bitmap, and
        // Windows turns every other kind of bitmap into this one.
        public static byte[]? ReadImage()
        {
            if (!Open())
            {
                return null;
            }
            byte[]? bitmap;
            try
            {
                if (Bytes(RegisterClipboardFormat("PNG")) is { } png && PromptImages.MimeType(png) == "image/png")
                {
                    return png;
                }
                bitmap = Bytes(DeviceIndependentBitmap);
            }
            finally
            {
                CloseClipboard();
            }
            return bitmap is null ? null : BitmapPng.Convert(bitmap);
        }

        private static byte[]? Bytes(uint format)
        {
            var memory = GetClipboardData(format);
            if (memory == 0 || GlobalLock(memory) is var source && source == 0)
            {
                return null;
            }
            try
            {
                var bytes = new byte[(int)GlobalSize(memory)];
                Marshal.Copy(source, bytes, 0, bytes.Length);
                return bytes;
            }
            finally
            {
                GlobalUnlock(memory);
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

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormat(string name);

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
