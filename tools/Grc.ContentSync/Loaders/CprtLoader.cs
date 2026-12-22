namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads a whole framework from a NIST Cybersecurity and Privacy Reference Tool (CPRT) JSON export
/// (loader type "cprt"): the element types in <c>levels</c> become the tree, outermost first, in NIST's
/// own order. Element types in <c>guidance</c> (e.g. AI RMF "about" and "suggested_action") are
/// joined into each citation's guidance. The version is the date the curator sets in <c>published</c>,
/// because the export carries none.
/// </summary>
public sealed class CprtLoader(IFetcher fetcher) : ILoader
{
    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var spec = source.Loader ?? throw new InvalidDataException($"{source.Id}: loader is required.");
        var url = spec.Url ?? throw new InvalidDataException($"{source.Id}: loader.url is required.");
        var levels = spec.Levels is { Count: > 0 } l ? l : throw new InvalidDataException($"{source.Id}: cprt loader needs levels.");
        var published = spec.Published ?? throw new InvalidDataException($"{source.Id}: cprt loader needs published (yyyy-MM-dd).");

        var bytes = await fetcher.GetBytesAsync(url, ct);
        var items = Parse(new CprtText(bytes), levels, spec.Guidance ?? []);
        // Every level must be present, so a renamed element type upstream fails instead of dropping requirements.
        foreach (var level in levels.Where(level => items.All(i => i.Kind != level)))
            throw new InvalidDataException($"{source.Id}: the export has no '{level}' elements (framework id or layout changed?).");

        return new CitationSet
        {
            Source = source.Id,
            Version = published,
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = url,
                Sha256 = Hashing.Sha256(bytes),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = "NIST CPRT export",
            },
            Items = items,
        };
    }

    internal static List<Citation> Parse(CprtText cprt, IReadOnlyList<string> levels, IReadOnlyDictionary<string, string> guidance)
    {
        var items = new List<Citation>();
        foreach (var id in cprt.OfType(levels[0])) Add(id, null, 0);
        return items;

        void Add(string id, string? parent, int depth)
        {
            var parts = new List<string>();
            foreach (var (type, heading) in guidance)
            {
                var texts = cprt.Children(id, type);
                if (texts.Count == 0) continue;
                // An empty heading means running text; a heading introduces a list.
                parts.Add(heading.Length == 0 ? string.Join("\n\n", texts) : $"{heading}:\n" + string.Join("\n", texts.Select(t => "- " + t)));
            }
            items.Add(new Citation
            {
                Id = id, Parent = parent, Kind = levels[depth], Label = id,
                Title = cprt.Title(id), Text = cprt.Text(id),
                Guidance = parts.Count == 0 ? null : string.Join("\n\n", parts),
                Order = items.Count + 1,
            });
            if (depth + 1 == levels.Count) return;
            foreach (var child in cprt.ChildIds(id, levels[depth + 1])) Add(child, id, depth + 1);
        }
    }
}
