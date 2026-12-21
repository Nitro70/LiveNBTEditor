using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace LiveNBT.App.Mods;

/// <summary>Remembers which mod (by SHA-256) was injected into which game process this session.</summary>
public static class InjectionTracker
{
    private static readonly Dictionary<int, Dictionary<string, DateTime>> Injected = [];
    private static readonly object Gate = new();

    public static void Record(int pid, string sha256)
    {
        lock (Gate)
        {
            if (!Injected.TryGetValue(pid, out var set)) Injected[pid] = set = new(StringComparer.OrdinalIgnoreCase);
            set[sha256] = DateTime.Now;
        }
    }

    public static DateTime? InjectedAt(int pid, string sha256)
    {
        lock (Gate) return Injected.TryGetValue(pid, out var set) && set.TryGetValue(sha256, out DateTime t) ? t : null;
    }

    /// <summary>How many different jars were injected into this process this session.</summary>
    public static int CountFor(int pid)
    {
        lock (Gate) return Injected.TryGetValue(pid, out var set) ? set.Count : 0;
    }

    public static void Clear()
    {
        lock (Gate) Injected.Clear();
    }
}

/// <summary>
/// The <c>-javaagent:</c> argument for a jar, safe to paste into a launcher's JVM arguments. Launchers
/// split those arguments on spaces and many keep quotes literally, so a jar path with a space is
/// copied to a space-free folder (ProgramData\LiveNBT\agents) and that path is used instead.
/// </summary>
public static class JavaAgentArgument
{
    public static string DefaultSpaceFreeDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LiveNBT", "agents");

    /// <param name="note">Set when the jar was copied: says where and why, for a toast.</param>
    public static string For(string jarPath, out string? note, string? spaceFreeDir = null)
    {
        note = null;
        if (!jarPath.Contains(' ')) return "-javaagent:" + jarPath;
        string dir = spaceFreeDir ?? DefaultSpaceFreeDir;
        if (dir.Contains(' '))
        {
            note = "The jar path has spaces and there is no space-free folder to copy it to, so the path is quoted. If the launcher rejects it, move the jar to a folder without spaces.";
            return $"-javaagent:\"{jarPath}\"";
        }
        try
        {
            string name = Path.GetFileName(jarPath).Replace(' ', '-');
            string placed = Services.AgentJarFiles.EnsureCopy(File.ReadAllBytes(jarPath), dir, name);
            note = $"The jar's path has spaces, which launchers split apart, so LiveNBT copied it to {placed} and used that path.";
            return "-javaagent:" + placed;
        }
        catch (Exception e)
        {
            note = "The jar path has spaces and copying it to a space-free folder failed (" + e.Message + "), so the path is quoted.";
            return $"-javaagent:\"{jarPath}\"";
        }
    }
}

/// <summary>Builds a Gradle agent mod project (for "Rebuild and inject") and finds the jar it made.</summary>
public static class ModBuilder
{
    public sealed record BuildResult(bool Ok, string Log, string? Jar, string Message);

    public static bool LooksLikeGradleProject(string dir) =>
        File.Exists(Path.Combine(dir, "gradlew.bat")) && (File.Exists(Path.Combine(dir, "build.gradle")) || File.Exists(Path.Combine(dir, "build.gradle.kts")));

    public static async Task<BuildResult> BuildAsync(string projectDir, Action<string>? onLine = null, CancellationToken cancel = default)
    {
        if (!LooksLikeGradleProject(projectDir))
            return new BuildResult(false, "", null, "That folder has no gradlew.bat and build.gradle. Pick the folder of a project made from the template.");

        string? javaHome = FindJdkForGradle();
        var psi = new ProcessStartInfo
        {
            // the full path: Windows may be set to not run programs from the current folder
            FileName = Path.Combine(projectDir, "gradlew.bat"),
            WorkingDirectory = projectDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--no-daemon");
        psi.ArgumentList.Add("--console=plain");
        psi.ArgumentList.Add("build");
        if (javaHome is not null) psi.Environment["JAVA_HOME"] = javaHome;

        var log = new System.Text.StringBuilder();
        void Line(string? s)
        {
            if (s is null) return;
            lock (log) log.AppendLine(s);
            onLine?.Invoke(s);
        }
        Line(javaHome is null
            ? "No JDK 17 to 24 found for Gradle; using whatever Java is on PATH."
            : "Running Gradle with JAVA_HOME=" + javaHome);

        DateTime started = DateTime.UtcNow;
        int exit;
        try
        {
            using var p = Process.Start(psi)!;
            p.OutputDataReceived += (_, e) => Line(e.Data);
            p.ErrorDataReceived += (_, e) => Line(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            try { await p.WaitForExitAsync(cancel); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
            exit = p.ExitCode;
        }
        catch (OperationCanceledException) { return new BuildResult(false, log.ToString(), null, "Build cancelled."); }
        catch (Exception e) { return new BuildResult(false, log.ToString(), null, "Could not start Gradle: " + e.Message); }

        string text = log.ToString();
        if (exit != 0)
        {
            string hint = Regex.IsMatch(text, "Unsupported class file major version|Could not determine java version", RegexOptions.IgnoreCase)
                ? " Gradle 8.12 must run on Java 17 to 24: install JDK 21 and try again."
                : "";
            return new BuildResult(false, text, null, "The build failed (exit code " + exit + ")." + hint);
        }

        string? jar = FindBuiltJar(projectDir, started.AddSeconds(-5));
        return jar is null
            ? new BuildResult(false, text, null, "The build finished but no mod jar was found in build/libs.")
            : new BuildResult(true, text, jar, "Built " + Path.GetFileName(jar));
    }

    /// <summary>The shaded mod jar in build/libs: newest jar without a -slim, -sources, -javadoc or -dev suffix.</summary>
    public static string? FindBuiltJar(string projectDir, DateTime? notBeforeUtc = null)
    {
        string libs = Path.Combine(projectDir, "build", "libs");
        if (!Directory.Exists(libs)) return null;
        return Directory.EnumerateFiles(libs, "*.jar")
            .Where(f => !Regex.IsMatch(Path.GetFileNameWithoutExtension(f), "-(slim|sources|javadoc|dev|plain)$", RegexOptions.IgnoreCase))
            .Select(f => new FileInfo(f))
            .Where(f => notBeforeUtc is null || f.LastWriteTimeUtc >= notBeforeUtc)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }

    /// <summary>Gradle 8.12 runs on Java 17 to 24. Prefer JAVA_HOME if it fits, else look in the usual install folders, preferring 21.</summary>
    public static string? FindJdkForGradle()
    {
        static int? Major(string home)
        {
            try
            {
                string release = Path.Combine(home, "release");
                if (!File.Exists(release) || !File.Exists(Path.Combine(home, "bin", "java.exe"))) return null;
                Match m = Regex.Match(File.ReadAllText(release), @"JAVA_VERSION=""(\d+)(?:\.(\d+))?");
                if (!m.Success) return null;
                int major = int.Parse(m.Groups[1].Value);
                return major == 1 && m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : major;
            }
            catch { return null; }
        }
        static bool Fits(int? v) => v is >= 17 and <= 24;

        string? env = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(env) && Fits(Major(env))) return env;

        var roots = new List<string>();
        foreach (string pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"C:\Program Files" }.Distinct())
            foreach (string vendor in new[] { "Java", "Eclipse Adoptium", "Microsoft", "Zulu", "Amazon Corretto", "BellSoft", "Semeru" })
                roots.Add(Path.Combine(pf, vendor));
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jdks"));

        var found = new List<(string Home, int Major)>();
        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (string home in Directory.EnumerateDirectories(root))
                if (Major(home) is { } v && Fits(v)) found.Add((home, v));
        }
        return found.OrderBy(f => Math.Abs(f.Major - 21)).ThenByDescending(f => f.Home, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Home).FirstOrDefault();
    }
}
