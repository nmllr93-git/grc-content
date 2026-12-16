namespace Grc.ContentSync;

/// <summary>
/// Decides which citations are mapping targets, so customers never have to guess the right level
/// (a CSF function is a grouping, a CSF subcategory is a requirement). Parents are for roll-up only.
/// </summary>
public static class Mappability
{
    public const string RequirementText = "requirement-text";

    /// <summary>Returns the ids of mappable citations. Throws if the source has no usable rule.</summary>
    public static HashSet<string> Mappable(SourceManifest source, IReadOnlyList<Citation> items)
    {
        var spec = Effective(source) ?? throw new InvalidDataException($"{source.Id}: no mappable levels set (add mappable.kinds or mappable.rule).");
        var withdrawn = items.Where(i => i.Props?.GetValueOrDefault("status") == "withdrawn").Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

        if (spec.Kinds is { Count: > 0 } kinds)
            return items.Where(i => kinds.Contains(i.Kind) && !withdrawn.Contains(i.Id)).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

        if (spec.Rule == RequirementText) return RequirementTextRule(items);
        throw new InvalidDataException($"{source.Id}: unknown mappable rule '{spec.Rule}'.");
    }

    /// <summary>Regulations default to the requirement-text rule; everything else must say.</summary>
    public static MappableSpec? Effective(SourceManifest source) =>
        source.Mappable ?? (source.Loader?.Type == "ecfr" ? new MappableSpec { Rule = RequirementText } : null);

    /// <summary>
    /// A citation is a requirement when it has text of its own, except:
    /// - definitions and anything under one (terms are context, not obligations);
    /// - official interpretations (Supplement I commentary explains the rules; it is not a rule);
    /// - EU recitals (they explain why the articles say what they say; only articles bind);
    /// - lead-ins that end in ":" and only introduce their children ("...designed to:");
    /// - parts, subparts and appendices (containers).
    /// A section or heading with no text and no children is skipped (nothing to map to).
    /// </summary>
    private static HashSet<string> RequirementTextRule(IReadOnlyList<Citation> items)
    {
        var byId = items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var hasChildren = items.Where(i => i.Parent is not null).Select(i => i.Parent!).ToHashSet(StringComparer.Ordinal);
        var result = new HashSet<string>(StringComparer.Ordinal);

        foreach (var c in items)
        {
            if (c.Kind is "part" or "subpart" or "appendix" or "supplement" or "definition" or "interpretation" or "recital" or "recitals") continue;
            if (Under(c, byId, "definition") || Under(c, byId, "interpretation")) continue;
            if (string.IsNullOrWhiteSpace(c.Text)) continue;
            if (hasChildren.Contains(c.Id) && c.Text.TrimEnd().EndsWith(':')) continue;
            result.Add(c.Id);
        }
        return result;
    }

    private static bool Under(Citation c, Dictionary<string, Citation> byId, string kind)
    {
        for (var p = c.Parent; p is not null && byId.TryGetValue(p, out var parent); p = parent.Parent)
            if (parent.Kind == kind) return true;
        return false;
    }
}
