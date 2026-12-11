using System.Text.Json.Serialization;
using YamlDotNet.Serialization;

namespace Grc.ContentSync;

/// <summary>
/// crosswalks/{id}/crosswalk.yaml: a published mapping between two sources, who made it, and whether
/// we may ship it. {id} is "{from}__{to}". Bundled crosswalks are loaded by sync into
/// crosswalks/{id}/versions/{date}/links.json (never edited by hand); customer-import crosswalks only
/// say where a customer who holds the license gets the file, and must never have versions.
/// </summary>
public sealed class CrosswalkManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Source id of the "from" side (the framework a control usually maps to first).</summary>
    public string From { get; set; } = "";
    /// <summary>Source id of the "to" side.</summary>
    public string To { get; set; } = "";
    /// <summary>Who made the mapping (shown in the product as each link's mapping source).</summary>
    public string Publisher { get; set; } = "";
    public string OfficialUrl { get; set; } = "";
    public string? License { get; set; }
    /// <summary>bundled | customer-import.</summary>
    public string Distribution { get; set; } = "";
    /// <summary>planned | active | archived, as for sources.</summary>
    public string Status { get; set; } = "";
    public string? Notes { get; set; }
    public CrosswalkLoaderSpec? Loader { get; set; }

    [YamlIgnore]
    public string Folder { get; set; } = "";

    public static readonly string[] Distributions = ["bundled", "customer-import"];

    /// <summary>
    /// NIST OLIR relationship types, plus "related" for concept crosswalks that don't say which
    /// (NIST's CSF 2.0 to SP 800-53 crosswalk lists pairs only).
    /// </summary>
    public static readonly string[] Relationships = ["equal", "subset-of", "superset-of", "intersects-with", "related"];
}

public sealed class CrosswalkLoaderSpec
{
    /// <summary>olir-xlsx (an OLIR focal-document workbook) or manual.</summary>
    public string Type { get; set; } = "";
    public string? Url { get; set; }
    /// <summary>Header text of the column holding the "from" source's id.</summary>
    public string? FromColumn { get; set; }
    /// <summary>Header text of the column holding the "to" source's id.</summary>
    public string? ToColumn { get; set; }
    /// <summary>Optional header of an OLIR relationship column; without it every link gets default-relationship.</summary>
    public string? RelationshipColumn { get; set; }
    public string? DefaultRelationship { get; set; }
    /// <summary>How to turn the workbook's ids into our citation ids: as-is (default) or sp800-53 ("CP-02(08)" becomes "cp-2.8").</summary>
    public string? FromIds { get; set; }
    public string? ToIds { get; set; }
}

/// <summary>One loaded version of a crosswalk. Written only by sync.</summary>
public sealed class CrosswalkSet
{
    public required string Crosswalk { get; init; }
    public required string Version { get; init; }
    public required string From { get; init; }
    public required string To { get; init; }
    public required Upstream Upstream { get; init; }
    public required List<CrosswalkLink> Links { get; init; }

    [JsonIgnore]
    public string ContentHash => Hashing.Sha256(Json.Serialize(Links));
}

public sealed class CrosswalkLink
{
    /// <summary>Citation id in the "from" source, e.g. "PR.AA-01".</summary>
    public required string From { get; init; }
    /// <summary>Citation id in the "to" source, e.g. "ac-2".</summary>
    public required string To { get; init; }
    public required string Relationship { get; init; }
}

/// <summary>Turns ids as publishers print them into the citation ids our loaders write.</summary>
public static partial class CitationIds
{
    public static string Normalize(string raw, string? style)
    {
        var id = raw.Trim();
        return style switch
        {
            null or "" or "as-is" => id,
            "sp800-53" => Sp80053(id),
            _ => throw new InvalidDataException($"Unknown id style '{style}' (use as-is or sp800-53)."),
        };
    }

    /// <summary>"AC-02" becomes "ac-2", "CP-02(08)" becomes "cp-2.8", a family "PT" becomes "pt" (OSCAL ids).</summary>
    private static string Sp80053(string id)
    {
        var m = Sp80053Pattern().Match(id.Replace(" ", "", StringComparison.Ordinal));
        if (!m.Success) throw new InvalidDataException($"'{id}' is not an SP 800-53 control id.");
        var result = m.Groups[1].Value.ToLowerInvariant();
        if (m.Groups[2].Success) result += "-" + int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (m.Groups[3].Success) result += "." + int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        return result;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^([A-Za-z]{2})(?:-(\d{1,3})(?:\((\d{1,3})\))?)?$")]
    private static partial System.Text.RegularExpressions.Regex Sp80053Pattern();
}
