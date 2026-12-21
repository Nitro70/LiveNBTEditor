using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace LiveNBT.App.Mods;

/// <summary>
/// Creates a new agent mod project from templates/agent-mod (embedded in the app at build time).
/// The template is a real, buildable project; creating a copy replaces its example id, name and
/// package with the user's.
/// </summary>
public static class ModTemplate
{
    public const string TemplateId = "always_day";
    public const string TemplateName = "Always Day";
    public const string TemplatePackage = "com.example.alwaysday";
    private const string ResourcePrefix = "AgentModTemplate/";

    private static readonly HashSet<string> JavaKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "assert", "boolean", "break", "byte", "case", "catch", "char", "class", "const", "continue", "default",
        "do", "double", "else", "enum", "extends", "final", "finally", "float", "for", "goto", "if", "implements", "import",
        "instanceof", "int", "interface", "long", "native", "new", "package", "private", "protected", "public", "return",
        "short", "static", "strictfp", "super", "switch", "synchronized", "this", "throw", "throws", "transient", "try",
        "void", "volatile", "while", "true", "false", "null", "var", "record", "yield",
    };

    /// <summary>Returns a problem description, or null when the values are usable.</summary>
    public static string? Validate(string id, string name, string package)
    {
        if (!Regex.IsMatch(id ?? "", "^[a-z][a-z0-9_]{1,63}$"))
            return "The id must start with a letter and use only lowercase letters, digits and underscores (for example my_mod).";
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.IndexOfAny(['"', '\\', '\r', '\n', '$', '{', '}']) >= 0)
            return "The name must be 1 to 64 characters, without quotes, backslashes, braces or $.";
        if (!Regex.IsMatch(package ?? "", @"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$"))
            return "The package must be lowercase words joined by dots, at least two parts (for example com.yourname.mymod).";
        if (package!.Split('.').Any(JavaKeywords.Contains))
            return "A part of the package is a Java keyword. Pick another word.";
        if (package == TemplatePackage || package.StartsWith("dev.nitro.livenbt", StringComparison.Ordinal))
            return "Pick your own package. Two agent mods with the same package would clash inside the game.";
        return null;
    }

    /// <summary>Suggests a package from an id: my_mod becomes com.example.mymod.</summary>
    public static string SuggestPackage(string id)
    {
        string last = Regex.Replace((id ?? "").ToLowerInvariant(), "[^a-z0-9]", "");
        if (last.Length == 0 || !char.IsLetter(last[0]) || JavaKeywords.Contains(last)) last = "mymod";
        return "com.example." + last;
    }

    /// <summary>The template files: (relative path with '/' separators, content). Embedded first, then a source checkout.</summary>
    public static IReadOnlyList<(string RelativePath, byte[] Content)> LoadTemplateFiles()
    {
        var files = new List<(string, byte[])>();
        Assembly asm = typeof(ModTemplate).Assembly;
        foreach (string res in asm.GetManifestResourceNames())
        {
            string norm = res.Replace('\\', '/');
            if (!norm.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            using Stream s = asm.GetManifestResourceStream(res)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            files.Add((norm[ResourcePrefix.Length..], ms.ToArray()));
        }
        if (files.Count > 0) return files;

        if (FindTemplateFolder() is { } dir)
            foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                if (rel.StartsWith("build/", StringComparison.Ordinal) || rel.StartsWith(".gradle/", StringComparison.Ordinal)) continue;
                files.Add((rel, File.ReadAllBytes(f)));
            }
        return files;
    }

    private static string? FindTemplateFolder()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir is not null; i++, dir = Path.GetDirectoryName(dir))
        {
            string candidate = Path.Combine(dir, "templates", "agent-mod");
            if (File.Exists(Path.Combine(candidate, "build.gradle"))) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Writes a new project into <paramref name="destination"/> (which must be empty or not exist).
    /// Returns the number of files written.
    /// </summary>
    public static int Create(string destination, string id, string name, string package,
        IReadOnlyList<(string RelativePath, byte[] Content)>? files = null)
    {
        if (Validate(id, name, package) is { } problem) throw new ArgumentException(problem);
        files ??= LoadTemplateFiles();
        if (files.Count == 0) throw new FileNotFoundException("The agent mod template is not included in this build of LiveNBT.");
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new IOException("The folder is not empty. Pick an empty folder or a new folder name.");

        string fromPath = TemplatePackage.Replace('.', '/'), toPath = package.Replace('.', '/');
        int written = 0;
        foreach ((string rel, byte[] content) in files)
        {
            string outRel = rel.Replace(fromPath, toPath, StringComparison.Ordinal);
            string outFile = Path.GetFullPath(Path.Combine(destination, outRel.Replace('/', Path.DirectorySeparatorChar)));
            if (!outFile.StartsWith(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)) continue;   // never write outside
            Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
            byte[] data = IsText(rel) ? Encoding.UTF8.GetBytes(Substitute(Encoding.UTF8.GetString(content), id, name, package)) : content;
            File.WriteAllBytes(outFile, data);
            written++;
        }
        return written;
    }

    public static string Substitute(string text, string id, string name, string package) => text
        .Replace(TemplatePackage, package, StringComparison.Ordinal)
        .Replace(TemplatePackage.Replace('.', '/'), package.Replace('.', '/'), StringComparison.Ordinal)
        .Replace(TemplateId, id, StringComparison.Ordinal)
        .Replace(TemplateName, name, StringComparison.Ordinal);

    private static bool IsText(string rel)
    {
        string file = rel[(rel.LastIndexOf('/') + 1)..];
        if (file is "gradlew" or ".gitignore") return true;
        return Path.GetExtension(file).ToLowerInvariant() is ".java" or ".gradle" or ".properties" or ".json" or ".md" or ".bat" or ".txt" or ".kts";
    }
}
