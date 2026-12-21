namespace LiveNBT.Setup;

/// <summary>A line in a launch script that starts Java.</summary>
public sealed record ScriptLaunch(string ScriptPath, int LineIndex, string Line, JavaCommandLine.JavaLaunch Launch);

public enum ScriptPatchOutcome { Patched, AlreadyPresent, NoJavaLine, ArgFileOnly }

/// <summary>
/// Finds and edits the <c>java ... -jar server.jar</c> line in start scripts (start.sh, run.bat,
/// start.command and friends). Edits are idempotent, keep a one-time <c>.livenbt.bak</c>, keep each
/// line's own line ending, the BOM and the exec bit.
/// </summary>
public static class LaunchScripts
{
    public static readonly string[] Extensions = [".sh", ".bat", ".cmd", ".command", ".ps1"];

    /// <summary>Scripts directly in the folder that could start the server (no recursion: other
    /// folders' scripts belong to other servers or tools).</summary>
    public static IEnumerable<string> Candidates(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (string f in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            if (!Extensions.Contains(ext)) continue;
            long len;
            try { len = new FileInfo(f).Length; } catch { continue; }
            if (len > 256 * 1024) continue;
            yield return f;
        }
    }

    /// <summary>True for comment lines in sh, batch and PowerShell (also the shebang).</summary>
    public static bool IsComment(string line, string extension)
    {
        string t = line.TrimStart();
        if (t.Length == 0) return true;
        if (extension is ".bat" or ".cmd")
        {
            string u = t.TrimStart('@');
            return u.StartsWith("::", StringComparison.Ordinal)
                   || u.Equals("rem", StringComparison.OrdinalIgnoreCase)
                   || u.StartsWith("rem ", StringComparison.OrdinalIgnoreCase)
                   || u.StartsWith("rem\t", StringComparison.OrdinalIgnoreCase);
        }
        return t.StartsWith('#');
    }

    public static List<ScriptLaunch> FindJavaLines(string scriptPath)
    {
        var result = new List<ScriptLaunch>();
        TextFileLines file;
        try { file = TextFileLines.Read(scriptPath); } catch { return result; }
        string ext = Path.GetExtension(scriptPath).ToLowerInvariant();
        for (int i = 0; i < file.Lines.Count; i++)
        {
            string line = file.Lines[i];
            if (IsComment(line, ext)) continue;
            if (JavaCommandLine.Analyze(line) is { } launch) result.Add(new ScriptLaunch(scriptPath, i, line, launch));
        }
        return result;
    }

    /// <summary>Adds the agents before <c>-jar</c> on every java line of the script.</summary>
    public static ScriptPatchOutcome Patch(string scriptPath, IReadOnlyList<string> agentArgPaths, bool byteBuddyFlag,
                                           bool dryRun, InstallReport report)
    {
        TextFileLines file = TextFileLines.Read(scriptPath);
        string ext = Path.GetExtension(scriptPath).ToLowerInvariant();
        string name = Path.GetFileName(scriptPath);
        int javaLines = 0, patched = 0, argFileOnly = 0;
        for (int i = 0; i < file.Lines.Count; i++)
        {
            string line = file.Lines[i];
            if (IsComment(line, ext)) continue;
            JavaCommandLine.JavaLaunch? launch = JavaCommandLine.Analyze(line);
            if (launch is null) continue;
            javaLines++;
            if (launch.JarFlagToken < 0) { argFileOnly++; continue; }
            string? updated = JavaCommandLine.InsertAgents(line, agentArgPaths, byteBuddyFlag, out bool changed);
            if (updated is null || !changed) continue;
            file.Lines[i] = updated;
            patched++;
            report.Changed($"{name} line {i + 1}: {updated.Trim()}", scriptPath);
        }

        if (patched > 0)
        {
            if (!dryRun)
            {
                string bak = SafeFile.EnsureBackup(scriptPath);
                SafeFile.WriteAtomic(scriptPath, file.ToBytes());
                report.Info($"backup of the original {name}: {Path.GetFileName(bak)}");
            }
            return ScriptPatchOutcome.Patched;
        }
        if (javaLines == 0) return ScriptPatchOutcome.NoJavaLine;
        if (argFileOnly == javaLines) return ScriptPatchOutcome.ArgFileOnly;
        report.Unchanged($"{name} already loads the agent");
        return ScriptPatchOutcome.AlreadyPresent;
    }

    /// <summary>Removes the agents from the script. When the result is byte-identical to the backup,
    /// the backup is deleted (restoring it would change nothing).</summary>
    public static bool Unpatch(string scriptPath, IReadOnlyCollection<string> jarFileNames, bool dryRun, InstallReport report)
    {
        TextFileLines file = TextFileLines.Read(scriptPath);
        string ext = Path.GetExtension(scriptPath).ToLowerInvariant();
        string name = Path.GetFileName(scriptPath);
        int changedLines = 0;
        for (int i = 0; i < file.Lines.Count; i++)
        {
            if (IsComment(file.Lines[i], ext)) continue;
            string updated = JavaCommandLine.RemoveAgents(file.Lines[i], jarFileNames, out bool changed);
            if (!changed) continue;
            file.Lines[i] = updated;
            changedLines++;
            report.Changed($"{name} line {i + 1}: {updated.Trim()}", scriptPath);
        }
        string bak = SafeFile.BackupPathFor(scriptPath);
        byte[] result = file.ToBytes();
        if (changedLines > 0 && !dryRun) SafeFile.WriteAtomic(scriptPath, result);
        if (File.Exists(bak))
        {
            if (File.ReadAllBytes(bak).AsSpan().SequenceEqual(result))
            {
                if (!dryRun) File.Delete(bak);
                report.Changed($"removed {Path.GetFileName(bak)} ({name} is back to the original)", bak);
            }
            else
            {
                report.Info($"kept {Path.GetFileName(bak)}: {name} has other edits since the install. " +
                            "Use repair to restore the backup if you want the exact original back.");
            }
        }
        return changedLines > 0;
    }

    /// <summary>Puts the pre-install original back (repair for a script that was edited badly).</summary>
    public static bool RestoreBackup(string scriptPath, bool dryRun, InstallReport report)
    {
        string bak = SafeFile.BackupPathFor(scriptPath);
        if (!File.Exists(bak)) return false;
        if (!dryRun)
        {
            SafeFile.WriteAtomic(scriptPath, File.ReadAllBytes(bak));
            File.Delete(bak);
        }
        report.Changed($"restored {Path.GetFileName(scriptPath)} from {Path.GetFileName(bak)}", scriptPath);
        return true;
    }
}

/// <summary>
/// Forge and NeoForge style <c>user_jvm_args.txt</c>: one JVM argument (or several) per line, read
/// by <c>java @user_jvm_args.txt</c>. Our agents go on their own lines so removal is exact.
/// </summary>
public static class UserJvmArgsFile
{
    public const string FileName = "user_jvm_args.txt";

    public static bool Patch(string path, IReadOnlyList<string> agentArgPaths, bool byteBuddyFlag, bool dryRun, InstallReport report)
    {
        TextFileLines file = TextFileLines.Read(path);
        string all = string.Join(" ", file.Lines.Where(l => !l.TrimStart().StartsWith('#')));
        string missing = JavaCommandLine.AppendAgents(all, agentArgPaths, byteBuddyFlag, out bool changed);
        if (!changed) { report.Unchanged($"{FileName} already loads the agent"); return false; }
        // AppendAgents returned "<all> <new args>": take just the new tokens, one per line
        string added = missing[all.TrimEnd().Length..].Trim();
        foreach (JavaCommandLine.Token t in JavaCommandLine.Tokenize(added))
        {
            file.Append(t.Raw);
            report.Changed($"{FileName}: added {t.Raw}", path);
        }
        if (!dryRun)
        {
            SafeFile.EnsureBackup(path);
            SafeFile.WriteAtomic(path, file.ToBytes());
        }
        return true;
    }

    public static bool Unpatch(string path, IReadOnlyCollection<string> jarFileNames, bool dryRun, InstallReport report)
    {
        TextFileLines file = TextFileLines.Read(path);
        bool changed = false;
        for (int i = file.Lines.Count - 1; i >= 0; i--)
        {
            string l = file.Lines[i];
            if (l.TrimStart().StartsWith('#')) continue;
            string updated = JavaCommandLine.RemoveAgents(l, jarFileNames, out bool c);
            if (!c) continue;
            changed = true;
            if (updated.Trim().Length == 0) file.RemoveAt(i); else file.Lines[i] = updated;
            report.Changed($"{FileName}: removed {l.Trim()}", path);
        }
        // the flag sits on its own line: drop it once no agent is left in the file
        bool anyAgent = file.Lines.Any(l => !l.TrimStart().StartsWith('#') &&
                                            JavaCommandLine.Tokenize(l).Any(t => JavaCommandLine.AgentPathOf(t) is not null));
        if (changed && !anyAgent)
        {
            for (int i = file.Lines.Count - 1; i >= 0; i--)
                if (file.Lines[i].Trim() == JavaCommandLine.ByteBuddyFlag) { file.RemoveAt(i); report.Changed($"{FileName}: removed {JavaCommandLine.ByteBuddyFlag}", path); }
        }
        byte[] result = file.ToBytes();
        if (changed && !dryRun) SafeFile.WriteAtomic(path, result);
        string bak = SafeFile.BackupPathFor(path);
        if (changed && File.Exists(bak) && File.ReadAllBytes(bak).AsSpan().SequenceEqual(result))
        {
            if (!dryRun) File.Delete(bak);
            report.Changed($"removed {Path.GetFileName(bak)} ({FileName} is back to the original)", bak);
        }
        return changed;
    }
}
