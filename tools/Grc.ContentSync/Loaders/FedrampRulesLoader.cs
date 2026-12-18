using System.Text.Json;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads the FedRAMP Consolidated Rules (FedRAMP/rules on GitHub, fedramp-consolidated-rules.json):
/// definitions (FRD), process rules (FRR) grouped by ruleset and subset, Key Security Indicators (KSI)
/// grouped by theme, and FedRAMP's guidance on SP 800-53 controls (CTL). Rules that vary by certification
/// class (A-D) carry each class's statement in the text, labelled "Class B:" and so on.
/// US government work (GSA), public domain in the US, so the whole text is kept (content level full).
/// </summary>
public sealed class FedrampRulesLoader(IFetcher fetcher) : ILoader
{
    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var url = source.Loader?.Url ?? throw new InvalidDataException($"{source.Id}: loader.url is required.");
        var bytes = await fetcher.GetBytesAsync(url, ct);
        using var doc = JsonDocument.Parse(bytes);
        var info = doc.RootElement.GetProperty("info");

        return new CitationSet
        {
            Source = source.Id,
            Version = Str(info, "last_updated") ?? throw new InvalidDataException($"{source.Id}: info.last_updated is missing."),
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = url,
                Sha256 = Hashing.Sha256(bytes),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = Str(info, "version"),
            },
            Items = Flatten(doc.RootElement),
        };
    }

    /// <summary>Pure function over the parsed rules file, so tests can run it on a small fixture.</summary>
    internal static List<Citation> Flatten(JsonElement root)
    {
        var items = new List<Citation>();
        void Add(string id, string? parent, string kind, string label, string? title, string? text, string? guidance = null,
            SortedDictionary<string, string>? props = null) =>
            items.Add(new Citation
            {
                Id = id, Parent = parent, Kind = kind, Label = label, Title = title,
                Text = Blank(text), Guidance = Blank(guidance), Order = items.Count + 1,
                Props = props is { Count: > 0 } ? props : null,
            });

        // Definitions
        if (root.TryGetProperty("FRD", out var frd))
        {
            var frdInfo = Obj(frd, "info");
            Add("FRD", null, "group", "FRD", Str(frdInfo, "name") ?? "FedRAMP Definitions", Str(frdInfo, "purpose"));
            foreach (var (_, defs) in Props(Obj(frd, "data")))
                foreach (var (id, d) in Props(defs))
                {
                    var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    Put(props, "tag", Str(d, "tag"));
                    Put(props, "also-called", Join(Strings(d, "alts")));
                    Add(id, "FRD", "definition", id, Str(d, "term"), Str(d, "definition"), Lines(Str(d, "note"), Strings(d, "notes")), props);
                }
        }

        // Process rules: ruleset > subset > rule
        foreach (var (rsCode, rs) in Props(Obj(root, "FRR")))
        {
            var rsInfo = Obj(rs, "info");
            var rsProps = new SortedDictionary<string, string>(StringComparer.Ordinal);
            Put(rsProps, "status", Str(rsInfo, "status"));
            var effective = Obj(rsInfo, "effective");
            Put(rsProps, "effective", Str(effective, "is"));
            Put(rsProps, "effective-note", Str(effective, "current_status"));
            var dates = Obj(effective, "date");
            Put(rsProps, "obtain-by", Str(dates, "obtain"));
            Put(rsProps, "maintain-by", Str(dates, "maintain"));
            Add(rsCode, null, "ruleset", rsCode, Str(rsInfo, "name"), Str(rsInfo, "purpose"), null, rsProps);

            var subsets = Obj(rsInfo, "subsets");
            foreach (var (appliesTo, groups) in Props(Obj(rs, "data")))
                foreach (var (subCode, rules) in Props(groups))
                {
                    var subId = $"{rsCode}-{subCode}";
                    var sub = Obj(subsets, subCode);
                    if (!items.Any(i => i.Id == subId))
                    {
                        var subProps = new SortedDictionary<string, string>(StringComparer.Ordinal);
                        Put(subProps, "applies-to", AppliesTo(appliesTo));
                        var applic = Obj(sub, "applicability");
                        Put(subProps, "classes", Join(Strings(applic, "classes")));
                        Put(subProps, "affects", Join(Strings(applic, "affects")));
                        Add(subId, rsCode, "subset", subId, Str(sub, "name") ?? subCode, Str(sub, "description"), null, subProps);
                    }
                    foreach (var (ruleId, rule) in Props(rules))
                        AddRule(ruleId, subId, appliesTo, rule);
                }
        }

        // Key Security Indicators: theme > indicator
        if (root.TryGetProperty("KSI", out var ksi))
        {
            Add("KSI", null, "group", "KSI", "Key Security Indicators", null);
            foreach (var (_, theme) in Props(ksi))
            {
                var themeId = Str(theme, "id")!;
                var themeProps = new SortedDictionary<string, string>(StringComparer.Ordinal);
                Put(themeProps, "status", Str(theme, "status"));
                Add(themeId, "KSI", "theme", themeId, Str(theme, "name"), null, null, themeProps);
                foreach (var (id, ind) in Props(Obj(theme, "indicators")))
                {
                    var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    Put(props, "nist-sp800-53-r5", Join(Strings(ind, "controls")));
                    Put(props, "terms", Join(Strings(ind, "terms")));
                    Add(id, themeId, "indicator", id, Str(ind, "name"), Statement(ind), Lines(Str(ind, "note"), Strings(ind, "notes")), props);
                }
            }
        }

        // FedRAMP guidance on SP 800-53 controls (context for the 800-53 control, not a requirement of its own)
        if (root.TryGetProperty("CTL", out var ctl))
        {
            Add("CTL", null, "group", "CTL", "Control guidance for NIST SP 800-53 Rev. 5", null);
            foreach (var (family, controls) in Props(ctl))
            {
                var familyId = $"CTL-{family}";
                Add(familyId, "CTL", "family", family, null, null);
                foreach (var (control, g) in Props(controls))
                {
                    var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    Put(props, "nist-sp800-53-r5", TryNormalize(control));
                    // Guidance goes in the text: these entries are nothing but guidance, and the product shows text.
                    Add($"CTL-{control}", familyId, "control-guidance", control, $"FedRAMP guidance for {control}", ByClass(g, "guidance"), null, props);
                }
            }
        }
        return items;

        void AddRule(string id, string parent, string appliesTo, JsonElement rule)
        {
            var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
            Put(props, "applies-to", AppliesTo(appliesTo));
            Put(props, "force", Str(rule, "force"));
            Put(props, "affects", Join(Strings(rule, "affects")));
            Put(props, "terms", Join(Strings(rule, "terms")));
            Put(props, "related", Join(Strings(rule, "related")));
            Put(props, "nist-sp800-53-r5", Join(Strings(rule, "controls")));
            Put(props, "timeframe", Timeframe(rule));
            if (rule.TryGetProperty("varies_by_class", out var vbc) && vbc.ValueKind == JsonValueKind.Object)
            {
                Put(props, "classes", string.Join(", ", Props(vbc).Select(p => p.Name.ToUpperInvariant())));
                Put(props, "force", Join(Props(vbc).Select(p => $"{p.Name.ToUpperInvariant()}: {Str(p.Value, "force")}").Where(s => !s.EndsWith(": ", StringComparison.Ordinal)).ToList()));
            }
            Put(props, "reference", Str(rule, "reference"));
            Put(props, "reference-url", Str(rule, "reference_url"));

            var guidance = Lines(
                Str(rule, "note"), Strings(rule, "notes"),
                Str(rule, "danger") is { } danger ? $"Caution: {danger}" : null,
                Strings(rule, "examples").Select(e => $"Example: {e}").ToList(),
                Strings(rule, "corrective_actions").Select(e => $"Corrective action: {e}").ToList(),
                Artifacts(rule));
            Add(id, parent, "rule", id, Str(rule, "name"), Statement(rule), guidance, props);
        }
    }

    /// <summary>Statement plus its bullet list; for class-varying items one block per class.</summary>
    private static string? Statement(JsonElement e)
    {
        if (e.TryGetProperty("varies_by_class", out var vbc) && vbc.ValueKind == JsonValueKind.Object)
        {
            var blocks = new List<string>();
            if (Str(e, "statement") is { } common) blocks.Add(common);
            foreach (var (cls, v) in Props(vbc))
                if (Single(v) is { } s) blocks.Add($"Class {cls.ToUpperInvariant()}: {s}");
            return blocks.Count == 0 ? null : string.Join("\n", blocks);
        }
        return Single(e);
    }

    private static string? Single(JsonElement e)
    {
        var lines = new List<string>();
        if (Str(e, "statement") is { } s) lines.Add(s);
        foreach (var b in Strings(e, "following_information").Concat(Strings(e, "following_information_bullets"))) lines.Add("- " + b);
        if (e.TryGetProperty("rev5_controls_list", out var list) && list.ValueKind == JsonValueKind.Object)
            foreach (var (family, ids) in Props(list))
                lines.Add($"- {family}: {string.Join(", ", ids.EnumerateArray().Select(x => x.GetString()))}");
        if (Timeframe(e) is { } t && Str(e, "statement") is null) lines.Add($"Timeframe: {t}");
        if (Str(e, "note") is { } note) lines.Add($"Note: {note}");
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>Plain list, or one "Class X:" line per class when the guidance varies.</summary>
    private static string? ByClass(JsonElement e, string name)
    {
        if (e.TryGetProperty("varies_by_class", out var vbc) && vbc.ValueKind == JsonValueKind.Object)
            return Lines(Props(vbc).SelectMany(p => Strings(p.Value, name).Select(x => $"Class {p.Name.ToUpperInvariant()}: {x}")).ToList());
        return Lines(Strings(e, name));
    }

    private static string? Timeframe(JsonElement e)
    {
        var type = Str(e, "timeframe_type");
        if (type is null) return null;
        if (e.TryGetProperty("timeframe_num", out var n) && n.ValueKind == JsonValueKind.Number) return $"{n.GetRawText()} {type}";
        if (e.TryGetProperty("timeframe_num_min", out var lo) && e.TryGetProperty("timeframe_num_max", out var hi))
            return $"{lo.GetRawText()}-{hi.GetRawText()} {type}";
        return type;
    }

    private static List<string> Artifacts(JsonElement rule)
    {
        if (!rule.TryGetProperty("artifacts", out var a)) return [];
        if (a.ValueKind == JsonValueKind.Array) return a.EnumerateArray().Select(x => $"Evidence: {x.GetString()}").ToList();
        if (a.ValueKind != JsonValueKind.Object) return [];
        return Props(a).SelectMany(p => Strings(a, p.Name).Select(x => p.Name == "all" ? $"Evidence: {x}" : $"Evidence ({p.Name}): {x}")).ToList();
    }

    private static string AppliesTo(string key) => key switch { "all" => "20x and Rev5", "20x" => "20x", "rev5" => "Rev5", _ => key };

    private static string? TryNormalize(string control)
    {
        try { return CitationIds.Normalize(control, "sp800-53"); }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>
    /// Rev5 class baselines (rule FRC-CSF-BSL) as OSCAL control id to classes, e.g. "ac-2" to {"B","C","D"}.
    /// The SP 800-53 loader shows them as a "fedramp-classes" detail on each control.
    /// </summary>
    internal static Dictionary<string, SortedSet<string>> ClassBaselines(JsonElement root)
    {
        var result = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var (_, rs) in Props(Obj(root, "FRR")))
            foreach (var (_, groups) in Props(Obj(rs, "data")))
                foreach (var (_, rules) in Props(groups))
                    foreach (var (id, rule) in Props(rules))
                    {
                        if (id != "FRC-CSF-BSL") continue;
                        foreach (var (cls, v) in Props(Obj(rule, "varies_by_class")))
                            foreach (var (_, ids) in Props(Obj(v, "rev5_controls_list")))
                                foreach (var raw in ids.EnumerateArray().Select(x => x.GetString()).OfType<string>())
                                {
                                    var oscal = CitationIds.Normalize(raw, "sp800-53");
                                    if (!result.TryGetValue(oscal, out var set)) result[oscal] = set = new SortedSet<string>(StringComparer.Ordinal);
                                    set.Add(cls.ToUpperInvariant());
                                }
                    }
        if (result.Count == 0) throw new InvalidDataException("FedRAMP rules file has no Rev5 class baselines (rule FRC-CSF-BSL).");
        return result;
    }

    /// <summary>KSI indicator to SP 800-53 control links, for the bundled fedramp-2026__nist-sp800-53-r5 crosswalk.</summary>
    internal static List<CrosswalkLink> KsiLinks(JsonElement root) =>
        Props(Obj(root, "KSI"))
            .SelectMany(t => Props(Obj(t.Value, "indicators")))
            .SelectMany(i => Strings(i.Value, "controls").Select(c => new CrosswalkLink { From = i.Name, To = c.Trim().ToLowerInvariant(), Relationship = "related" }))
            .DistinctBy(l => (l.From, l.To))
            .ToList();

    private static void Put(SortedDictionary<string, string> props, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) props[key] = value;
    }

    private static string? Join(IReadOnlyList<string> values) => values.Count == 0 ? null : string.Join(", ", values);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string? Lines(params object?[] parts)
    {
        var lines = new List<string>();
        foreach (var p in parts)
        {
            if (p is string s && !string.IsNullOrWhiteSpace(s)) lines.Add(s);
            else if (p is IEnumerable<string> many) lines.AddRange(many.Where(x => !string.IsNullOrWhiteSpace(x)));
        }
        return lines.Count switch { 0 => null, 1 => lines[0], _ => string.Join("\n", lines.Select(l => "- " + l)) };
    }

    private static IEnumerable<(string Name, JsonElement Value)> Props(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object ? e.EnumerateObject().Select(p => (p.Name, p.Value)) : [];

    private static JsonElement Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static List<string> Strings(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return [];
        return v.ValueKind switch
        {
            JsonValueKind.Array => v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList(),
            JsonValueKind.String => [v.GetString()!],
            _ => [],
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>Builds the bundled KSI to SP 800-53 crosswalk from the same FedRAMP rules file (loader type fedramp-ksi).</summary>
public sealed class FedrampKsiCrosswalkLoader(IFetcher fetcher) : ICrosswalkLoader
{
    public async Task<CrosswalkSet> LoadAsync(CrosswalkManifest crosswalk, CancellationToken ct = default)
    {
        var url = crosswalk.Loader?.Url ?? throw new InvalidDataException($"{crosswalk.Id}: loader.url is required.");
        var bytes = await fetcher.GetBytesAsync(url, ct);
        using var doc = JsonDocument.Parse(bytes);
        var info = doc.RootElement.GetProperty("info");
        return new CrosswalkSet
        {
            Crosswalk = crosswalk.Id,
            Version = info.GetProperty("last_updated").GetString()!,
            From = crosswalk.From,
            To = crosswalk.To,
            Upstream = new Upstream
            {
                Url = url, Sha256 = Hashing.Sha256(bytes), RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = info.TryGetProperty("version", out var v) ? v.GetString() : null,
            },
            Links = FedrampRulesLoader.KsiLinks(doc.RootElement),
        };
    }
}
