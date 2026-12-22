using System.Text.Json;
using Grc.ContentSync;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync.Tests;

public class MarkerStackTests
{
    [Fact]
    public void Cfr_paragraph_levels_follow_letter_number_roman_capital()
    {
        var s = new MarkerStack(MarkerType.Lower, MarkerType.Digit, MarkerType.Roman, MarkerType.Upper, MarkerType.Digit, MarkerType.Roman);
        Assert.Equal(["a"], s.Push("a"));
        Assert.Equal(["a", "1"], s.Push("1"));
        Assert.Equal(["a", "1", "i"], s.Push("i"));
        Assert.Equal(["a", "1", "i", "A"], s.Push("A"));
        Assert.Equal(["a", "1", "ii"], s.Push("ii"));
        Assert.Equal(["a", "2"], s.Push("2"));
        Assert.Equal(["b"], s.Push("b"));
    }

    [Fact]
    public void Letter_i_after_h_is_a_letter_not_a_roman_numeral()
    {
        var s = new MarkerStack(MarkerType.Lower, MarkerType.Digit, MarkerType.Roman);
        foreach (var m in new[] { "a", "b", "c", "d", "e", "f", "g", "h" }) s.Push(m);
        Assert.Equal(["i"], s.Push("i"));
        Assert.Equal(["i", "1"], s.Push("1"));
        Assert.Equal(["i", "1", "i"], s.Push("i"));
        Assert.Equal(["i", "1", "ii"], s.Push("ii"));
        Assert.Equal(["j"], s.Push("j"));
    }

    [Fact]
    public void Double_and_triple_letters_continue_after_z()
    {
        var s = new MarkerStack(MarkerType.Lower, MarkerType.Digit);
        foreach (var c in "abcdefghijklmnopqrstuvwxyz") s.Push(c.ToString());
        Assert.Equal(["aa"], s.Push("aa"));
        Assert.Equal(["bb"], s.Push("bb"));
    }

    [Theory]
    [InlineData(MarkerType.Lower, "zz", "aaa")]
    [InlineData(MarkerType.Lower, "z", "aa")]
    [InlineData(MarkerType.Digit, "9", "10")]
    [InlineData(MarkerType.Roman, "iv", "v")]
    [InlineData(MarkerType.Roman, "viii", "ix")]
    public void Next_marker(MarkerType type, string current, string next) => Assert.Equal(next, MarkerStack.Next(type, current));
}

public class EcfrParserTests
{
    private static readonly List<Citation> Items = EcfrParser.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ecfr-part.xml")));

    private static Citation Get(string id) => Items.Single(i => i.Id == id);

    [Fact]
    public void Part_and_section_use_official_citations()
    {
        var part = Get("12 CFR Part 999");
        Assert.Equal("EXAMPLE SECURITY PROGRAM", part.Title);
        Assert.Equal("12 U.S.C. 0000.", part.Props!["authority"]);

        var section = Get("12 CFR 999.1");
        Assert.Equal("12 CFR Part 999", section.Parent);
        Assert.Equal("Reports", section.Title);
        Assert.Equal("00 FR 0000, Jan. 1, 2000", section.Props!["source-note"]);
    }

    [Fact]
    public void Paragraphs_nest_and_take_italic_headings_as_titles()
    {
        var b = Get("12 CFR 999.1(b)");
        Assert.Equal("Incident report", b.Title);
        Assert.Equal("Each institution must notify the regulator within 72 hours.", b.Text);

        var b1 = Get("12 CFR 999.1(b)(1)");
        Assert.Equal("Reportable incident", b1.Title);
        Assert.Null(b1.Text);

        var b1i = Get("12 CFR 999.1(b)(1)(i)");
        Assert.Equal("12 CFR 999.1(b)(1)", b1i.Parent);
        Assert.Equal("A reportable incident is any incident that leads to:", b1i.Text);
        Assert.Equal("12 CFR 999.1(b)(1)(i)", Get("12 CFR 999.1(b)(1)(i)(A)").Parent);
        Assert.Equal("12 CFR 999.1(b)(1)", Get("12 CFR 999.1(b)(1)(ii)").Parent);
    }

    [Fact]
    public void Defined_terms_inside_a_paragraph_become_definitions_and_numbering_resumes()
    {
        Assert.Equal("For purposes of this part:", Get("12 CFR 999.1(b)(2)").Text);
        var d = Get("12 CFR 999.1(b)(2) \"Disruption\"");
        Assert.Equal("definition", d.Kind);
        Assert.Equal("12 CFR 999.1(b)(2)", d.Parent);
        Assert.Equal("Disruption means an unplanned outage.", d.Text);
        Assert.Equal("12 CFR 999.1(b)", Get("12 CFR 999.1(b)(3)").Parent);
    }

    [Fact]
    public void Each_defined_term_restarts_its_own_numbering()
    {
        Assert.Equal("As used in this part:", Get("12 CFR 999.2").Text);
        Assert.Equal("Except as provided in paragraph (2), a person who acts for an institution.", Get("12 CFR 999.2 \"Associate\"(1)").Text);
        Assert.Equal("12 CFR 999.2 \"Associate\"(1)", Get("12 CFR 999.2 \"Associate\"(1)(i)").Parent);
        Assert.Equal("12 CFR 999.2 \"Associate\"", Get("12 CFR 999.2 \"Associate\"(2)").Parent);
        Assert.Equal("Covered entity means an institution subject to this part.", Get("12 CFR 999.2 \"Covered entity\"").Text);
        Assert.Equal("Excludes public information.", Get("12 CFR 999.2 \"Record\"(2)").Text);
    }

    [Fact]
    public void Em_dash_headings_and_combined_markers()
    {
        Assert.Equal("Filing procedures", Get("12 CFR 999.1(b)(3)").Title);
        var timing = Get("12 CFR 999.1(b)(3)(i)");
        Assert.Equal("Timing", timing.Title);
        Assert.Equal("File within 30 days.", timing.Text);

        Assert.Equal("Keep records for five years.", Get("12 CFR 999.1(c)(1)").Text);
        Assert.Equal("12 CFR 999.1(c)", Get("12 CFR 999.1(c)(2)").Parent);
        Assert.Equal("12 CFR 999.1", Get("12 CFR 999.1(i)").Parent);
    }

    [Fact]
    public void Appendix_skips_table_of_contents_and_nests_outline()
    {
        var app = Get("12 CFR Part 999, Appendix A");
        Assert.Equal("Example Guidelines", app.Title);
        Assert.Equal("Example footnote.", app.Props!["footnotes"]);

        Assert.Equal("These guidelines set standards.", Get("12 CFR Part 999, Appendix A, I").Text);
        Assert.Equal("Involve the Board", Get("12 CFR Part 999, Appendix A, II.A").Title);
        Assert.Equal("12 CFR Part 999, Appendix A, II.A", Get("12 CFR Part 999, Appendix A, II.A.2").Parent);
        Assert.Equal("Encryption.", Get("12 CFR Part 999, Appendix A, II.B.1.b").Text);
        Assert.Equal("Deliver notice by mail.", Get("12 CFR Part 999, Appendix A, II.C.1").Text);
        Assert.DoesNotContain(Items, i => i.Title == "Scope");
    }

    [Fact]
    public void Appendix_paragraph_can_open_its_first_child_inline()
    {
        var a = Get("12 CFR Part 999, Appendix A, I.A");
        Assert.Equal("Definitions", a.Title);
        Assert.Null(a.Text);
        Assert.Equal("Terms have their usual meaning.", Get("12 CFR Part 999, Appendix A, I.A.1").Text);
        Assert.Equal("12 CFR Part 999, Appendix A, I.A", Get("12 CFR Part 999, Appendix A, I.A.2").Parent);
    }

    [Fact]
    public void Supplements_get_their_own_outline()
    {
        var sup = Get("12 CFR Part 999, Appendix A, Supplement A");
        Assert.Equal("Example Response Guidance", sup.Title);
        Assert.Equal("12 CFR Part 999, Appendix A", sup.Parent);
        var bg = Get("12 CFR Part 999, Appendix A, Supplement A, I");
        Assert.Equal("Background", bg.Title);
        Assert.Equal("Background for the supplement.", bg.Text);
        Assert.DoesNotContain(Items, i => i.Id.Contains('#'));
    }

    [Fact]
    public void Appendix_outline_follows_the_order_the_source_uses()
    {
        // I. → a. → 1. (letters before numbers), and amendment links are not text.
        Assert.Equal("12 CFR Part 999, Appendix B, I.a", Get("12 CFR Part 999, Appendix B, I.a.2").Parent);
        Assert.Equal("Summing market loans.", Get("12 CFR Part 999, Appendix B, I.b.1").Text);
        Assert.Null(Get("12 CFR Part 999, Appendix B").Text);
        Assert.DoesNotContain(Items, i => i.Text?.Contains("Link to an amendment") == true);
    }

    [Fact]
    public void Official_interpretations_use_comment_citations()
    {
        const string S = "12 CFR Part 999, Supplement I";
        Assert.Equal("interpretation", Get(S).Kind);
        Assert.Equal("This commentary interprets the example rule.", Get($"{S}, comment Introduction-1").Text);
        Assert.Equal($"{S}, Section 999.2", Get($"{S}, comment 2-1").Parent);
        Assert.Equal("Applicant", Get($"{S}, 2(a)").Title);
        Assert.Equal($"{S}, 2(a)", Get($"{S}, 2(a)(1)").Parent);
        Assert.Equal("A request can be an application.", Get($"{S}, comment 2(a)-1").Text);
        Assert.Equal("Examples", Get($"{S}, comment 2(a)(1)-1").Title);
        Assert.Equal($"{S}, comment 2(a)(1)-1.i", Get($"{S}, comment 2(a)(1)-1.i.A").Parent);
        Assert.Equal("A letter.", Get($"{S}, comment 2(a)(1)-1.ii").Text);
        Assert.Equal("Other requests.", Get($"{S}, comment 2(a)(1)-2").Text);
        // Section 999.20 is not inside 999.2, and HD3 anchors work like italic ones.
        Assert.Equal($"{S}, Section 999.20", Get($"{S}, 20(b)").Parent);
        Assert.Equal("Notices go out promptly.", Get($"{S}, comment 20(b)-1").Text);
    }

    [Fact]
    public void Ids_are_unique_and_parents_come_first()
    {
        var seen = new HashSet<string>();
        foreach (var i in Items)
        {
            Assert.True(seen.Add(i.Id), i.Id);
            if (i.Parent is not null) Assert.Contains(i.Parent, seen);
        }
    }
}

public class OscalLoaderTests
{
    private static readonly List<Citation> Items;

    static OscalLoaderTests()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "oscal-catalog.json")));
        var baselines = new Dictionary<string, SortedSet<string>> { ["xx-1"] = ["low", "moderate"] };
        Items = OscalLoader.Flatten(doc.RootElement.GetProperty("catalog"), baselines);
    }

    private static Citation Get(string id) => Items.Single(i => i.Id == id);

    [Fact]
    public void Control_text_fills_assignments_and_selections()
    {
        var c = Get("xx-1");
        Assert.Equal("control", c.Kind);
        Assert.Equal("XX-1", c.Label);
        Assert.Equal("xx", c.Parent);
        Assert.Equal(
            "a. Develop and disseminate to [Assignment: organization-defined personnel or roles]:\n  1. [Selection (one or more): organization-level; system-level] policy; and",
            c.Text);
        Assert.Equal("Policies address the family.", c.Guidance);
        Assert.Equal("low, moderate", c.Props!["baselines"]);
    }

    [Fact]
    public void Enhancements_and_withdrawn_controls()
    {
        Assert.Equal("enhancement", Get("xx-1.1").Kind);
        Assert.Equal("xx-1", Get("xx-1.1").Parent);
        var old = Get("xx-1.2");
        Assert.Equal("withdrawn", old.Props!["status"]);
        Assert.Equal("xx-1", old.Props["withdrawn-to"]);
    }

    [Fact]
    public void Csf_style_catalog_keeps_its_own_level_names()
    {
        Assert.Equal("function", Get("GV").Kind);
        Assert.Equal("category", Get("GV.OC").Kind);
        var sub = Get("GV.OC-01");
        Assert.Equal("subcategory", sub.Kind);
        Assert.Null(sub.Title); // title only repeats the ID
        Assert.Equal("The mission is understood", sub.Text);
        Assert.Equal("- Share the mission\n- Review the mission", sub.Guidance);
    }
}

public class EcfrScopeTests
{
    [Fact]
    public void Undesignated_subpart_is_named_by_its_heading()
    {
        const string xml = """
            <DIV6 N="ECFRe0000000000" TYPE="SUBPART" hierarchy_metadata="{&amp;quot;citation&amp;quot;:&amp;quot;17 CFR Part 999 Subpart ECFRe0000000000&amp;quot;}">
            <HEAD>Regulation EX&#x2014;Example Systems Rule</HEAD>
            <DIV8 N="999.1" TYPE="SECTION" hierarchy_metadata="{&quot;citation&quot;:&quot;17 CFR 999.1&quot;}">
            <HEAD>&#xA7; 999.1 Definitions.</HEAD><P>Example text.</P></DIV8>
            </DIV6>
            """;
        var items = EcfrParser.Parse(xml);
        Assert.Equal("17 CFR Part 999, Regulation EX", items[0].Id);
        Assert.Equal("Example Systems Rule", items[0].Title);
        Assert.Equal("17 CFR Part 999, Regulation EX", items[1].Parent);
    }

    [Fact]
    public void Section_numbers_with_parentheses_are_stripped_from_titles()
    {
        const string xml = """
            <DIV8 N="999.206(4)-7" TYPE="SECTION" hierarchy_metadata="{&quot;citation&quot;:&quot;17 CFR 999.206(4)-7&quot;}">
            <HEAD>&#xA7; 999.206(4)-7 Compliance procedures and practices.</HEAD><P>(a) Adopt policies.</P></DIV8>
            """;
        var items = EcfrParser.Parse(xml);
        Assert.Equal("Compliance procedures and practices", items[0].Title);
        Assert.Equal("17 CFR 999.206(4)-7(a)", items[1].Id);
    }
}

public class EcfrClauseTests
{
    // Synthetic clause shaped like DFARS 252.204-70xx: the clause text sits inside <EXTRACT>.
    private const string Xml = """
        <ECFR><DIV5 N="252" TYPE="PART"><HEAD>PART 252—SAMPLE CLAUSES</HEAD>
        <DIV8 N="252.204-7999" TYPE="SECTION" hierarchy_metadata="{&quot;citation&quot;:&quot;48 CFR 252.204-7999&quot;}">
        <HEAD>252.204-7999 Sample Safeguarding Clause.</HEAD>
        <P>As prescribed in 204.9999, use the following clause:</P>
        <EXTRACT>
        <HD1>Sample Safeguarding Clause (JAN 2099)</HD1>
        <P>(a) <I>Scope.</I> The Contractor shall protect sample data.</P>
        <P>(b) <I>Reporting.</I> The Contractor shall—</P>
        <P>(1) Report within 72 hours; and</P>
        <P>(2) Keep records.</P>
        </EXTRACT>
        <HD3>(End of clause)</HD3>
        <CITA TYPE="N">[99 FR 1, Jan. 1, 2099]</CITA>
        </DIV8></DIV5></ECFR>
        """;

    [Fact]
    public void Clause_paragraphs_inside_extract_become_paragraphs()
    {
        var items = EcfrParser.Parse(Xml);
        var ids = items.Select(i => i.Id).ToList();
        Assert.Contains("48 CFR 252.204-7999(a)", ids);
        Assert.Contains("48 CFR 252.204-7999(b)(2)", ids);
        Assert.Equal("Keep records.", items.Single(i => i.Id == "48 CFR 252.204-7999(b)(2)").Text);
        Assert.DoesNotContain(items, i => i.Text?.Contains("End of clause", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Far_wording_insert_the_following_clause_is_recognised()
    {
        var items = EcfrParser.Parse(Xml.Replace("use the following clause", "insert the following clause", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Id == "48 CFR 252.204-7999(b)(2)");
    }
}

public class EcfrSampleExtractTests
{
    // Synthetic section quoting a sample notice: the quoted "(1)" items must not become paragraphs.
    private const string Xml = """
        <ECFR><DIV5 N="999" TYPE="PART"><HEAD>PART 999—SAMPLE</HEAD>
        <DIV8 N="999.1" TYPE="SECTION" hierarchy_metadata="{&quot;citation&quot;:&quot;12 CFR 999.1&quot;}">
        <HEAD>§ 999.1 Notices.</HEAD>
        <P>(a) <I>Notice.</I> A bank shall give the following notice:</P>
        <EXTRACT><P>Sample Notice</P><P>(1) You may lose your sample.</P></EXTRACT>
        <P>(b) <I>Timing.</I> Give it early.</P>
        </DIV8></DIV5></ECFR>
        """;

    [Fact]
    public void Sample_notice_extract_stays_quoted_text()
    {
        var items = EcfrParser.Parse(Xml);
        Assert.DoesNotContain(items, i => i.Id == "12 CFR 999.1(a)(1)");
        Assert.Contains("You may lose your sample.", items.Single(i => i.Id == "12 CFR 999.1(a)").Text);
        Assert.Contains(items, i => i.Id == "12 CFR 999.1(b)");
    }
}
