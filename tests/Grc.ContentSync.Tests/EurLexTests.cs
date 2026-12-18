using Grc.ContentSync;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync.Tests;

public class EurLexTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static readonly List<Citation> Items =
        [.. EurLexLoader.ParseConsolidated(Fixture("eurlex-consolidated.html"), "REG"), .. EurLexLoader.ParseRecitals(Fixture("eurlex-oj.html"), "REG", 100)];

    private static Citation Get(string id) => Items.Single(i => i.Id == id);

    [Fact]
    public void Builds_chapter_section_article_paragraph_point_tree()
    {
        Assert.Equal(("chapter", "Chapter I", "General things"), (Get("REG Chapter I").Kind, Get("REG Chapter I").Label, Get("REG Chapter I").Title));
        var section = Get("REG Chapter II, Section 1");
        Assert.Equal(("section", "REG Chapter II", "Basics"), (section.Kind, section.Parent, section.Title));
        Assert.Equal("REG Chapter II, Section 1", Get("REG Art. 3").Parent);

        var art1 = Get("REG Art. 1");
        Assert.Equal(("article", "Art. 1", "Scope", null), (art1.Kind, art1.Label, art1.Title, art1.Text));
        var p1 = Get("REG Art. 1(1)");
        Assert.Equal(("paragraph", "Controllers shall:"), (p1.Kind, p1.Text));
        Assert.Equal(("REG Art. 1(1)", "keep records;", "Art. 1(1)(a)"), (Get("REG Art. 1(1)(a)").Parent, Get("REG Art. 1(1)(a)").Text, Get("REG Art. 1(1)(a)").Label));
        Assert.Equal(("REG Art. 1(1)(b)", "without delay; and"), (Get("REG Art. 1(1)(b)(i)").Parent, Get("REG Art. 1(1)(b)(i)").Text));
    }

    [Fact]
    public void Drops_amendment_markers_and_footnote_numbers_and_keeps_subparagraphs()
    {
        Assert.Equal("Processors shall help.\nA second subparagraph.", Get("REG Art. 1(2)").Text);
        Assert.DoesNotContain(Items, i => i.Text?.Contains('▼') == true);
        Assert.Equal("Controllers shall be nice.", Get("REG Art. 3").Text);
        Assert.Equal(("REG Art. 3", "to visitors.", "Art. 3, indent 2"), (Get("REG Art. 3, indent 2").Parent, Get("REG Art. 3, indent 2").Text, Get("REG Art. 3, indent 2").Label));
        Assert.DoesNotContain(Items, i => i.Id.Contains(" #", StringComparison.Ordinal));
    }

    [Fact]
    public void Recitals_and_definitions_are_never_mappable()
    {
        Assert.Equal(("definition", "‘thing’ means a sample thing;"), (Get("REG Art. 2(1)").Kind, Get("REG Art. 2(1)").Text));
        Assert.Equal(("recital", "REG Recitals", "Sample reason two."), (Get("REG Recital 2").Kind, Get("REG Recital 2").Parent, Get("REG Recital 2").Text));

        var source = new SourceManifest { Id = "reg", Mappable = new MappableSpec { Rule = Mappability.RequirementText } };
        var mappable = Mappability.Mappable(source, Items);
        Assert.Equal(["REG Art. 1(1)(a)", "REG Art. 1(1)(b)(i)", "REG Art. 1(2)", "REG Art. 3", "REG Art. 3, indent 1", "REG Art. 3, indent 2"], mappable.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Version_is_the_consolidated_date_and_recitals_are_added()
    {
        var fetcher = new MapFetcher(new()
        {
            ["https://eur-lex.example/TXT/HTML/?uri=CELEX:02099R0001-20990102"] = Fixture("eurlex-consolidated.html"),
            ["https://eur-lex.example/TXT/HTML/?uri=CELEX:32099R0001"] = Fixture("eurlex-oj.html"),
        });
        var set = await new EurLexLoader(fetcher).LoadAsync(new SourceManifest
        {
            Id = "reg", ShortName = "REG",
            Loader = new LoaderSpec
            {
                Type = "eurlex", Url = "https://eur-lex.example/TXT/HTML/?uri=CELEX:02099R0001-20990102",
                RecitalsUrl = "https://eur-lex.example/TXT/HTML/?uri=CELEX:32099R0001",
            },
        }, TestContext.Current.CancellationToken);
        Assert.Equal("2099-01-02", set.Version);
        Assert.Contains(set.Items, i => i.Id == "REG Recital 1");
        Assert.Equal(set.Items.Count, set.Items.Select(i => i.Order).Distinct().Count());
    }

    private sealed class MapFetcher(Dictionary<string, string> pages) : IFetcher
    {
        public Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default) =>
            Task.FromResult(System.Text.Encoding.UTF8.GetBytes(pages[url]));
    }
}
