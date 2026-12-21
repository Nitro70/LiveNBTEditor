using System.Text;
using LiveNBT.Setup;

namespace LiveNBT.Installer;

/// <summary>
/// Console output for the wizard: coloured step headers, menus that take arrow keys or a number,
/// prompts where Enter takes the default. Falls back to plain numbered input when the console is
/// redirected (scripts, CI, a pipe), so every prompt also works non-interactively.
/// </summary>
internal static class Ui
{
    public static bool Interactive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>True when stdin is a pipe or file we can read answers from.</summary>
    public static bool CanAsk => Interactive || Console.IsInputRedirected;

    public static void Title(string text)
    {
        Console.WriteLine();
        Write(text, ConsoleColor.White);
        Console.WriteLine();
    }

    public static void Step(int n, int total, string text)
    {
        Console.WriteLine();
        Write($"Step {n} of {total}  ", ConsoleColor.DarkCyan);
        Write(text, ConsoleColor.Cyan);
        Console.WriteLine();
    }

    public static void Section(string text)
    {
        Console.WriteLine();
        Write(text, ConsoleColor.Cyan);
        Console.WriteLine();
    }

    public static void Info(string text) => Line("  " + text, ConsoleColor.Gray);
    public static void Dim(string text) => Line("  " + text, ConsoleColor.DarkGray);
    public static void Good(string text) => Line("  " + text, ConsoleColor.Green);
    public static void Warn(string text)
    {
        Printed.Add(text);
        Line("  ! " + text, ConsoleColor.Yellow);
    }

    /// <summary>Warnings already on screen, so a report does not repeat one (C40: fit one screen).</summary>
    public static readonly HashSet<string> Printed = [];
    public static void Bad(string text) => Line("  x " + text, ConsoleColor.Red);

    public static void Line(string text, ConsoleColor color)
    {
        Write(text, color);
        Console.WriteLine();
    }

    public static void Write(string text, ConsoleColor color)
    {
        ConsoleColor old = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ForegroundColor = old;
    }

    public static void ReportLine(ReportLine l)
    {
        switch (l.Kind)
        {
            case ReportKind.Changed: Line("  + " + l.Text, ConsoleColor.Green); break;
            case ReportKind.Unchanged: Line("  = " + l.Text, ConsoleColor.DarkGray); break;
            case ReportKind.Warning: Printed.Add(l.Text); Line("  ! " + l.Text, ConsoleColor.Yellow); break;
            case ReportKind.Error: Line("  x " + l.Text, ConsoleColor.Red); break;
            case ReportKind.Skipped: Line("  - " + l.Text, ConsoleColor.DarkGray); break;
            default: Line("  - " + l.Text, ConsoleColor.Gray); break;
        }
    }

    /// <summary>The "add this by hand" block: where, then the exact text on its own line.</summary>
    public static void ManualSteps(IReadOnlyList<ManualStep> steps)
    {
        if (steps.Count == 0) return;
        Section("Add this by hand (it could not be changed automatically):");
        int i = 1;
        foreach (ManualStep m in steps)
        {
            Line($"  {i++}. {m.Where}:", ConsoleColor.Yellow);
            Line("       " + m.Text, ConsoleColor.White);
            if (m.Note is not null) Line("       " + m.Note, ConsoleColor.DarkGray);
        }
    }

    /// <summary>A menu. Returns the chosen index, or -1 for "back/exit" (Esc or 0).</summary>
    public static int Menu(string prompt, IReadOnlyList<string> options, int defaultIndex = 0, bool allowExit = true)
    {
        if (Interactive)
        {
            try { return ArrowMenu(prompt, options, defaultIndex, allowExit); }
            catch (IOException) { /* no real console: fall back to numbers */ }
            catch (InvalidOperationException) { }
        }
        for (int i = 0; i < options.Count; i++)
            Line($"    {i + 1}. {options[i]}" + (i == defaultIndex ? "  (default)" : ""), i == defaultIndex ? ConsoleColor.White : ConsoleColor.Gray);
        if (allowExit) Line("    0. Exit", ConsoleColor.DarkGray);
        while (true)
        {
            Write($"  {prompt} [{defaultIndex + 1}]: ", ConsoleColor.Cyan);
            string? s = Console.ReadLine();
            if (s is null) return defaultIndex;     // end of piped input: take the default
            s = s.Trim();
            if (s.Length == 0) return defaultIndex;
            if (int.TryParse(s, out int n))
            {
                if (n == 0 && allowExit) return -1;
                if (n >= 1 && n <= options.Count) return n - 1;
            }
            Warn($"type a number from 1 to {options.Count}");
        }
    }

    private static int ArrowMenu(string prompt, IReadOnlyList<string> options, int index, bool allowExit)
    {
        Dim("Up/Down or a number to choose, Enter to confirm" + (allowExit ? ", Esc to exit" : ""));
        // reserve the lines first so a scroll at the bottom of the window cannot shift our anchor
        for (int i = 0; i < options.Count; i++) Console.WriteLine();
        int top = Math.Max(0, Console.CursorTop - options.Count);
        bool oldVisible = OperatingSystem.IsWindows() && Console.CursorVisible;
        try { Console.CursorVisible = false; } catch { /* not supported */ }
        try
        {
            while (true)
            {
                Console.SetCursorPosition(0, top);
                for (int i = 0; i < options.Count; i++)
                {
                    string text = (i == index ? "  > " : "    ") + $"{i + 1}. {options[i]}";
                    int width = Math.Max(1, Console.WindowWidth - 1);
                    Line(text.Length > width ? text[..width] : text.PadRight(width), i == index ? ConsoleColor.White : ConsoleColor.Gray);
                }
                ConsoleKeyInfo k = Console.ReadKey(true);
                switch (k.Key)
                {
                    case ConsoleKey.UpArrow: index = (index + options.Count - 1) % options.Count; break;
                    case ConsoleKey.DownArrow: index = (index + 1) % options.Count; break;
                    case ConsoleKey.Home: index = 0; break;
                    case ConsoleKey.End: index = options.Count - 1; break;
                    case ConsoleKey.Enter: return index;
                    case ConsoleKey.Escape when allowExit: return -1;
                    default:
                        if (char.IsDigit(k.KeyChar))
                        {
                            int n = k.KeyChar - '0';
                            if (n == 0 && allowExit) return -1;
                            if (n >= 1 && n <= options.Count) { index = n - 1; if (options.Count < 10) return index; }
                        }
                        break;
                }
            }
        }
        finally
        {
            try { Console.CursorVisible = oldVisible || !OperatingSystem.IsWindows(); } catch { /* ignore */ }
        }
    }

    public static string Ask(string prompt, string? defaultValue = null)
    {
        Write($"  {prompt}" + (defaultValue is { Length: > 0 } ? $" [{defaultValue}]" : "") + ": ", ConsoleColor.Cyan);
        string? s = Console.ReadLine();
        if (s is null) return defaultValue ?? "";
        s = s.Trim();
        return s.Length == 0 ? defaultValue ?? "" : s;
    }

    public static bool Confirm(string prompt, bool defaultYes = true)
    {
        Write($"  {prompt} " + (defaultYes ? "[Y/n]" : "[y/N]") + ": ", ConsoleColor.Cyan);
        string? s = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(s)) return defaultYes;
        return s.StartsWith('y') || s.StartsWith('Y');
    }

    /// <summary>
    /// Cleans a pasted or drag-and-dropped path: Windows Terminal wraps it in double quotes, Linux
    /// terminals in single quotes or with backslash-escaped spaces, and some add a trailing space.
    /// </summary>
    public static string CleanPath(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("& ")) s = s[2..].Trim();                 // PowerShell drag-and-drop: & 'C:\path'
        if (s.Length >= 2 && (s[0] == '"' && s[^1] == '"' || s[0] == '\'' && s[^1] == '\'')) s = s[1..^1];
        if (!OperatingSystem.IsWindows() && s.Contains('\\'))
        {
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[++i]); continue; }
                sb.Append(s[i]);
            }
            s = sb.ToString();
        }
        if (s.StartsWith("~/")) s = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), s[2..]);
        if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) s = Uri.UnescapeDataString(new Uri(s).LocalPath);
        return s.TrimEnd();
    }

    public static void Pause(bool skip)
    {
        if (skip || !Interactive) return;
        Console.WriteLine();
        Dim("Press Enter to close.");
        Console.ReadLine();
    }

    /// <summary>Puts text on the Windows clipboard (plain Win32, no UI framework). False when it
    /// could not (not Windows, or another program holds the clipboard).</summary>
    public static bool CopyToClipboard(string text)
    {
        if (!OperatingSystem.IsWindows()) return false;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!Native.OpenClipboard(IntPtr.Zero)) { Thread.Sleep(50); continue; }
            try
            {
                Native.EmptyClipboard();
                int bytes = (text.Length + 1) * 2;
                IntPtr h = Native.GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (UIntPtr)bytes);
                if (h == IntPtr.Zero) return false;
                IntPtr p = Native.GlobalLock(h);
                if (p == IntPtr.Zero) { Native.GlobalFree(h); return false; }
                char[] chars = (text + "\0").ToCharArray();
                System.Runtime.InteropServices.Marshal.Copy(chars, 0, p, chars.Length);
                Native.GlobalUnlock(h);
                if (Native.SetClipboardData(13 /* CF_UNICODETEXT */, h) == IntPtr.Zero) { Native.GlobalFree(h); return false; }
                return true;   // the clipboard owns the memory now
            }
            finally { Native.CloseClipboard(); }
        }
        return false;
    }

    private static class Native
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)] public static extern bool OpenClipboard(IntPtr owner);
        [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool CloseClipboard();
        [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EmptyClipboard();
        [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr SetClipboardData(uint format, IntPtr mem);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern IntPtr GlobalLock(IntPtr mem);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern bool GlobalUnlock(IntPtr mem);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern IntPtr GlobalFree(IntPtr mem);
    }
}
