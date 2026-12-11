using System.Text;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync;

/// <summary>Runs every automated loader, writes new versions where the text changed, and summarizes.</summary>
public sealed class Syncer(ContentRepo repo, Func<string, ILoader?> loaderFor, TextWriter log)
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
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                summary.AppendLine($"**{source.Id} failed:** {ex.Message}").AppendLine();
                log.WriteLine($"{source.Id}: FAILED: {ex.Message}");
            }
        }
        return (changed, failed, summary.ToString());
    }

    private static CitationSet With(CitationSet s, string version) => new()
    {
        Source = s.Source, Version = version, Edition = s.Edition, Upstream = s.Upstream, Items = s.Items,
    };
}
