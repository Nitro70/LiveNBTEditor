using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace LiveNBT.App.Mods;

/// <summary>One jar in the library.</summary>
public sealed record LibraryEntry(string Path, bool Enabled, string? Source, DateTime AddedUtc)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// The agent mod library: jars in %APPDATA%\LiveNBT\mods (enabled) and its disabled\ subfolder.
/// A small sources.json remembers where each jar came from (a file or a URL). Nothing in here
/// ever runs a jar; it only copies, moves and deletes files.
/// </summary>
public sealed class ModLibrary
{
    private const string DisabledDir = "disabled";
    private const string DownloadsDir = ".downloads";
    private const string SourcesFile = "sources.json";
    public const long MaxDownloadBytes = 256L * 1024 * 1024;

    public string Root { get; }

    public ModLibrary(string? root = null)
    {
        Root = root ?? DefaultRoot;
    }

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiveNBT", "mods");

    public string DisabledRoot => Path.Combine(Root, DisabledDir);

    public IReadOnlyList<LibraryEntry> List()
    {
        Dictionary<string, SourceInfo> sources = LoadSources();
        var list = new List<LibraryEntry>();
        void Scan(string dir, bool enabled)
        {
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.EnumerateFiles(dir, "*.jar"))
            {
                sources.TryGetValue(Path.GetFileName(f), out SourceInfo? s);
                list.Add(new LibraryEntry(f, enabled, s?.Source, s?.AddedUtc ?? File.GetCreationTimeUtc(f)));
            }
        }
        Scan(Root, true);
        Scan(DisabledRoot, false);
        return list.OrderBy(e => e.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Copies a jar into the library (enabled). If the identical file (same SHA-256) is already
    /// there, returns that entry instead of adding a duplicate. A different file with the same
    /// name gets a " (2)" style suffix, unless <paramref name="replaceSameName"/> is set (used for
    /// developer rebuilds), in which case the old file with that name is overwritten in place.
    /// </summary>
    public LibraryEntry Add(string sourcePath, string? sourceLabel = null, bool replaceSameName = false)
    {
        Directory.CreateDirectory(Root);
        string sha = ModInspector.ComputeSha256(sourcePath);
        foreach (LibraryEntry e in List())
            if (new FileInfo(e.Path).Length == new FileInfo(sourcePath).Length && ModInspector.ComputeSha256(e.Path) == sha)
                return e;

        string name = SafeFileName(Path.GetFileName(sourcePath));
        if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) name += ".jar";
        string dst;
        LibraryEntry? same = replaceSameName
            ? List().FirstOrDefault(e => string.Equals(e.FileName, name, StringComparison.OrdinalIgnoreCase))
            : null;
        if (same is not null)
        {
            File.Copy(sourcePath, same.Path, overwrite: true);
            dst = same.Path;
        }
        else
        {
            dst = UniquePath(name);
            File.Copy(sourcePath, dst);
        }
        var sources = LoadSources();
        sources[Path.GetFileName(dst)] = new SourceInfo(sourceLabel ?? sourcePath, DateTime.UtcNow);
        SaveSources(sources);
        return new LibraryEntry(dst, same?.Enabled ?? true, sourceLabel ?? sourcePath, DateTime.UtcNow);
    }

    public LibraryEntry SetEnabled(LibraryEntry entry, bool enabled)
    {
        if (entry.Enabled == enabled) return entry;
        string targetDir = enabled ? Root : DisabledRoot;
        Directory.CreateDirectory(targetDir);
        string dst = Path.Combine(targetDir, entry.FileName);
        if (File.Exists(dst)) throw new IOException($"{entry.FileName} already exists in {(enabled ? "the library" : "the disabled folder")}.");
        File.Move(entry.Path, dst);
        return entry with { Path = dst, Enabled = enabled };
    }

    /// <summary>Removes the jar from the library (to the Recycle Bin when possible).</summary>
    public void Remove(LibraryEntry entry, bool recycle = true)
    {
        if (File.Exists(entry.Path))
        {
            bool done = false;
            if (recycle)
            {
                try
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(entry.Path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    done = true;
                }
                catch { /* no recycle bin (network drive and so on): delete instead */ }
            }
            if (!done && File.Exists(entry.Path)) File.Delete(entry.Path);
        }
        var sources = LoadSources();
        if (sources.Remove(entry.FileName)) SaveSources(sources);
    }

    /// <summary>
    /// Downloads a URL into a staging folder and returns the staged file. It is NOT added to the
    /// library and NOT run: the caller shows the SHA-256 and inspection, and only on the user's
    /// confirmation calls <see cref="Add"/> and then <see cref="DiscardStaged"/>.
    /// </summary>
    public async Task<string> DownloadToStagingAsync(string url, HttpClient http, IProgress<long>? progress = null,
        CancellationToken cancel = default)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("Paste a direct http or https link to a .jar file.");

        string dir = Path.Combine(Root, DownloadsDir);
        Directory.CreateDirectory(dir);
        using HttpResponseMessage resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel);
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentLength is > MaxDownloadBytes)
            throw new IOException("The file is larger than 256 MB, which is far too big for a mod.");
        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (mediaType is "text/html")
            throw new IOException("That link opens a web page, not a jar file. Use the direct download link (often the one behind the Download button).");

        string name = resp.Content.Headers.ContentDisposition?.FileNameStar
                      ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                      ?? Path.GetFileName(Uri.UnescapeDataString(resp.RequestMessage?.RequestUri?.AbsolutePath ?? uri.AbsolutePath));
        name = SafeFileName(string.IsNullOrWhiteSpace(name) ? "download.jar" : name);
        if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) name += ".jar";
        string dst = Path.Combine(dir, name);

        await using (Stream src = await resp.Content.ReadAsStreamAsync(cancel))
        await using (FileStream fs = File.Create(dst))
        {
            var buf = new byte[81920];
            long total = 0;
            int n;
            while ((n = await src.ReadAsync(buf, cancel)) > 0)
            {
                total += n;
                if (total > MaxDownloadBytes) throw new IOException("The file is larger than 256 MB, which is far too big for a mod.");
                await fs.WriteAsync(buf.AsMemory(0, n), cancel);
                progress?.Report(total);
            }
        }
        return dst;
    }

    public void DiscardStaged(string stagedPath)
    {
        try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { /* best effort */ }
    }

    private string UniquePath(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        string candidate = Path.Combine(Root, name);
        for (int i = 2; File.Exists(candidate) || File.Exists(Path.Combine(DisabledRoot, Path.GetFileName(candidate))); i++)
            candidate = Path.Combine(Root, $"{stem} ({i}){ext}");
        return candidate;
    }

    public static string SafeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimStart('.');
        return name.Length == 0 ? "mod.jar" : name;
    }

    private sealed record SourceInfo(string Source, DateTime AddedUtc);

    private Dictionary<string, SourceInfo> LoadSources()
    {
        try
        {
            string f = Path.Combine(Root, SourcesFile);
            if (!File.Exists(f)) return new(StringComparer.OrdinalIgnoreCase);
            var d = JsonSerializer.Deserialize<Dictionary<string, SourceInfo>>(File.ReadAllText(f));
            return d is null ? new(StringComparer.OrdinalIgnoreCase) : new(d, StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private void SaveSources(Dictionary<string, SourceInfo> sources)
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, SourcesFile),
                JsonSerializer.Serialize(sources, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* the source note is a nicety; the jar itself is what matters */ }
    }
}
