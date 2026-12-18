using System.Text;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync;

/// <summary>Runs every automated loader, writes new versions where the text changed, and summarizes.</summary>
public sealed class Syncer(ContentRepo repo, Func<string, ILoader?> loaderFor, TextWriter log, Func<string, ICrosswalkLoader?>? crosswalkLoaderFor = null)
{
    public async Task<(int Changed, int Failed, string Summary)> RunAsync(string? only, CancellationToken ct = default)
    {
        var summary = new StringBuilder();
        int changed = 0, failed = 0;

        foreach (var source in repo.LoadSources())
        {
            if (only is not null && source.Id != only) continue;
            if (source.Status == "archived" || loaderFor(source.Loader?.Type ?? "") is not { } loader) continue;

            try
            {
                log.WriteLine($"{source.Id}: loading...");
                var current = await loader.LoadAsync(source, ct);
                var previous = repo.Latest(source.Id);

                if (previous is not null && previous.ContentHash == current.ContentHash)
                {
                    log.WriteLine($"{source.Id}: no change (version {previous.Version}).");
                    continue;
                }
                if (previous is not null && string.CompareOrdinal(current.Version, previous.Version) <= 0)
                {
                    // Text changed but the publisher kept its date: keep versions immutable with a same-day suffix.
                    current = With(current, $"{current.Version}.{repo.Versions(source.Id).Count(v => v.StartsWith(current.Version, StringComparison.Ordinal)) + 1}");
                }

                var diff = Differ.Compare(previous, current);
                var md = Differ.ToMarkdown(source, previous, current, diff);
                repo.Write(current, md);
                if (source.Status == "planned") repo.SetStatus(source, "active");
                changed++;
                summary.AppendLine(md).AppendLine();
                var repeatedIds = current.Items.Where(i => i.Id.Contains(" #", StringComparison.Ordinal)).Select(i => i.Id).ToList();
                var repeated = repeatedIds.Count;
                if (repeated > 0) log.WriteLine($"{source.Id}: repeated IDs (check numbering): {string.Join("; ", repeatedIds.Take(8))}");
                log.WriteLine($"{source.Id}: new version {current.Version} ({current.Items.Count} citations; +{diff.Added.Count} ~{diff.Changed.Count} -{diff.Removed.Count}; {repeated} repeated IDs).");
            }
            catch (ManualLoader.ManualNotCuratedException ex)
            {
                log.WriteLine($"{source.Id}: skipped ({ex.Message})");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                summary.AppendLine($"**{source.Id} failed:** {ex.Message}").AppendLine();
                log.WriteLine($"{source.Id}: FAILED: {ex.Message}");
            }
        }

        // Bundled crosswalks with an automated loader (customer-import ones are never fetched).
        foreach (var crosswalk in repo.LoadCrosswalks())
        {
            if (only is not null && crosswalk.Id != only) continue;
            if (crosswalk.Status == "archived" || crosswalk.Distribution != "bundled") continue;
            if (crosswalkLoaderFor?.Invoke(crosswalk.Loader?.Type ?? "") is not { } crosswalkLoader) continue;
            try
            {
                log.WriteLine($"{crosswalk.Id}: loading...");
                var current = await crosswalkLoader.LoadAsync(crosswalk, ct);
                var previous = repo.LatestCrosswalk(crosswalk.Id);
                if (previous is not null && previous.ContentHash == current.ContentHash)
                {
                    log.WriteLine($"{crosswalk.Id}: no change (version {previous.Version}).");
                    continue;
                }
                if (previous is not null && string.CompareOrdinal(current.Version, previous.Version) <= 0)
                {
                    var suffix = repo.CrosswalkVersions(crosswalk.Id).Count(v => v.StartsWith(current.Version, StringComparison.Ordinal)) + 1;
                    current = new CrosswalkSet
                    {
                        Crosswalk = current.Crosswalk, Version = $"{current.Version}.{suffix}", From = current.From, To = current.To,
                        Upstream = current.Upstream, Links = current.Links,
                    };
                }
                var md = CrosswalkChanges(crosswalk, previous, current);
                repo.WriteCrosswalk(current, md);
                if (crosswalk.Status == "planned") repo.SetStatus(crosswalk, "active");
                changed++;
                summary.AppendLine(md).AppendLine();
                log.WriteLine($"{crosswalk.Id}: new version {current.Version} ({current.Links.Count} links).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                summary.AppendLine($"**{crosswalk.Id} failed:** {ex.Message}").AppendLine();
                log.WriteLine($"{crosswalk.Id}: FAILED: {ex.Message}");
            }
        }
        return (changed, failed, summary.ToString());
    }

    /// <summary>changes.md for a crosswalk version: counts, then the links added and removed.</summary>
    internal static string CrosswalkChanges(CrosswalkManifest crosswalk, CrosswalkSet? previous, CrosswalkSet current, int maxRows = 150)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {crosswalk.Name}: version {current.Version}").AppendLine();
        static string Key(CrosswalkLink l) => $"{l.From} -> {l.To} ({l.Relationship})";
        if (previous is null)
        {
            sb.AppendLine($"First load: {current.Links.Count} links.").AppendLine();
        }
        else
        {
            var before = previous.Links.Select(Key).ToHashSet(StringComparer.Ordinal);
            var now = current.Links.Select(Key).ToHashSet(StringComparer.Ordinal);
            var added = now.Where(k => !before.Contains(k)).ToList();
            var removed = before.Where(k => !now.Contains(k)).ToList();
            sb.AppendLine($"Compared with version {previous.Version}: {added.Count} added, {removed.Count} removed ({current.Links.Count} links in total).").AppendLine();
            var rows = added.Select(k => (k, "added")).Concat(removed.Select(k => (k, "removed"))).ToList();
            if (rows.Count > 0)
            {
                sb.AppendLine("| Link | Change |").AppendLine("| --- | --- |");
                foreach (var (k, what) in rows.Take(maxRows)) sb.AppendLine($"| {k} | {what} |");
                if (rows.Count > maxRows) sb.AppendLine($"| ...and {rows.Count - maxRows} more | |");
                sb.AppendLine();
            }
        }
        sb.AppendLine($"Upstream: {current.Upstream.Url}");
        return sb.ToString();
    }

    private static CitationSet With(CitationSet s, string version) => new()
    {
        Source = s.Source, Version = version, Edition = s.Edition, Upstream = s.Upstream, Items = s.Items,
    };
}
