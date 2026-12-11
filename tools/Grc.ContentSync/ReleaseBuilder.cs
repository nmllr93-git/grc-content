using System.IO.Compression;

namespace Grc.ContentSync;

/// <summary>
/// Builds the file the product imports: grc-content-{release}.zip with the latest version of every
/// active source, the packs, the crosswalks, a manifest.json and SHA256SUMS.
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
            }
            entries.Add(new { id = s.Id, name = s.Name, contentLevel = s.ContentLevel, status = s.Status, version, mappable = mappableCount, sha256 = sha });
        }

        CopyDir(repo.PacksDir, Path.Combine(stage, "packs"));
        CopyDir(repo.CrosswalksDir, Path.Combine(stage, "crosswalks"));

        File.WriteAllText(Path.Combine(stage, "manifest.json"), Json.Serialize(new
        {
            release,
            createdAt = DateTimeOffset.UtcNow,
            sources = entries,
            packs = repo.LoadPacks().Select(p => new { p.Id, p.Name, p.Sources }),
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
