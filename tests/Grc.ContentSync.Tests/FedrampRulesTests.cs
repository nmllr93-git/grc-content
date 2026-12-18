using System.Text.Json;
using Grc.ContentSync;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync.Tests;

public class FedrampRulesTests
{
    private static JsonElement Root() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fedramp-rules.json"))).RootElement;

    private static readonly List<Citation> Items = FedrampRulesLoader.Flatten(Root());
    private static Citation Get(string id) => Items.Single(i => i.Id == id);

    [Fact]
    public void Builds_ruleset_subset_rule_tree_with_bullets_and_props()
    {
        Assert.Equal("ruleset", Get("XYZ").Kind);
        Assert.Equal("2026-02-01", Get("XYZ").Props!["obtain-by"]);
        var subset = Get("XYZ-CSO");
        Assert.Equal(("XYZ", "subset", "20x and Rev5", "A, B"), (subset.Parent, subset.Kind, subset.Props!["applies-to"], subset.Props["classes"]));

        var one = Get("XYZ-CSO-ONE");
        Assert.Equal(("XYZ-CSO", "rule", "Rule One"), (one.Parent, one.Kind, one.Title));
        Assert.Equal("Providers MUST do one thing:\n- first\n- second", one.Text);
        Assert.Equal("- n1\n- n2\n- Evidence: a record", one.Guidance);
        Assert.Equal("7 days", one.Props!["timeframe"]);
        Assert.Equal("MUST", one.Props["force"]);
        Assert.Equal("Rev5", Get("FRC-CSF-BSL").Props!["applies-to"]);
    }

    [Fact]
    public void Class_varying_rules_keep_every_class_statement()
    {
        var two = Get("XYZ-CSO-TWO");
        Assert.Equal("Class A: Providers MAY do two.\nClass B: Providers MUST do two.", two.Text);
        Assert.Equal("A, B", two.Props!["classes"]);
        Assert.Equal("A: MAY, B: MUST", two.Props["force"]);
    }

    [Fact]
    public void Definitions_indicators_and_control_guidance()
    {
        var def = Get("FRD-ABC");
        Assert.Equal(("FRD", "definition", "Sample Term", "A synthetic definition."), (def.Parent, def.Kind, def.Title, def.Text));
        var ind = Get("KSI-IAM-AAA");
        Assert.Equal(("KSI-IAM", "indicator", "Accounts are managed."), (ind.Parent, ind.Kind, ind.Text));
        var ctl = Get("CTL-IA-05");
        Assert.Equal(("control-guidance", "ia-5", "Use strong authenticators."), (ctl.Kind, ctl.Props!["nist-sp800-53-r5"], ctl.Text));
        Assert.Equal(Items.Count, Items.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public void Only_rules_and_indicators_are_mappable()
    {
        var source = new SourceManifest { Id = "fedramp", Mappable = new MappableSpec { Kinds = ["rule", "indicator"] } };
        var mappable = Mappability.Mappable(source, Items);
        Assert.Contains("XYZ-CSO-ONE", mappable);
        Assert.Contains("KSI-IAM-AAA", mappable);
        Assert.DoesNotContain("FRD-ABC", mappable);
        Assert.DoesNotContain("CTL-IA-05", mappable);
        Assert.DoesNotContain("XYZ-CSO", mappable);
    }

    [Fact]
    public void Class_baselines_become_oscal_ids_with_classes()
    {
        var b = FedrampRulesLoader.ClassBaselines(Root());
        Assert.Equal(["B", "C"], b["ac-1"]);
        Assert.Equal(["B", "C"], b["ac-2.1"]);
        Assert.Equal(["C"], b["ac-3"]);
    }

    [Fact]
    public void Ksi_links_are_related_and_deduplicated()
    {
        var links = FedrampRulesLoader.KsiLinks(Root());
        Assert.Equal(["ac-2", "ac-2.3"], links.Select(l => l.To));
        Assert.All(links, l => Assert.Equal(("KSI-IAM-AAA", "related"), (l.From, l.Relationship)));
    }

    [Fact]
    public async Task Loader_uses_last_updated_as_version()
    {
        var fetcher = new FixedFetcher(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fedramp-rules.json")));
        var set = await new FedrampRulesLoader(fetcher).LoadAsync(
            new SourceManifest { Id = "fedramp", Loader = new LoaderSpec { Type = "fedramp-rules", Url = "https://example.test/rules.json" } },
            TestContext.Current.CancellationToken);
        Assert.Equal(("2026-01-02", "9.9"), (set.Version, set.Upstream.PublisherVersion));
    }

    private sealed class FixedFetcher(byte[] bytes) : IFetcher
    {
        public Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default) => Task.FromResult(bytes);
    }
}
