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

    // ---- Crosswalks: crosswalks/{id}/crosswalk.yaml and crosswalks/{id}/versions/{date}/links.json ----

    public List<CrosswalkManifest> LoadCrosswalks()
    {
        var list = new List<CrosswalkManifest>();
        if (!Directory.Exists(CrosswalksDir)) return list;
        foreach (var dir in Directory.GetDirectories(CrosswalksDir).Order(StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, "crosswalk.yaml");
            if (!File.Exists(file)) continue;
            var m = Yaml.Read<CrosswalkManifest>(file);
            m.Folder = Path.GetFileName(dir);
            list.Add(m);
        }
        return list;
    }

    public string CrosswalkVersionsDir(string id) => Path.Combine(CrosswalksDir, id, "versions");

    public List<string> CrosswalkVersions(string id)
    {
        var dir = CrosswalkVersionsDir(id);
        return Directory.Exists(dir)
            ? Directory.GetDirectories(dir).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
            : [];
    }

    public string LinksPath(string id, string version) => Path.Combine(CrosswalkVersionsDir(id), version, "links.json");

    public CrosswalkSet ReadCrosswalk(string id, string version) =>
        Json.Deserialize<CrosswalkSet>(File.ReadAllText(LinksPath(id, version)));

    public CrosswalkSet? LatestCrosswalk(string id)
    {
        var v = CrosswalkVersions(id).LastOrDefault();
        return v is null ? null : ReadCrosswalk(id, v);
    }

    public void WriteCrosswalk(CrosswalkSet set, string changesMarkdown)
    {
        var dir = Path.Combine(CrosswalkVersionsDir(set.Crosswalk), set.Version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "links.json"), Json.Serialize(set));
        File.WriteAllText(Path.Combine(dir, "changes.md"), changesMarkdown);
    }

    /// <summary>A bundled crosswalk goes live the first time sync loads it, like a source.</summary>
    public void SetStatus(CrosswalkManifest crosswalk, string status)
    {
        var file = Path.Combine(CrosswalksDir, crosswalk.Folder, "crosswalk.yaml");
        var lines = File.ReadAllLines(file).Select(l => l.StartsWith("status:", StringComparison.Ordinal) ? $"status: {status}" : l);
        File.WriteAllLines(file, lines);
        crosswalk.Status = status;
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
