using System.Text;
using System.Text.RegularExpressions;

namespace LiveNBT.Setup;

/// <summary>
/// One Java agent jar to install. <see cref="SourceJar"/> is where the jar is now; it is copied to
/// the target under <see cref="FileName"/> (for LiveNBT always <c>livenbt-agent.jar</c>, so the
/// launch arguments never change between versions and an update is just a file swap).
/// </summary>
public sealed record AgentSpec(string SourceJar, string? InstallName = null)
{
    public string FileName => string.IsNullOrWhiteSpace(InstallName) ? Path.GetFileName(SourceJar) : InstallName!;

    /// <summary>True for the LiveNBT agent itself (it also needs a config/livenbt.json with a token).</summary>
    public bool IsLiveNbt => FileName.StartsWith("livenbt-agent", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Reads and edits Java command lines without disturbing anything else on the line: tokens keep
/// their original quoting and spacing, and edits splice text in at exact offsets. Works for shell
/// and batch script lines, panel start commands and launcher JVM-argument strings.
/// </summary>
public static class JavaCommandLine
{
    /// <summary>ByteBuddy refuses to instrument class files newer than it knows without this flag.</summary>
    public const string ByteBuddyFlag = "-Dnet.bytebuddy.experimental=true";

    public readonly record struct Token(int Start, int End, string Raw)
    {
        /// <summary>The token with quote characters removed.</summary>
        public string Value => Raw.Replace("\"", "").Replace("'", "");
    }

    /// <summary>What <see cref="Analyze"/> found on a line that starts a JVM.</summary>
    public sealed record JavaLaunch(
        int JavaToken,
        int JarFlagToken,
        string? JarArgument,
        bool UsesArgFile,
        IReadOnlyList<string> AgentPaths,
        bool HasByteBuddyFlag);

    /// <summary>Splits on whitespace; double- or single-quoted runs stay inside one token.</summary>
    public static List<Token> Tokenize(string line)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < line.Length)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) break;
            int start = i;
            char quote = '\0';
            while (i < line.Length)
            {
                char c = line[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; }
                else if (c is '"' or '\'') quote = c;
                else if (char.IsWhiteSpace(c)) break;
                i++;
            }
            tokens.Add(new Token(start, i, line[start..i]));
        }
        return tokens;
    }

    private static readonly Regex VariableJava = new(
        @"^(\$\{?[A-Za-z_]*JAVA[A-Za-z_]*\}?|%[A-Za-z_]*JAVA[A-Za-z_]*%|\{\{[A-Za-z_]*JAVA[A-Za-z_]*\}\})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True for <c>java</c>, <c>/usr/bin/java</c>, <c>"C:\...\javaw.exe"</c>, <c>$JAVA</c>, <c>%JAVA_PATH%</c> and similar.</summary>
    public static bool IsJavaToken(string value)
    {
        if (value.Length == 0) return false;
        if (VariableJava.IsMatch(value)) return true;
        string name = value[(value.LastIndexOfAny(['/', '\\']) + 1)..].ToLowerInvariant();
        return name is "java" or "java.exe" or "javaw" or "javaw.exe";
    }

    /// <summary>The jar file name of a <c>-javaagent:</c> token, or null if the token is not one.</summary>
    public static string? AgentPathOf(Token t)
    {
        string v = t.Value;
        if (!v.StartsWith("-javaagent:", StringComparison.Ordinal)) return null;
        string path = v["-javaagent:".Length..];
        int eq = path.IndexOf('=');
        return eq >= 0 ? path[..eq] : path;
    }

    private static string FileNameOf(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>Finds a JVM start on the line (a java token followed later by <c>-jar</c>, or by an
    /// <c>@argfile</c>). Returns null if the line does not start Java.</summary>
    public static JavaLaunch? Analyze(string line)
    {
        List<Token> tokens = Tokenize(line);
        int java = tokens.FindIndex(t => IsJavaToken(t.Value));
        if (java < 0) return null;
        int jar = -1;
        bool argFile = false;
        var agents = new List<string>();
        bool flag = false;
        for (int i = java + 1; i < tokens.Count; i++)
        {
            string v = tokens[i].Value;
            if (v == "-jar") { jar = i; break; }
            if (v.StartsWith('@')) argFile = true;
            if (AgentPathOf(tokens[i]) is { } p) agents.Add(p);
            if (v == ByteBuddyFlag) flag = true;
        }
        if (jar < 0 && !argFile) return null;
        string? jarArg = jar >= 0 && jar + 1 < tokens.Count ? tokens[jar + 1].Value : null;
        return new JavaLaunch(java, jar, jarArg, argFile, agents, flag);
    }

    /// <summary>True if the line or argument string already loads an agent with this file name.</summary>
    public static bool HasAgent(string args, string jarFileName) =>
        Tokenize(args).Any(t => AgentPathOf(t) is { } p && FileNameOf(p).Equals(jarFileName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Formats a <c>-javaagent:</c> argument, quoting it when the path contains a space.</summary>
    public static string AgentArg(string path) => path.Contains(' ') ? $"\"-javaagent:{path}\"" : $"-javaagent:{path}";

    /// <summary>
    /// Inserts <c>-javaagent:</c> arguments (and the ByteBuddy flag) immediately before <c>-jar</c>.
    /// Agents already present (matched by file name, any path) are skipped, so this is idempotent.
    /// Returns null when the line is not a <c>java ... -jar</c> line.
    /// </summary>
    public static string? InsertAgents(string line, IReadOnlyList<string> agentPaths, bool addByteBuddyFlag, out bool changed)
    {
        changed = false;
        JavaLaunch? launch = Analyze(line);
        if (launch is null || launch.JarFlagToken < 0) return null;
        string insert = BuildMissing(line, agentPaths, addByteBuddyFlag && !launch.HasByteBuddyFlag && !line.Contains(ByteBuddyFlag));
        if (insert.Length == 0) return line;
        Token jarFlag = Tokenize(line)[launch.JarFlagToken];
        changed = true;
        return line[..jarFlag.Start] + insert + " " + line[jarFlag.Start..];
    }

    /// <summary>Appends missing agent arguments to the end of a JVM argument string (launcher profiles,
    /// panel JVM fields, <c>JAVA_OPTS</c>). Idempotent.</summary>
    public static string AppendAgents(string args, IReadOnlyList<string> agentPaths, bool addByteBuddyFlag, out bool changed)
    {
        string insert = BuildMissing(args, agentPaths, addByteBuddyFlag && !args.Contains(ByteBuddyFlag));
        changed = insert.Length > 0;
        if (!changed) return args;
        string trimmed = args.TrimEnd();
        return trimmed.Length == 0 ? insert : trimmed + " " + insert;
    }

    private static string BuildMissing(string existing, IReadOnlyList<string> agentPaths, bool addFlag)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in agentPaths)
        {
            string name = FileNameOf(p);
            if (!seen.Add(name) || HasAgent(existing, name)) continue;
            parts.Add(AgentArg(p));
        }
        // the flag only travels with a new agent: if every agent was already there, the line is left alone
        if (parts.Count > 0 && addFlag) parts.Add(ByteBuddyFlag);
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Removes the <c>-javaagent:</c> arguments for these jar file names. When no agent is left on the
    /// line afterwards, the ByteBuddy flag is removed too (it only exists for agents). Spacing around
    /// the removed tokens collapses to what was there before the install.
    /// </summary>
    public static string RemoveAgents(string args, IReadOnlyCollection<string> jarFileNames, out bool changed)
    {
        changed = false;
        string result = args;
        // remove matching agents one at a time (offsets shift after each splice)
        while (true)
        {
            List<Token> tokens = Tokenize(result);
            int idx = tokens.FindIndex(t => AgentPathOf(t) is { } p &&
                                            jarFileNames.Any(n => FileNameOf(p).Equals(n, StringComparison.OrdinalIgnoreCase)));
            if (idx < 0) break;
            result = Splice(result, tokens[idx]);
            changed = true;
        }
        if (changed && !Tokenize(result).Any(t => AgentPathOf(t) is not null))
        {
            List<Token> tokens = Tokenize(result);
            int f = tokens.FindIndex(t => t.Value == ByteBuddyFlag);
            if (f >= 0) result = Splice(result, tokens[f]);
        }
        return result;
    }

    /// <summary>The value of a <c>-Dname=value</c> system property on the line, or null.</summary>
    public static string? PropertyValue(string args, string name)
    {
        string prefix = "-D" + name + "=";
        return Tokenize(args).Select(t => t.Value).FirstOrDefault(v => v.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
    }

    /// <summary>Formats <c>-Dname=value</c>, quoted when the value has a space.</summary>
    public static string PropertyArg(string name, string value) => value.Contains(' ') ? $"\"-D{name}={value}\"" : $"-D{name}={value}";

    /// <summary>Appends <c>-Dname=value</c> unless the property is already set (to any value). Idempotent.</summary>
    public static string AppendProperty(string args, string name, string value, out bool changed)
    {
        changed = PropertyValue(args, name) is null;
        if (!changed) return args;
        string trimmed = args.TrimEnd();
        return (trimmed.Length == 0 ? "" : trimmed + " ") + PropertyArg(name, value);
    }

    /// <summary>Removes every <c>-Dname=...</c> token, keeping the spacing of the rest.</summary>
    public static string RemoveProperty(string args, string name, out bool changed)
    {
        changed = false;
        string prefix = "-D" + name + "=";
        string result = args;
        while (true)
        {
            List<Token> tokens = Tokenize(result);
            int idx = tokens.FindIndex(t => t.Value.StartsWith(prefix, StringComparison.Ordinal));
            if (idx < 0) return result;
            result = Splice(result, tokens[idx]);
            changed = true;
        }
    }

    /// <summary>Cuts one token plus the whitespace after it (or before it, at the end of the text).</summary>
    private static string Splice(string s, Token t)
    {
        int start = t.Start, end = t.End;
        int after = end;
        while (after < s.Length && s[after] is ' ' or '\t') after++;
        if (after > end && after < s.Length) end = after;
        else
        {
            int before = start;
            while (before > 0 && s[before - 1] is ' ' or '\t') before--;
            start = before;
            if (end < s.Length) end = after;
        }
        return s[..start] + s[end..];
    }

    /// <summary>Joins arguments into a display string (quotes only where needed).</summary>
    public static string Join(IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        foreach (string a in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(a.Contains(' ') && !a.StartsWith('"') ? "\"" + a + "\"" : a);
        }
        return sb.ToString();
    }
}
