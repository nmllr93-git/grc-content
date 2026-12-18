using System.Text.Json;
using System.Text.RegularExpressions;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads a NIST OSCAL catalog (CSF 2.0, SP 800-53, SP 800-171, AI RMF...) from usnistgov/oscal-content
/// and flattens groups and controls into citations. Baseline profiles, when listed, become a "baselines" prop.
/// </summary>
public sealed partial class OscalLoader(IFetcher fetcher) : ILoader
{
    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var url = source.Loader?.CatalogUrl ?? throw new InvalidDataException($"{source.Id}: loader.catalog-url is required.");
        var bytes = await fetcher.GetBytesAsync(url, ct);

        var baselines = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var (name, profileUrl) in source.Loader.Baselines ?? [])
        {
            using var profile = JsonDocument.Parse(await fetcher.GetBytesAsync(profileUrl, ct));
            foreach (var id in ProfileControlIds(profile.RootElement))
            {
                if (!baselines.TryGetValue(id, out var set)) baselines[id] = set = new SortedSet<string>(BaselineOrder.Instance);
                set.Add(name);
            }
        }

        Dictionary<string, SortedSet<string>>? fedrampClasses = null;
        if (source.Loader.FedrampClasses is { Length: > 0 } fedrampUrl)
        {
            using var rules = JsonDocument.Parse(await fetcher.GetBytesAsync(fedrampUrl, ct));
            fedrampClasses = FedrampRulesLoader.ClassBaselines(rules.RootElement);
        }

        using var doc = JsonDocument.Parse(bytes);
        var catalog = doc.RootElement.GetProperty("catalog");
        var metadata = catalog.GetProperty("metadata");
        var lastModified = DateTimeOffset.Parse(metadata.GetProperty("last-modified").GetString()!);

        return new CitationSet
        {
            Source = source.Id,
            Version = lastModified.UtcDateTime.ToString("yyyy-MM-dd"),
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = url,
                Sha256 = Hashing.Sha256(bytes),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = metadata.TryGetProperty("version", out var v) ? v.GetString() : null,
            },
            Items = Flatten(catalog, baselines, fedrampClasses),
        };
    }

    /// <summary>Pure function over a parsed catalog, so tests can run it on a small fixture.</summary>
    internal static List<Citation> Flatten(JsonElement catalog, IReadOnlyDictionary<string, SortedSet<string>>? baselines = null,
        IReadOnlyDictionary<string, SortedSet<string>>? fedrampClasses = null)
    {
        var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        CollectParams(catalog, parameters);

        var items = new List<Citation>();
        var walker = new Walker(items, parameters, baselines ?? new Dictionary<string, SortedSet<string>>(),
            fedrampClasses ?? new Dictionary<string, SortedSet<string>>());
        foreach (var g in Array(catalog, "groups")) walker.Group(g, null);
        foreach (var c in Array(catalog, "controls")) walker.Control(c, null, false);
        return items;
    }

    private sealed class Walker(List<Citation> items, Dictionary<string, JsonElement> parameters, IReadOnlyDictionary<string, SortedSet<string>> baselines,
        IReadOnlyDictionary<string, SortedSet<string>> fedrampClasses)
    {
        private static readonly HashSet<string> NamedKinds = ["function", "category", "subcategory", "family"];

        public void Group(JsonElement g, string? parent)
        {
            var id = g.GetProperty("id").GetString()!;
            Add(g, id, parent, Kind(g, "group"));
            foreach (var child in Array(g, "groups")) Group(child, id);
            foreach (var c in Array(g, "controls")) Control(c, id, false);
        }

        public void Control(JsonElement c, string? parent, bool nested)
        {
            var id = c.GetProperty("id").GetString()!;
            Add(c, id, parent, Kind(c, nested ? "enhancement" : "control"));
            foreach (var child in Array(c, "controls")) Control(child, id, true);
        }

        private static string Kind(JsonElement e, string fallback)
        {
            var cls = Str(e, "class");
            return cls is not null && NamedKinds.Contains(cls) ? cls : fallback;
        }

        private void Add(JsonElement e, string id, string? parent, string kind)
        {
            var label = ShortLabel(Label(e)) ?? id.ToUpperInvariant();
            var title = Str(e, "title");
            var props = new SortedDictionary<string, string>(StringComparer.Ordinal);

            foreach (var p in Array(e, "props"))
            {
                if (Str(p, "name") == "status" && Str(p, "value") is { } status) props["status"] = status;
            }
            if (props.ContainsKey("status"))
            {
                var moved = Array(e, "links")
                    .Where(l => Str(l, "rel") is "moved-to" or "incorporated-into")
                    .Select(l => Str(l, "href")!.TrimStart('#'))
                    .ToList();
                if (moved.Count > 0) props["withdrawn-to"] = string.Join(", ", moved);
            }
            if (baselines.TryGetValue(id, out var b)) props["baselines"] = string.Join(", ", b);
            if (fedrampClasses.TryGetValue(id, out var fc)) props["fedramp-classes"] = string.Join(", ", fc);

            items.Add(new Citation
            {
                Id = id,
                Parent = parent,
                Kind = kind,
                Label = label,
                Title = title == label ? null : title,
                Text = Text(e),
                Guidance = Guidance(e),
                Order = items.Count + 1,
                Props = props.Count > 0 ? props : null,
            });
        }

        /// <summary>"Organizational Context (GV.OC)" → "GV.OC"; "Account Management (03.01.01)" → "03.01.01".</summary>
        private static string? ShortLabel(string? label)
        {
            if (label is null) return null;
            var m = TrailingIdRegex().Match(label);
            return m.Success ? m.Groups[1].Value : label;
        }

        /// <summary>Statement item labels such as "SR-03.01.01.c.01" read better as "c." or "01.".</summary>
        private static string? ItemLabel(string? label) =>
            label is { Length: > 6 } && label.Contains('.') && !label.EndsWith('.') ? label[(label.LastIndexOf('.') + 1)..] + "." : label;

        private static string? Label(JsonElement e)
        {
            var labels = Array(e, "props").Where(p => Str(p, "name") == "label").ToList();
            var plain = labels.FirstOrDefault(p => Str(p, "class") is null);
            return Str(plain.ValueKind == JsonValueKind.Undefined ? labels.FirstOrDefault() : plain, "value");
        }

        private string? Text(JsonElement e)
        {
            var lines = new List<string>();
            foreach (var part in Array(e, "parts").Where(p => Str(p, "name") is "statement" or "overview"))
                RenderPart(part, 0, lines, isRoot: true);
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }

        private void RenderPart(JsonElement part, int depth, List<string> lines, bool isRoot)
        {
            var prose = Str(part, "prose");
            var label = isRoot ? null : ItemLabel(Label(part));
            if (prose is not null || label is not null)
            {
                var text = Insert(prose ?? "");
                lines.Add(new string(' ', Math.Max(0, depth - 1) * 2) + (label is null ? text : $"{label} {text}").Trim());
            }
            foreach (var child in Array(part, "parts").Where(p => Str(p, "name") is "item" or "statement"))
                RenderPart(child, depth + 1, lines, isRoot: false);
        }

        private string? Guidance(JsonElement e)
        {
            var parts = Array(e, "parts").Where(p => Str(p, "name") == "guidance").Select(p => Str(p, "prose")).OfType<string>().ToList();
            return parts.Count switch
            {
                0 => null,
                1 => Insert(parts[0]),
                _ => string.Join("\n", parts.Select(p => "- " + Insert(p))),
            };
        }

        private string Insert(string prose) => InsertRegex().Replace(prose, m => RenderParam(m.Groups[1].Value, 0));

        private string RenderParam(string id, int depth)
        {
            if (depth > 5 || !parameters.TryGetValue(id, out var p)) return $"[Assignment: {id}]";
            if (p.TryGetProperty("select", out var select))
            {
                var many = Str(select, "how-many") == "one-or-more" ? " (one or more)" : "";
                var choices = Array(select, "choice").Select(c => InsertRegex().Replace(c.GetString() ?? "", m => RenderParam(m.Groups[1].Value, depth + 1)));
                return $"[Selection{many}: {string.Join("; ", choices)}]";
            }
            return $"[Assignment: organization-defined {Str(p, "label") ?? id}]";
        }
    }

    private static void CollectParams(JsonElement e, Dictionary<string, JsonElement> into)
    {
        foreach (var p in Array(e, "params"))
            if (Str(p, "id") is { } id) into[id] = p;
        foreach (var key in new[] { "groups", "controls" })
            foreach (var child in Array(e, key)) CollectParams(child, into);
    }

    internal static IEnumerable<string> ProfileControlIds(JsonElement root) =>
        Array(root.GetProperty("profile"), "imports")
            .SelectMany(i => Array(i, "include-controls"))
            .SelectMany(ic => Array(ic, "with-ids"))
            .Select(x => x.GetString()!)
            .ToList();

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray()
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"^.+\s\(([^()\s]+)\)$")]
    private static partial Regex TrailingIdRegex();

    [GeneratedRegex(@"\{\{\s*insert:\s*param,\s*([^\s}]+)\s*\}\}")]
    private static partial Regex InsertRegex();

    private sealed class BaselineOrder : IComparer<string>
    {
        public static readonly BaselineOrder Instance = new();
        private static readonly string[] Known = ["low", "moderate", "high", "privacy"];

        public int Compare(string? x, string? y)
        {
            int Rank(string? s) => System.Array.IndexOf(Known, s) is var i and >= 0 ? i : Known.Length;
            var r = Rank(x).CompareTo(Rank(y));
            return r != 0 ? r : string.CompareOrdinal(x, y);
        }
    }
}
