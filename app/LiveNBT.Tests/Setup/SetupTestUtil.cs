using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;

namespace LiveNBT.Tests.Setup;

/// <summary>A throwaway folder, deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "livenbt-setup-tests", Guid.NewGuid().ToString("N")[..10]);

    public TempDir() => Directory.CreateDirectory(Path);

    public string Sub(params string[] parts)
    {
        string p = System.IO.Path.Combine([Path, .. parts]);
        Directory.CreateDirectory(p);
        return p;
    }

    public string File(string relative, string content)
    {
        string p = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllBytes(p, Encoding.UTF8.GetBytes(content));
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ }
    }
}

internal static class FakeJars
{
    /// <summary>A jar with a Premain-Class manifest (what -javaagent needs).</summary>
    public static string Agent(string path, string premain = "dev.example.Agent", string filler = "")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(zip, "META-INF/MANIFEST.MF", $"Manifest-Version: 1.0\r\nPremain-Class: {premain}\r\nAgent-Class: {premain}\r\n\r\n");
        Write(zip, "dev/example/Agent.class", "fake" + filler);
        return path;
    }

    /// <summary>A 26.x bundler-style server jar with version.json at the root.</summary>
    public static string Server(string path, string id)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(zip, "version.json", $"{{ \"id\": \"{id}\", \"name\": \"{id}\", \"java_version\": 25 }}");
        Write(zip, "META-INF/MANIFEST.MF", "Manifest-Version: 1.0\r\nMain-Class: net.minecraft.bundler.Main\r\n\r\n");
        Write(zip, "META-INF/versions.list", $"abc\t{id}\t{id}/server-{id}.jar");
        return path;
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var s = zip.CreateEntry(name).Open();
        byte[] b = Encoding.UTF8.GetBytes(content);
        s.Write(b, 0, b.Length);
    }
}

internal static class Fixtures
{
    public static string Read(string name, [CallerFilePath] string here = "") =>
        System.IO.File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "Fixtures", name));
}
