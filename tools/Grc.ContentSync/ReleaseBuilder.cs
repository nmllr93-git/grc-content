using System.IO.Compression;

namespace Grc.ContentSync;

/// <summary>
/// Builds the file the product imports: grc-content-{release}.zip with the latest version of every
/// active source, the packs, the bundled crosswalks' latest links, a manifest.json and SHA256SUMS.
/// </summary>
public static class ReleaseBuilder
{
    public static string Build(ContentRepo repo, string release, string outDir)
    {
        var name = $"grc-content-{release}";
        var stage = Path.Combine(outDir, name);
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        Directory.CreateDirectory(stage);

        var entries = new List<object>();
        var shipped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in repo.LoadSources().Where(s => s.Status != "planned"))
        {
            var version = repo.Versions(s.Id).LastOrDefault();
            var dest = Path.Combine(stage, "sources", s.Id);
            Directory.CreateDirectory(dest);
            File.Copy(Path.Combine(repo.SourcesDir, s.Folder, "source.yaml"), Path.Combine(dest, "source.yaml"));
            string? sha = null;
            int? mappableCount = null;
            if (version is not null)
            {
                var file = Path.Combine(dest, "citations.json");
                var set = repo.Read(s.Id, version);
                var mappable = Mappability.Mappable(s, set.Items);
                foreach (var c in set.Items) c.Mappable = mappable.Contains(c.Id);
                File.WriteAllText(file, Json.Serialize(set));
                sha = Hashing.Sha256(File.ReadAllBytes(file));
                mappableCount = mappable.Count;
                shipped.Add(s.Id);
            }
            entries.Add(new { id = s.Id, name = s.Name, shortName = s.ShortName, contentLevel = s.ContentLevel, status = s.Status, version, mappable = mappableCount, sha256 = sha });
        }

        CopyDir(repo.PacksDir, Path.Combine(stage, "packs"));

        // Crosswalks: the latest links of each bundled one whose sources ship; customer-import ones
        // are listed (so the product can say where to get them) but carry no links.
        var crosswalks = new List<object>();
        foreach (var x in repo.LoadCrosswalks().Where(x => x.Status != "planned" || x.Distribution == "customer-import"))
        {
            string? version = null, sha = null;
            int? links = null;
            if (x.Distribution == "bundled" && shipped.Contains(x.From) && shipped.Contains(x.To) && repo.LatestCrosswalk(x.Id) is { } set)
            {
                var dest = Path.Combine(stage, "crosswalks", x.Id);
                Directory.CreateDirectory(dest);
                var file = Path.Combine(dest, "links.json");
                File.WriteAllText(file, Json.Serialize(set));
                version = set.Version;
                links = set.Links.Count;
                sha = Hashing.Sha256(File.ReadAllBytes(file));
            }
            else if (x.Distribution == "bundled")
            {
                continue;
            }
            crosswalks.Add(new
            {
                id = x.Id, name = x.Name, from = x.From, to = x.To, publisher = x.Publisher, officialUrl = x.OfficialUrl,
                license = x.License, distribution = x.Distribution, notes = x.Notes, version, links, sha256 = sha,
            });
        }

        File.WriteAllText(Path.Combine(stage, "manifest.json"), Json.Serialize(new
        {
            release,
            createdAt = DateTimeOffset.UtcNow,
            sources = entries,
            packs = repo.LoadPacks().Select(p => new { p.Id, p.Name, p.Sources }),
            crosswalks,
        }));

        var sums = Directory.GetFiles(stage, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(stage, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .Select(rel => $"{Hashing.Sha256(File.ReadAllBytes(Path.Combine(stage, rel)))}  {rel}");
        File.WriteAllLines(Path.Combine(stage, "SHA256SUMS"), sums);

        var zip = Path.Combine(outDir, name + ".zip");
        if (File.Exists(zip)) File.Delete(zip);
        ZipFile.CreateFromDirectory(stage, zip, CompressionLevel.Optimal, includeBaseDirectory: false);
        return zip;
    }

    private static void CopyDir(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
    }
}
