namespace Grc.ContentSync;

/// <summary>Reads and writes the folder layout described in the README.</summary>
public sealed class ContentRepo(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public string SourcesDir => Path.Combine(Root, "sources");
    public string PacksDir => Path.Combine(Root, "packs");
    public string CrosswalksDir => Path.Combine(Root, "crosswalks");

    public List<SourceManifest> LoadSources()
    {
        var list = new List<SourceManifest>();
        foreach (var dir in Directory.GetDirectories(SourcesDir).Order(StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, "source.yaml");
            if (!File.Exists(file)) continue;
            var m = Yaml.Read<SourceManifest>(file);
            m.Folder = Path.GetFileName(dir);
            list.Add(m);
        }
        return list;
    }

    public List<PackManifest> LoadPacks() =>
        Directory.GetFiles(PacksDir, "*.yaml").Order(StringComparer.Ordinal).Select(Yaml.Read<PackManifest>).ToList();

    public string VersionsDir(string sourceId) => Path.Combine(SourcesDir, sourceId, "versions");

    /// <summary>Version folders are dates, so ordinal order is date order.</summary>
    public List<string> Versions(string sourceId)
    {
        var dir = VersionsDir(sourceId);
        return Directory.Exists(dir)
            ? Directory.GetDirectories(dir).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
            : [];
    }

    public string CitationsPath(string sourceId, string version) =>
        Path.Combine(VersionsDir(sourceId), version, "citations.json");

    public CitationSet? Latest(string sourceId)
    {
        var v = Versions(sourceId).LastOrDefault();
        return v is null ? null : Read(sourceId, v);
    }

    public CitationSet Read(string sourceId, string version) =>
        Json.Deserialize<CitationSet>(File.ReadAllText(CitationsPath(sourceId, version)));

    public void Write(CitationSet set, string changesMarkdown)
    {
        var dir = Path.Combine(VersionsDir(set.Source), set.Version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "citations.json"), Json.Serialize(set));
        File.WriteAllText(Path.Combine(dir, "changes.md"), changesMarkdown);
    }

    /// <summary>Automated sources go live (status active) the first time they load; the pull request review gates it.</summary>
    public void SetStatus(SourceManifest source, string status)
    {
        var file = Path.Combine(SourcesDir, source.Folder, "source.yaml");
        var lines = File.ReadAllLines(file).Select(l => l.StartsWith("status:", StringComparison.Ordinal) ? $"status: {status}" : l);
        File.WriteAllLines(file, lines);
        source.Status = status;
    }
}
