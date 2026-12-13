namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads a hand-curated source (loader type "manual"): sources/{id}/manual-citations.json holds
/// { "version": "yyyy-MM-dd", "items": [...] } in the same citation shape as a citations.json,
/// minus the envelope. The curator edits that file and bumps its version; sync then writes an
/// immutable version folder exactly like an automated loader, so versions/ is still never
/// hand-edited. Order comes from the items' order in the file.
/// </summary>
public sealed class ManualLoader(string sourcesDir) : ILoader
{
    public Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var path = Path.Combine(sourcesDir, source.Folder, "manual-citations.json");
        if (!File.Exists(path))
        {
            // Not curated yet: a planned manual source is skipped by sync, not a failure.
            // (An active source missing its file is a real error and fails loudly.)
            if (source.Status == "planned")
            {
                throw new ManualNotCuratedException(source.Id);
            }
            throw new InvalidDataException($"{source.Id}: manual loader needs {path} (curated citations).");
        }
        var bytes = File.ReadAllBytes(path);
        // Tolerate a UTF-8 byte-order mark (common from Windows editors).
        var manual = Json.Deserialize<ManualSet>(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
        if (string.IsNullOrWhiteSpace(manual.Version))
        {
            throw new InvalidDataException($"{source.Id}: manual-citations.json needs a version (yyyy-MM-dd).");
        }
        if (manual.Items.Count == 0)
        {
            throw new InvalidDataException($"{source.Id}: manual-citations.json has no items.");
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<Citation>(manual.Items.Count);
        for (var i = 0; i < manual.Items.Count; i++)
        {
            var item = manual.Items[i];
            if (!seen.Add(item.Id))
            {
                throw new InvalidDataException($"{source.Id}: duplicate citation id '{item.Id}' in manual-citations.json.");
            }
            items.Add(new Citation
            {
                Id = item.Id, Parent = item.Parent, Kind = item.Kind, Label = item.Label,
                Title = item.Title, Text = item.Text, Guidance = item.Guidance,
                Order = i + 1, Props = item.Props,
            });
        }

        return Task.FromResult(new CitationSet
        {
            Source = source.Id,
            Version = manual.Version,
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = source.OfficialUrl,
                Sha256 = Hashing.Sha256(bytes),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = $"Curated in manual-citations.json, version {manual.Version}.",
            },
            Items = items,
        });
    }

    /// <summary>A planned manual source with no curated file yet: sync skips it instead of failing.</summary>
    public sealed class ManualNotCuratedException(string sourceId)
        : Exception($"{sourceId}: planned manual source has no manual-citations.json yet; skipping.")
    {
        public string SourceId { get; } = sourceId;
    }

    private sealed class ManualSet
    {
        public required string Version { get; set; }

        public required List<Citation> Items { get; set; }
    }
}
