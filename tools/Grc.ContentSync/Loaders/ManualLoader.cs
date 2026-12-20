namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads a hand-curated source (loader type "manual"): sources/{id}/manual-citations.json holds
/// { "version": "yyyy-MM-dd", "items": [...] } in the same citation shape as a citations.json,
/// minus the envelope. The curator edits that file and bumps its version; sync then writes an
/// immutable version folder exactly like an automated loader, so versions/ is still never
/// hand-edited. Order comes from the items' order in the file.
/// With loader text-from, each item's text and guidance come from a NIST CPRT export at sync time
/// (public-domain text), while ids, titles and the tree stay curated.
/// </summary>
public sealed class ManualLoader(string sourcesDir, IFetcher? fetcher = null) : ILoader
{
    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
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

        var upstreamUrl = source.OfficialUrl;
        var sha = Hashing.Sha256(bytes);
        var publisherVersion = $"Curated in manual-citations.json, version {manual.Version}.";
        if (source.Loader.TextFrom is { Count: > 0 } textFrom)
        {
            if (fetcher is null) throw new InvalidOperationException($"{source.Id}: text-from needs a fetcher.");
            var hashes = new List<string> { sha };
            foreach (var spec in textFrom)
            {
                var json = await fetcher.GetBytesAsync(spec.Url, ct);
                hashes.Add(Hashing.Sha256(json));
                Fill(items, spec, new CprtText(json));
            }
            // Listed kinds must all get text, so a renumbered or empty export fails the sync instead of shipping blanks.
            var kinds = textFrom.SelectMany(t => t.Kinds ?? []).ToHashSet(StringComparer.Ordinal);
            var unfilled = items.Where(i => kinds.Contains(i.Kind) && i.Text is null).Select(i => i.Label).ToList();
            if (unfilled.Count > 0)
            {
                throw new InvalidDataException($"{source.Id}: no CPRT text for {unfilled.Count} item(s): {string.Join(", ", unfilled.Take(10))}.");
            }
            upstreamUrl = textFrom[0].Url;
            sha = Hashing.Sha256(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", hashes)));
            publisherVersion += $" Text from NIST CPRT ({textFrom.Count} export{(textFrom.Count == 1 ? "" : "s")}).";
        }

        return new CitationSet
        {
            Source = source.Id,
            Version = manual.Version,
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = upstreamUrl,
                Sha256 = sha,
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = publisherVersion,
            },
            Items = items,
        };
    }

    /// <summary>Fills text and guidance on items whose key finds an element; items an earlier export filled are left alone.</summary>
    internal static void Fill(List<Citation> items, TextFromSpec spec, CprtText cprt)
    {
        foreach (var item in items)
        {
            if (item.Text is not null) continue;
            string? key = null;
            if (item.Props?.TryGetValue("cprt-id", out var own) == true) key = own;
            else if (item.Props?.TryGetValue(spec.Key, out var k) == true) key = k;
            if (key is null || cprt.Text(key) is not string text) continue;
            foreach (var (type, heading) in spec.Append ?? [])
            {
                var extra = cprt.Children(key, type);
                if (extra.Count > 0) text += $"\n\n{heading}:\n" + string.Join("\n", extra.Select(x => "- " + x));
            }
            item.Text = text;
            var guidance = (spec.Guidance ?? []).SelectMany(t => cprt.Children(key, t)).ToList();
            if (guidance.Count > 0) item.Guidance = string.Join("\n\n", guidance);
        }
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
