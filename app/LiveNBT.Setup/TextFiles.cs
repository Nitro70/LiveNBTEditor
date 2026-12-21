using System.Text;

namespace LiveNBT.Setup;

/// <summary>
/// A text file split into lines that remember their own terminator (LF, CRLF or none), so a patched
/// file is byte-identical except on the lines that were edited. Also keeps the BOM and, on Linux and
/// macOS, the file mode (the exec bit on start.sh).
/// </summary>
public sealed class TextFileLines
{
    public List<string> Lines { get; } = [];
    public List<string> Terminators { get; } = [];
    public bool HasBom { get; private set; }

    /// <summary>The terminator most lines use, for lines we append.</summary>
    public string DominantNewline =>
        Terminators.Count(t => t == "\r\n") > Terminators.Count(t => t == "\n") ? "\r\n" : "\n";

    public static TextFileLines Parse(string text, bool hasBom = false)
    {
        var f = new TextFileLines { HasBom = hasBom };
        int i = 0;
        while (i < text.Length)
        {
            int nl = text.IndexOf('\n', i);
            if (nl < 0) { f.Lines.Add(text[i..]); f.Terminators.Add(""); break; }
            bool crlf = nl > i && text[nl - 1] == '\r';
            f.Lines.Add(text[i..(crlf ? nl - 1 : nl)]);
            f.Terminators.Add(crlf ? "\r\n" : "\n");
            i = nl + 1;
        }
        return f;
    }

    public static TextFileLines Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        return Parse(text, bom);
    }

    public string Text
    {
        get
        {
            var sb = new StringBuilder();
            for (int i = 0; i < Lines.Count; i++) sb.Append(Lines[i]).Append(Terminators[i]);
            return sb.ToString();
        }
    }

    /// <summary>Appends a line, first giving the current last line a terminator if it has none.</summary>
    public void Append(string line)
    {
        string nl = DominantNewline;
        if (Terminators.Count > 0 && Terminators[^1] == "") Terminators[^1] = nl;
        Lines.Add(line);
        Terminators.Add(nl);
    }

    public void RemoveAt(int index)
    {
        Lines.RemoveAt(index);
        Terminators.RemoveAt(index);
    }

    public byte[] ToBytes()
    {
        byte[] body = new UTF8Encoding(false).GetBytes(Text);
        if (!HasBom) return body;
        byte[] withBom = new byte[body.Length + 3];
        withBom[0] = 0xEF; withBom[1] = 0xBB; withBom[2] = 0xBF;
        body.CopyTo(withBom, 3);
        return withBom;
    }
}

/// <summary>File helpers shared by every patcher: backups, atomic writes, keeping the Unix mode.</summary>
public static class SafeFile
{
    public const string BackupSuffix = ".livenbt.bak";

    /// <summary>Indented JSON that keeps characters like + and &amp; as they are (the default encoder
    /// writes \u002B), so a launcher or user reading the file sees what was there before.</summary>
    public static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static byte[] JsonBytes(System.Text.Json.Nodes.JsonNode node) => System.Text.Encoding.UTF8.GetBytes(node.ToJsonString(JsonOptions));

    public static string BackupPathFor(string path) => path + BackupSuffix;

    /// <summary>Writes through a temp file and a rename, so a crash never leaves a half-written file.
    /// Copies the original's Unix mode (exec bit) onto the new file.</summary>
    public static void WriteAtomic(string path, byte[] content)
    {
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            try { mode = File.GetUnixFileMode(path); } catch { /* keep the default */ }
        }
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, "." + Path.GetFileName(path) + ".livenbt-tmp");
        File.WriteAllBytes(tmp, content);
        if (mode is { } m && !OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(tmp, m); } catch { /* best effort */ }
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Copies the file to <c>&lt;file&gt;.livenbt.bak</c> once (the first backup is the
    /// pre-install original and is never overwritten). Returns the backup path.</summary>
    public static string EnsureBackup(string path)
    {
        string bak = BackupPathFor(path);
        if (!File.Exists(bak)) File.Copy(path, bak);
        return bak;
    }

    /// <summary>Owner-only permissions on Unix (files that hold an access token).</summary>
    public static void MakeOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { /* best effort */ }
    }

    public static bool SameContent(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            if (!fa.Exists || !fb.Exists || fa.Length != fb.Length) return false;
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch { return false; }
    }
}
