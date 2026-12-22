using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Grc.ContentSync;

/// <summary>sources/{id}/source.yaml: what a source is, who owns it, and how we may ship it.</summary>
public sealed class SourceManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Common abbreviation people search by, e.g. "NIST CSF 2.0" or "Reg E". Up to 50 characters.</summary>
    public string? ShortName { get; set; }
    public string Owner { get; set; } = "";
    public string Jurisdiction { get; set; } = "";
    /// <summary>full | summary | reference | licensed. See README.</summary>
    public string ContentLevel { get; set; } = "";
    /// <summary>planned | active | archived.</summary>
    public string Status { get; set; } = "";
    public string? Edition { get; set; }
    public string OfficialUrl { get; set; } = "";
    public string? License { get; set; }
    public string? Notes { get; set; }
    public LoaderSpec? Loader { get; set; }
    /// <summary>Which citations controls may map to. See Mappability.</summary>
    public MappableSpec? Mappable { get; set; }

    /// <summary>Set by the loader from the folder name; not read from YAML.</summary>
    [YamlIgnore]
    public string Folder { get; set; } = "";

    public static readonly string[] ContentLevels = ["full", "summary", "reference", "licensed"];
    public static readonly string[] Statuses = ["planned", "active", "archived"];
}

public sealed class LoaderSpec
{
    /// <summary>oscal | ecfr | manual | fedramp-rules | eurlex | cprt | uk-legislation | uscode.</summary>
    public string Type { get; set; } = "";

    /// <summary>fedramp-rules: the consolidated rules JSON. eurlex, cprt, uk-legislation, uscode: the document URL.</summary>
    public string? Url { get; set; }
    /// <summary>eurlex: Official Journal text the recitals are read from (consolidated texts leave them out).</summary>
    public string? RecitalsUrl { get; set; }
    /// <summary>eurlex: how citations start, e.g. "GDPR" gives "GDPR Art. 5(1)(a)". Defaults to short-name.</summary>
    public string? CitePrefix { get; set; }

    /// <summary>cprt: element types that make the tree, outermost first, e.g. function, category, subcategory.</summary>
    public List<string>? Levels { get; set; }
    /// <summary>cprt: element types joined into guidance, each with the heading of its list ("" for running text).</summary>
    public Dictionary<string, string>? Guidance { get; set; }
    /// <summary>cprt: the edition's date (yyyy-MM-dd), used as the version because the file carries none.</summary>
    public string? Published { get; set; }

    // oscal
    public string? CatalogUrl { get; set; }
    public Dictionary<string, string>? Baselines { get; set; }
    /// <summary>oscal (SP 800-53 only): FedRAMP consolidated rules JSON; its Rev5 class lists become a "fedramp-classes" detail.</summary>
    public string? FedrampClasses { get; set; }

    /// <summary>
    /// manual: fill each curated item's text (and guidance) from a NIST CPRT export, so a manual index
    /// can carry the publisher's public-domain text. Fetched at sync time like any automated loader.
    /// </summary>
    public List<TextFromSpec>? TextFrom { get; set; }

    // ecfr
    public int? Title { get; set; }
    public string? Part { get; set; }
    public string? Subpart { get; set; }
    public string? Appendix { get; set; }
    public string? Section { get; set; }
}

/// <summary>One NIST CPRT export (JSON, "export/json?element=all") whose element text fills manual items.</summary>
public sealed class TextFromSpec
{
    /// <summary>The CPRT export URL.</summary>
    public string Url { get; set; } = "";
    /// <summary>The item prop that holds the CPRT element id (default "code"). An item's own "cprt-id" prop wins.</summary>
    public string Key { get; set; } = "code";
    /// <summary>Item kinds that must find their element, or sync fails (so a renumbered upstream can't silently drop text).</summary>
    public List<string>? Kinds { get; set; }
    /// <summary>Element types linked from the matched element whose text is added after it under a heading, e.g. outcome: "Outcomes".</summary>
    public Dictionary<string, string>? Append { get; set; }
    /// <summary>Element types linked from the matched element whose text becomes the item's guidance, e.g. discussion.</summary>
    public List<string>? Guidance { get; set; }
}

/// <summary>
/// Which levels of a source are mapping targets. Either a list of kinds (CSF: subcategory;
/// 800-53: control, enhancement) or the rule "requirement-text" used for regulations.
/// </summary>
public sealed class MappableSpec
{
    public List<string>? Kinds { get; set; }
    public string? Rule { get; set; }
}

/// <summary>packs/{id}.yaml: a set of sources a customer switches on together.</summary>
public sealed class PackManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Sources { get; set; } = [];
}

public static class Yaml
{
    private static readonly IDeserializer Reader = new DeserializerBuilder()
        .WithNamingConvention(HyphenatedNamingConvention.Instance)
        .Build();

    public static T Read<T>(string path) =>
        Reader.Deserialize<T>(File.ReadAllText(path)) ?? throw new InvalidDataException($"{path} is empty.");
}
