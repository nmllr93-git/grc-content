using System.Text;
using Grc.ContentSync;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync.Tests;

/// <summary>Synthetic samples shaped like the publishers' files; none of the text is real.</summary>
public class CprtLoaderTests
{
    private const string Export = """
        { "response": { "elements": {
          "elements": [
            { "element_type": "function", "element_identifier": "MAP", "title": "", "text": "Context is known." },
            { "element_type": "category", "element_identifier": "MAP 2", "title": "Second", "text": "Second group." },
            { "element_type": "category", "element_identifier": "MAP 1", "title": "First", "text": "First group." },
            { "element_type": "subcategory", "element_identifier": "MAP 1.1", "title": "", "text": "Uses are written  down." },
            { "element_type": "about", "element_identifier": "A-MAP 1.1", "title": "", "text": "Why it matters." },
            { "element_type": "suggested_action", "element_identifier": "SA-1", "title": "", "text": "Keep a list." },
            { "element_type": "sort", "element_identifier": "S-MAP 1", "title": "000001.000001", "text": "" },
            { "element_type": "sort", "element_identifier": "S-MAP 2", "title": "000001.000002", "text": "" }
          ],
          "relationships": [
            { "source_element_identifier": "MAP", "dest_element_identifier": "MAP 2", "relationship_identifier": "projection" },
            { "source_element_identifier": "MAP", "dest_element_identifier": "MAP 1", "relationship_identifier": "projection" },
            { "source_element_identifier": "MAP 1", "dest_element_identifier": "MAP 1.1", "relationship_identifier": "projection" },
            { "source_element_identifier": "MAP 1.1", "dest_element_identifier": "A-MAP 1.1", "relationship_identifier": "projection" },
            { "source_element_identifier": "MAP 1.1", "dest_element_identifier": "SA-1", "relationship_identifier": "projection" }
          ] } } }
        """;

    private static SourceManifest Source(params string[] levels) => new()
    {
        Id = "sample", Folder = "sample",
        Loader = new LoaderSpec
        {
            Type = "cprt", Url = "https://example.test/export", Published = "2099-01-26", Levels = [.. levels],
            Guidance = new() { ["about"] = "", ["suggested_action"] = "Suggested actions" },
        },
    };

    [Fact]
    public async Task Builds_the_tree_in_nist_order_with_guidance()
    {
        var set = await new CprtLoader(new TextFetcher(Export)).LoadAsync(Source("function", "category", "subcategory"), TestContext.Current.CancellationToken);
        Assert.Equal("2099-01-26", set.Version);
        Assert.Equal(["MAP", "MAP 1", "MAP 1.1", "MAP 2"], set.Items.Select(i => i.Id));
        var leaf = set.Items.Single(i => i.Id == "MAP 1.1");
        Assert.Equal(("MAP 1", "subcategory", "Uses are written down."), (leaf.Parent, leaf.Kind, leaf.Text));
        Assert.Equal("Why it matters.\n\nSuggested actions:\n- Keep a list.", leaf.Guidance);
    }

    [Fact]
    public async Task Missing_level_fails_instead_of_dropping_requirements() =>
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CprtLoader(new TextFetcher(Export)).LoadAsync(Source("function", "category", "outcome"), TestContext.Current.CancellationToken));
}

public class UkLegislationLoaderTests
{
    private const string Xml = """
        <Legislation xmlns="http://www.legislation.gov.uk/namespaces/legislation" RestrictStartDate="2099-02-01"><EURetained>
          <EUPreamble><Division><Number>(1)</Number><P><Text>A sample reason.</Text></P></Division></EUPreamble>
          <EUBody><EUChapter><Number>CHAPTER I</Number><Title>Basics</Title>
            <P1group><Title>Rules</Title><P1><Pnumber>Article 1</Pnumber><P1para>
              <P2><Pnumber>1</Pnumber><P2para><Text>Keepers shall:</Text>
                <OrderedList><ListItem NumberOverride="(a)"><Para><Text>keep records;</Text></Para></ListItem></OrderedList></P2para></P2>
              <P2><Pnumber>2</Pnumber><P2para><Text>. . . . . .</Text></P2para></P2>
            </P1para></P1></P1group>
          </EUChapter></EUBody>
        </EURetained></Legislation>
        """;

    [Fact]
    public async Task Reads_articles_points_recitals_and_marks_omitted_provisions()
    {
        var set = await new UkLegislationLoader(new TextFetcher(Xml)).LoadAsync(new SourceManifest
        {
            Id = "uk", Folder = "uk", Loader = new LoaderSpec { Type = "uk-legislation", Url = "https://example.test/data.xml", CitePrefix = "UK REG" },
        }, TestContext.Current.CancellationToken);

        Assert.Equal("2099-02-01", set.Version);
        var point = set.Items.Single(i => i.Id == "UK REG Art. 1(1)(a)");
        Assert.Equal(("UK REG Art. 1(1)", "point", "keep records;"), (point.Parent, point.Kind, point.Text));
        Assert.Equal(("Rules", "UK REG Chapter I"), (set.Items.Single(i => i.Id == "UK REG Art. 1").Title, set.Items.Single(i => i.Id == "UK REG Art. 1").Parent));
        var omitted = set.Items.Single(i => i.Id == "UK REG Art. 1(2)");
        Assert.Null(omitted.Text);
        Assert.Equal("withdrawn", omitted.Props!["status"]);
        Assert.Equal("A sample reason.", set.Items.Single(i => i.Id == "UK REG Recital 1").Text);
    }
}

public class UsCodeLoaderTests
{
    private const string Html = """
        <!-- documentid:99_7001 currentthrough:20990106 --><!-- expcite:TITLE 99-SAMPLES!@!CHAPTER 5-SAMPLE RELIEF -->
        <h3 class="chapter-head">CHAPTER 5&mdash;SAMPLE RELIEF</h3>
        <h3 class="subchapter-head">SUBCHAPTER I&mdash;GENERAL</h3>
        <h3 class="section-head">&sect;7001. Limits on samples</h3>
        <!-- field-start:statute -->
        <h4 class="subsection-head">(a) Omitted</h4>
        <h4 class="subsection-head">(b) Rate</h4>
        <h4 class="paragraph-head">(1) In general</h4>
        <p class="statutory-body-1em">A keeper<sup>1</sup> shall not&mdash;</p>
        <p class="statutory-body-2em">(A) overcharge; or</p>
        <p class="statutory-body-3em">(i) hide the charge.</p>
        <p class="statutory-body-1em">(2) to (4) Omitted</p>
        <!-- field-end:statute -->
        <h4 class="note-head">Editorial note</h4><p class="statutory-body">Not part of the law.</p>
        """;

    private static SourceManifest Source => new() { Id = "us", Folder = "us", Loader = new LoaderSpec { Type = "uscode", Url = "https://example.test/chap5.htm" } };

    [Fact]
    public async Task Reads_nested_paragraphs_skips_notes_and_marks_omitted_text()
    {
        var set = await new UsCodeLoader(new TextFetcher(Html)).LoadAsync(Source, TestContext.Current.CancellationToken);
        Assert.Equal("2099-01-06", set.Version);
        var section = set.Items.Single(i => i.Id == "99 U.S.C. 7001");
        Assert.Equal(("Limits on samples", "99 U.S.C. Chapter 5, Subchapter I"), (section.Title, section.Parent));
        Assert.Equal("A keeper shall not—", set.Items.Single(i => i.Id == "99 U.S.C. 7001(b)(1)").Text);
        Assert.Equal("99 U.S.C. 7001(b)(1)(A)", set.Items.Single(i => i.Id == "99 U.S.C. 7001(b)(1)(A)(i)").Parent);
        Assert.Equal("withdrawn", set.Items.Single(i => i.Id == "99 U.S.C. 7001(a)").Props!["status"]);
        Assert.Equal("withdrawn", set.Items.Single(i => i.Id == "99 U.S.C. 7001(b)(2)").Props!["status"]);
        Assert.DoesNotContain(set.Items, i => i.Text?.Contains("Not part", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Error_page_for_an_unpublished_edition_fails() =>
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new UsCodeLoader(new TextFetcher("<html>Page not found</html>")).LoadAsync(Source, TestContext.Current.CancellationToken));
}

public class EurLexAnnexTests
{
    private const string Consolidated = """
        <html xmlns="http://www.w3.org/1999/xhtml"><body><div class="eli-container">
        <div class="eli-subdivision" id="art_1"><p class="title-article-norm">Article 1</p><p class="norm">Be fair.</p></div>
        <div id="anx_II"><p class="title-annex-1">ANNEX II</p><p class="title-annex-2">Sample list</p>
          <p class="norm">These count:</p>
          <div class="grid-container grid-list"><div class="grid-list-column-1">—</div><div class="grid-list-column-2"><p class="norm">apples,</p></div></div>
          <div class="grid-container grid-list"><div class="grid-list-column-1">—</div><div class="grid-list-column-2"><p class="norm">pears.</p></div></div>
        </div></div></body></html>
        """;

    private const string OfficialJournal = """
        <html xmlns="http://www.w3.org/1999/xhtml"><body><div class="eli-container">
        <div class="eli-subdivision" id="art_1"><p class="oj-ti-art">Article 1</p>
          <div class="eli-title"><p class="oj-sti-art">Duties</p></div>
          <div id="001.001"><p class="oj-normal">1.   Entities shall:</p>
            <table><tbody><tr><td><p class="oj-normal">(a)</p></td><td><p class="oj-normal">test things;</p></td></tr></tbody></table></div>
          <div id="001.002"><p class="oj-normal">2.   Entities shall report.</p></div>
        </div></div></body></html>
        """;

    [Fact]
    public void Annex_items_are_counted_across_the_whole_list()
    {
        var items = EurLexLoader.ParseConsolidated(Consolidated, "REG");
        var annex = items.Single(i => i.Id == "REG Annex II");
        Assert.Equal(("annex", "Sample list", "These count:"), (annex.Kind, annex.Title, annex.Text));
        Assert.Equal("apples,", items.Single(i => i.Id == "REG Annex II, indent 1").Text);
        Assert.Equal("pears.", items.Single(i => i.Id == "REG Annex II, indent 2").Text);
    }

    [Fact]
    public void Official_journal_layout_gives_the_same_ids()
    {
        var items = EurLexLoader.ParseConsolidated(OfficialJournal, "REG");
        Assert.Equal("Duties", items.Single(i => i.Id == "REG Art. 1").Title);
        Assert.Equal("Entities shall:", items.Single(i => i.Id == "REG Art. 1(1)").Text);
        Assert.Equal("test things;", items.Single(i => i.Id == "REG Art. 1(1)(a)").Text);
        Assert.Equal("Entities shall report.", items.Single(i => i.Id == "REG Art. 1(2)").Text);
    }

    [Fact]
    public async Task Refused_page_is_read_from_the_publications_office()
    {
        var set = await new EurLexLoader(new CellarOnlyFetcher(OfficialJournal)).LoadAsync(new SourceManifest
        {
            Id = "reg", Folder = "reg", ShortName = "REG",
            Loader = new LoaderSpec { Type = "eurlex", Url = "https://eur-lex.example/TXT/HTML/?uri=CELEX:32099R0001", Published = "2099-03-04" },
        }, TestContext.Current.CancellationToken);
        Assert.Equal("2099-03-04", set.Version);
        Assert.Contains(set.Items, i => i.Id == "REG Art. 1(1)(a)");
    }

    private sealed class CellarOnlyFetcher(string body) : IFetcher
    {
        public Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default) =>
            url == EurLexLoader.CellarUrl + "32099R0001" ? Task.FromResult(Encoding.UTF8.GetBytes(body)) : throw new HttpRequestException("202 refused");
    }
}

internal sealed class TextFetcher(string body) : IFetcher
{
    public Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default) => Task.FromResult(Encoding.UTF8.GetBytes(body));
}
