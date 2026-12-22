namespace Grc.ContentSync;

/// <summary>Checks the whole library before anything is merged or released. Runs in CI on every pull request.</summary>
public static class Validator
{
    public static List<string> Run(ContentRepo repo)
    {
        var errors = new List<string>();
        var sources = repo.LoadSources();
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var s in sources)
        {
            var at = $"sources/{s.Folder}/source.yaml";
            if (s.Id != s.Folder) errors.Add($"{at}: id '{s.Id}' must match its folder name.");
            if (!ids.Add(s.Id)) errors.Add($"{at}: duplicate id '{s.Id}'.");
            if (string.IsNullOrWhiteSpace(s.Name)) errors.Add($"{at}: name is required.");
            if (s.ShortName is { } shortName && (shortName.Trim().Length == 0 || shortName.Length > 50))
                errors.Add($"{at}: short-name must be 1 to 50 characters.");
            if (string.IsNullOrWhiteSpace(s.Owner)) errors.Add($"{at}: owner is required.");
            if (string.IsNullOrWhiteSpace(s.OfficialUrl)) errors.Add($"{at}: official-url is required.");
            if (!SourceManifest.ContentLevels.Contains(s.ContentLevel)) errors.Add($"{at}: content-level must be one of {string.Join(", ", SourceManifest.ContentLevels)}.");
            if (!SourceManifest.Statuses.Contains(s.Status)) errors.Add($"{at}: status must be one of {string.Join(", ", SourceManifest.Statuses)}.");

            switch (s.Loader?.Type)
            {
                case "oscal" when string.IsNullOrWhiteSpace(s.Loader.CatalogUrl):
                    errors.Add($"{at}: oscal loader needs catalog-url."); break;
                case "ecfr" when s.Loader.Title is null || string.IsNullOrWhiteSpace(s.Loader.Part):
                    errors.Add($"{at}: ecfr loader needs title and part."); break;
                case "fedramp-rules" or "eurlex" or "cprt" or "uk-legislation" or "uscode" when string.IsNullOrWhiteSpace(s.Loader.Url):
                    errors.Add($"{at}: {s.Loader.Type} loader needs url."); break;
                case "cprt" when string.IsNullOrWhiteSpace(s.Loader.Published):
                    errors.Add($"{at}: {s.Loader.Type} loader needs published (yyyy-MM-dd)."); break;
                case "cprt" when s.Loader.Levels is null or { Count: 0 }:
                    errors.Add($"{at}: cprt loader needs levels."); break;
                case "oscal" or "ecfr" or "manual" or "fedramp-rules" or "eurlex" or "cprt" or "uk-legislation" or "uscode" or null: break;
                default: errors.Add($"{at}: unknown loader type '{s.Loader.Type}'."); break;
            }
            if (s.Loader?.Type is "oscal" or "ecfr" or "fedramp-rules" or "eurlex" or "cprt" or "uk-legislation" or "uscode" && s.ContentLevel != "full")
                errors.Add($"{at}: automated loaders copy official text, so content-level must be 'full'.");

            var spec = Mappability.Effective(s);
            if (s.Status == "active" && spec is null)
                errors.Add($"{at}: active sources must say which levels are mappable (mappable.kinds or mappable.rule).");
            if (spec is { Kinds: null or { Count: 0 }, Rule: not null and not Mappability.RequirementText })
                errors.Add($"{at}: unknown mappable rule '{spec.Rule}'.");

            var versions = repo.Versions(s.Id);
            if (s.Status == "active" && versions.Count == 0) errors.Add($"{at}: status is active but no version has been loaded.");
            foreach (var v in versions) errors.AddRange(CheckVersion(repo, s, v, isLatest: v == versions[^1]));
        }

        var packIds = new HashSet<string>(StringComparer.Ordinal);
        var inPacks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in repo.LoadPacks())
        {
            var at = $"packs/{p.Id}.yaml";
            if (!packIds.Add(p.Id)) errors.Add($"{at}: duplicate pack id.");
            foreach (var sid in p.Sources)
            {
                if (!ids.Contains(sid)) errors.Add($"{at}: unknown source '{sid}'.");
                inPacks.Add(sid);
            }
        }
        foreach (var s in sources.Where(s => !inPacks.Contains(s.Id)))
            errors.Add($"sources/{s.Folder}: not in any pack, so no customer could switch it on.");

        errors.AddRange(CheckCrosswalks(repo, sources));
        return errors;
    }

    /// <summary>
    /// Crosswalks: both sources exist, the licensing rules hold (only bundled crosswalks carry links;
    /// a customer-import one must never have a versions folder), and every link points at a citation
    /// that exists in the latest version of its source.
    /// </summary>
    private static List<string> CheckCrosswalks(ContentRepo repo, List<SourceManifest> sources)
    {
        var errors = new List<string>();
        var byId = sources.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var citationIds = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        HashSet<string>? Citations(string sourceId)
        {
            if (!citationIds.TryGetValue(sourceId, out var set))
            {
                try { set = repo.Latest(sourceId)?.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal); }
                catch (Exception) { set = null; } // CheckVersion already reports unreadable files.
                citationIds[sourceId] = set;
            }
            return set;
        }

        foreach (var x in repo.LoadCrosswalks())
        {
            var at = $"crosswalks/{x.Folder}/crosswalk.yaml";
            if (x.Id != x.Folder) errors.Add($"{at}: id '{x.Id}' must match its folder name.");
            if (x.Id != $"{x.From}__{x.To}") errors.Add($"{at}: id must be '{{from}}__{{to}}' ('{x.From}__{x.To}').");
            if (string.IsNullOrWhiteSpace(x.Name)) errors.Add($"{at}: name is required.");
            if (string.IsNullOrWhiteSpace(x.Publisher)) errors.Add($"{at}: publisher is required (it is shown as each link's mapping source).");
            if (string.IsNullOrWhiteSpace(x.OfficialUrl)) errors.Add($"{at}: official-url is required.");
            if (!SourceManifest.Statuses.Contains(x.Status)) errors.Add($"{at}: status must be one of {string.Join(", ", SourceManifest.Statuses)}.");
            if (!CrosswalkManifest.Distributions.Contains(x.Distribution)) errors.Add($"{at}: distribution must be one of {string.Join(", ", CrosswalkManifest.Distributions)}.");
            foreach (var side in new[] { x.From, x.To })
                if (!byId.ContainsKey(side)) errors.Add($"{at}: unknown source '{side}'.");

            var versions = repo.CrosswalkVersions(x.Folder);
            if (x.Distribution == "customer-import")
            {
                // Licensing guard: the publisher's mapping (CIS, AICPA...) is never stored here.
                if (versions.Count > 0) errors.Add($"{at}: customer-import crosswalks must not have versions (the publisher's mapping can't be shipped).");
                if (x.Loader is { Type: not "manual" }) errors.Add($"{at}: customer-import crosswalks can't have an automated loader.");
                continue;
            }
            if (x.Distribution != "bundled") continue;
            if (string.IsNullOrWhiteSpace(x.License)) errors.Add($"{at}: bundled crosswalks must say which license lets us ship them.");
            if (x.Loader?.Type is not ("olir-xlsx" or "fedramp-ksi" or "manual")) errors.Add($"{at}: loader type must be olir-xlsx, fedramp-ksi or manual.");
            if (x.Loader?.Type == "fedramp-ksi" && string.IsNullOrWhiteSpace(x.Loader.Url)) errors.Add($"{at}: fedramp-ksi loader needs url.");
            if (x.Loader?.Type == "olir-xlsx" && (string.IsNullOrWhiteSpace(x.Loader.Url) || x.Loader.FromColumn is null || x.Loader.ToColumn is null))
                errors.Add($"{at}: olir-xlsx loader needs url, from-column and to-column.");
            if (x.Status == "active" && versions.Count == 0) errors.Add($"{at}: status is active but no version has been loaded.");

            foreach (var v in versions)
            {
                var vat = $"crosswalks/{x.Folder}/versions/{v}/links.json";
                CrosswalkSet set;
                try { set = repo.ReadCrosswalk(x.Folder, v); }
                catch (Exception ex) { errors.Add($"{vat}: cannot be read ({ex.Message})."); continue; }
                if (set.Crosswalk != x.Id || set.From != x.From || set.To != x.To) errors.Add($"{vat}: crosswalk, from or to doesn't match crosswalk.yaml.");
                if (set.Version != v) errors.Add($"{vat}: version is '{set.Version}', expected '{v}'.");
                if (set.Links.Count == 0) errors.Add($"{vat}: has no links.");
                foreach (var l in set.Links.Where(l => !CrosswalkManifest.Relationships.Contains(l.Relationship)))
                    errors.Add($"{vat}: '{l.From} -> {l.To}' has unknown relationship '{l.Relationship}'.");
                if (v != versions[^1]) continue; // Older versions may point at citations a newer source version dropped.
                var fromIds = Citations(x.From);
                var toIds = Citations(x.To);
                var missing = set.Links.SelectMany(l => new[]
                    {
                        fromIds is not null && !fromIds.Contains(l.From) ? $"{x.From} {l.From}" : null,
                        toIds is not null && !toIds.Contains(l.To) ? $"{x.To} {l.To}" : null,
                    }).OfType<string>().Distinct().ToList();
                if (missing.Count > 0) errors.Add($"{vat}: {missing.Count} citation(s) not in the latest source versions: {string.Join(", ", missing.Take(10))}.");
                if (fromIds is null || toIds is null) errors.Add($"{vat}: both sources need a loaded version before the crosswalk can ship.");
            }
        }
        return errors;
    }

    // Mapping levels are applied at release time to the latest version only, so older versions
    // may use kinds the current levels no longer name (e.g. a source deepened from domains to components).
    private static IEnumerable<string> CheckVersion(ContentRepo repo, SourceManifest s, string version, bool isLatest)
    {
        var at = $"sources/{s.Id}/versions/{version}/citations.json";
        CitationSet set;
        try { set = repo.Read(s.Id, version); }
        catch (Exception ex) { return [$"{at}: cannot be read ({ex.Message})."]; }

        var errors = new List<string>();
        if (set.Source != s.Id) errors.Add($"{at}: source is '{set.Source}', expected '{s.Id}'.");
        if (set.Version != version) errors.Add($"{at}: version is '{set.Version}', expected '{version}'.");
        if (set.Items.Count == 0) errors.Add($"{at}: has no citations.");
        if (set.Items.Any(i => i.Mappable is not null)) errors.Add($"{at}: mappable flags belong in releases, not in versions.");
        if (isLatest && Mappability.Effective(s) is not null && set.Items.Count > 0)
        {
            try
            {
                var kinds = Mappability.Effective(s)!.Kinds;
                if (Mappability.Mappable(s, set.Items).Count == 0)
                    errors.Add($"{at}: no citation is mappable{(kinds is null ? "" : $" (kinds: {string.Join(", ", kinds)}; kinds here: {string.Join(", ", set.Items.Select(i => i.Kind).Distinct())})")}.");
            }
            catch (InvalidDataException ex) { errors.Add($"{at}: {ex.Message}"); }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in set.Items)
        {
            if (!seen.Add(c.Id)) errors.Add($"{at}: duplicate citation id '{c.Id}'.");
            if (c.Parent is not null && !seen.Contains(c.Parent)) errors.Add($"{at}: '{c.Id}' has parent '{c.Parent}' that does not come before it.");
            // Licensing guard: reference and summary sources must never carry the publisher's text.
            if (s.ContentLevel is "reference" or "summary" && c.Text is not null)
                errors.Add($"{at}: '{c.Id}' has official text, but {s.Id} is {s.ContentLevel}-level content.");
        }
        return errors;
    }
}
