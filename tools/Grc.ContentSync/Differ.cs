using System.Text;

namespace Grc.ContentSync;

public sealed record CitationChange(string Id, string Label, string What);

public sealed class DiffResult
{
    public List<CitationChange> Added { get; } = [];
    public List<CitationChange> Changed { get; } = [];
    public List<CitationChange> Removed { get; } = [];
    public bool Any => Added.Count + Changed.Count + Removed.Count > 0;
}

/// <summary>Compares two versions of a source by citation ID.</summary>
public static class Differ
{
    public static DiffResult Compare(CitationSet? previous, CitationSet current)
    {
        var result = new DiffResult();
        var old = (previous?.Items ?? []).ToDictionary(i => i.Id, StringComparer.Ordinal);
        var now = current.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);

        foreach (var item in current.Items)
        {
            if (!old.TryGetValue(item.Id, out var before))
            {
                result.Added.Add(new(item.Id, item.Label, "added"));
                continue;
            }
            var what = new List<string>();
            if (before.Text != item.Text) what.Add("text");
            if (before.Title != item.Title) what.Add("title");
            if (before.Guidance != item.Guidance) what.Add("guidance");
            if (before.Parent != item.Parent) what.Add("moved");
            if (!SameProps(before.Props, item.Props)) what.Add("details");
            if (what.Count > 0) result.Changed.Add(new(item.Id, item.Label, string.Join(", ", what)));
        }
        foreach (var item in previous?.Items ?? [])
            if (!now.ContainsKey(item.Id)) result.Removed.Add(new(item.Id, item.Label, "removed"));
        return result;
    }

    private static bool SameProps(SortedDictionary<string, string>? a, SortedDictionary<string, string>? b) =>
        (a is null || a.Count == 0) && (b is null || b.Count == 0) ||
        a is not null && b is not null && a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>The changes.md written next to each new version, and reused in pull request bodies.</summary>
    public static string ToMarkdown(SourceManifest source, CitationSet? previous, CitationSet current, DiffResult diff, int maxRows = 150)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {source.Name}: version {current.Version}");
        sb.AppendLine();
        sb.AppendLine(previous is null
            ? $"First load: {current.Items.Count} citations."
            : $"Compared with version {previous.Version}: {diff.Added.Count} added, {diff.Changed.Count} changed, {diff.Removed.Count} removed ({current.Items.Count} citations in total).");
        sb.AppendLine();
        sb.AppendLine($"Upstream: {current.Upstream.Url}");
        sb.AppendLine();
        if (previous is null) return sb.ToString();

        var rows = diff.Changed.Concat(diff.Added).Concat(diff.Removed).ToList();
        if (rows.Count == 0) return sb.ToString();
        sb.AppendLine("| Citation | Change |");
        sb.AppendLine("| --- | --- |");
        foreach (var r in rows.Take(maxRows)) sb.AppendLine($"| {r.Label.Replace("|", "\\|")} | {r.What} |");
        if (rows.Count > maxRows) sb.AppendLine($"| ...and {rows.Count - maxRows} more | |");
        return sb.ToString();
    }
}
