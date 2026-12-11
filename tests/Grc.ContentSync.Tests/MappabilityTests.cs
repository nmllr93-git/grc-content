using Grc.ContentSync;

namespace Grc.ContentSync.Tests;

public class MappabilityTests
{
    private static Citation C(string id, string? parent, string kind, string? text = null, bool withdrawn = false) => new()
    {
        Id = id, Parent = parent, Kind = kind, Label = id, Text = text, Order = 1,
        Props = withdrawn ? new SortedDictionary<string, string> { ["status"] = "withdrawn" } : null,
    };

    [Fact]
    public void Kind_list_picks_only_those_levels_and_skips_withdrawn()
    {
        var source = new SourceManifest { Id = "csf", Mappable = new MappableSpec { Kinds = ["subcategory"] } };
        var items = new[]
        {
            C("GV", null, "function", "Govern"),
            C("GV.OC", "GV", "category", "Context"),
            C("GV.OC-01", "GV.OC", "subcategory", "Mission is understood"),
            C("ID.SC-99", "GV.OC", "subcategory", null, withdrawn: true),
        };
        Assert.Equal(["GV.OC-01"], Mappability.Mappable(source, items));
    }

    [Fact]
    public void Regulations_map_requirement_text_not_lead_ins_or_definitions()
    {
        var source = new SourceManifest { Id = "reg", Loader = new LoaderSpec { Type = "ecfr" } };
        var items = new[]
        {
            C("Part 1", null, "part"),
            C("1.1", "Part 1", "section", "Each institution must keep a program."),
            C("1.2", "Part 1", "section"),
            C("1.2(a)", "1.2", "paragraph", "The program must be designed to:"),
            C("1.2(a)(1)", "1.2(a)", "paragraph", "Protect records;"),
            C("1.2(b)", "1.2", "paragraph", "Notify the regulator within 72 hours."),
            C("1.2(b)(1)", "1.2(b)", "paragraph", "Include the incident date."),
            C("1.3", "Part 1", "section", "As used in this part:"),
            C("1.3 \"Record\"", "1.3", "definition", "Record means any information."),
            C("1.3 \"Record\"(1)", "1.3 \"Record\"", "paragraph", "Includes backups."),
            C("Supp I", "Part 1", "interpretation"),
            C("Supp I, comment 2(b)-1", "Supp I", "comment", "Seventy-two hours runs from discovery."),
        };
        var mappable = Mappability.Mappable(source, items);
        Assert.Equal(["1.1", "1.2(a)(1)", "1.2(b)", "1.2(b)(1)"], mappable.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Non_regulation_sources_must_declare_their_levels()
    {
        var source = new SourceManifest { Id = "x", Loader = new LoaderSpec { Type = "oscal" } };
        Assert.Throws<InvalidDataException>(() => Mappability.Mappable(source, [C("a", null, "control", "text")]));
    }
}
