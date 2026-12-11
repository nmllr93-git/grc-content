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
                case "oscal" or "ecfr" or "manual" or null: break;
                default: errors.Add($"{at}: unknown loader type '{s.Loader.Type}'."); break;
            }
            if (s.Loader?.Type is "oscal" or "ecfr" && s.ContentLevel != "full")
                errors.Add($"{at}: automated loaders copy official text, so content-level must be 'full'.");

            var spec = Mappability.Effective(s);
            if (s.Status == "active" && spec is null)
                errors.Add($"{at}: active sources must say which levels are mappable (mappable.kinds or mappable.rule).");
            if (spec is { Kinds: null or { Count: 0 }, Rule: not null and not Mappability.RequirementText })
                errors.Add($"{at}: unknown mappable rule '{spec.Rule}'.");

            var versions = repo.Versions(s.Id);
            if (s.Status == "active" && versions.Count == 0) errors.Add($"{at}: status is active but no version has been loaded.");
            foreach (var v in versions) errors.AddRange(CheckVersion(repo, s, v));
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

        return errors;
    }

    private static IEnumerable<string> CheckVersion(ContentRepo repo, SourceManifest s, string version)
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
        if (Mappability.Effective(s) is not null && set.Items.Count > 0)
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
