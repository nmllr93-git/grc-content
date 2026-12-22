using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads an EU regulation from EUR-Lex HTML (loader type "eurlex"). Articles come from the consolidated
/// text (<c>url</c>, CELEX 0yyyyRnnnn-yyyymmdd), which has corrigenda applied; recitals come from the
/// Official Journal text (<c>recitals-url</c>, CELEX 3yyyyRnnnn), because consolidated texts leave them out.
/// Tree: chapter > section > article > paragraph > point > sub-point; annexes follow the articles, and
/// recitals sit under one "Recitals" node.
/// Ids follow the usual way of citing EU law, e.g. "GDPR Art. 5(1)(a)" and "GDPR Recital 39".
/// EU legal texts may be reused with acknowledgement of the source (Commission Decision 2011/833/EU).
/// </summary>
public sealed partial class EurLexLoader(IFetcher fetcher, string? sourcesDir = null) : ILoader
{
    /// <summary>
    /// EUR-Lex answers automated clients with a bot check (202, empty page). When the live page is refused,
    /// ask the EU Publications Office's Cellar repository, the EU's own service for automated downloads, which
    /// serves the same document by CELEX number. If that fails too, use a pinned copy saved once from a browser:
    /// sources/{folder}/pinned/{CELEX}.html.gz.
    /// </summary>
    private async Task<(byte[] Bytes, bool Pinned)> GetAsync(SourceManifest source, string url, CancellationToken ct)
    {
        try
        {
            return (await fetcher.GetBytesAsync(url, ct), false);
        }
        catch (HttpRequestException ex) when (CelexRegex().Match(url) is { Success: true } celex)
        {
            try
            {
                var bytes = await fetcher.GetBytesAsync(CellarUrl + celex.Groups[1].Value, ct);
                Console.Error.WriteLine($"{source.Id}: live page refused ({ex.Message}); loaded from the EU Publications Office (Cellar).");
                return (bytes, false);
            }
            catch (HttpRequestException) when (PinnedPath(source, url) is { } p && File.Exists(p))
            {
                // Fall through to the pinned copy.
            }
            var path = PinnedPath(source, url)!;
            Console.Error.WriteLine($"{source.Id}: live page refused ({ex.Message}); using pinned copy {Path.GetFileName(path)}.");
            await using var gz = new System.IO.Compression.GZipStream(File.OpenRead(path), System.IO.Compression.CompressionMode.Decompress);
            using var ms = new MemoryStream();
            await gz.CopyToAsync(ms, ct);
            return (ms.ToArray(), true);
        }
    }

    internal const string CellarUrl = "https://publications.europa.eu/resource/celex/";

    private string? PinnedPath(SourceManifest source, string url)
    {
        if (sourcesDir is null) return null;
        var m = CelexRegex().Match(url);
        return m.Success ? Path.Combine(sourcesDir, source.Folder, "pinned", m.Groups[1].Value + ".html.gz") : null;
    }

    [GeneratedRegex(@"CELEX:([0-9A-Za-z\-()]+)")]
    private static partial Regex CelexRegex();

    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var url = source.Loader?.Url ?? throw new InvalidDataException($"{source.Id}: loader.url is required.");
        var prefix = source.Loader.CitePrefix ?? source.ShortName ?? source.Id;
        var (bytes, pinned) = await GetAsync(source, url, ct);
        var items = ParseConsolidated(Encoding.UTF8.GetString(bytes), prefix);

        var hashInput = new List<byte>(bytes);
        if (source.Loader.RecitalsUrl is { Length: > 0 } recitalsUrl)
        {
            var (recitalBytes, recitalsPinned) = await GetAsync(source, recitalsUrl, ct);
            pinned |= recitalsPinned;
            hashInput.AddRange(recitalBytes);
            items.AddRange(ParseRecitals(Encoding.UTF8.GetString(recitalBytes), prefix, items.Count));
        }
        if (!items.Any(i => i.Kind == "article")) throw new InvalidDataException($"{source.Id}: no articles found at {url} (page layout changed?).");

        var m = ConsolidatedDateRegex().Match(url);
        var version = m.Success
            ? DateTime.ParseExact(m.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture).ToString("yyyy-MM-dd")
            : source.Loader.Published // An act never consolidated: its Official Journal date.
                ?? throw new InvalidDataException($"{source.Id}: an Official Journal text needs loader.published (yyyy-MM-dd).");
        return new CitationSet
        {
            Source = source.Id,
            Version = version,
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = url,
                Sha256 = Hashing.Sha256([.. hashInput]),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = string.Join(" ", new[]
                {
                    m.Success ? $"consolidated {m.Groups[1].Value}" : null,
                    pinned ? "(pinned copy: EUR-Lex refused the automated download)" : null,
                }.OfType<string>()) is { Length: > 0 } pv ? pv : null,
            },
            Items = items,
        };
    }

    // ---- Consolidated text ----------------------------------------------------------------------

    internal static List<Citation> ParseConsolidated(string html, string prefix)
    {
        var container = Container(html);
        var items = new List<Citation>();
        Walk(container, null, prefix, items);
        return items;
    }

    private static void Walk(XElement parent, string? parentId, string prefix, List<Citation> items)
    {
        foreach (var e in parent.Elements())
        {
            var id = (string?)e.Attribute("id") ?? "";
            if (e.Name.LocalName != "div") continue;
            if (ChapterIdRegex().Match(id) is { Success: true } ch)
            {
                var (label, title) = DivisionTitles(e);
                var cid = id.Contains(".sct_", StringComparison.Ordinal)
                    ? $"{prefix} Chapter {ch.Groups[1].Value}, Section {ch.Groups[2].Value}"
                    : $"{prefix} Chapter {ch.Groups[1].Value}";
                Add(items, cid, parentId, id.Contains(".sct_", StringComparison.Ordinal) ? "section" : "chapter",
                    label ?? cid[(prefix.Length + 1)..], title, null);
                Walk(e, cid, prefix, items);
            }
            else if (ArticleIdRegex().Match(id) is { Success: true } art)
            {
                Article(e, art.Groups[1].Value, parentId, prefix, items);
            }
            else if (AnnexIdRegex().Match(id) is { Success: true } anx)
            {
                Annex(e, anx.Groups[1].Value, prefix, items);
            }
            else
            {
                Walk(e, parentId, prefix, items); // wrappers (eli-container, enacting terms)
            }
        }
    }

    private static void Article(XElement art, string number, string? parentId, string prefix, List<Citation> items)
    {
        if (art.Elements().Any(e => HasClass(e, "oj-ti-art")))
        {
            OjArticle(art, number, parentId, prefix, items);
            return;
        }
        var artId = $"{prefix} Art. {number}";
        var title = Clean(art.Descendants().FirstOrDefault(d => HasClass(d, "stitle-article-norm")));
        var isDefinitions = title?.Equals("Definitions", StringComparison.OrdinalIgnoreCase) == true;

        var body = art.Elements().Where(e => !HasClass(e, "title-article-norm") && !HasClass(e, "eli-title")).ToList();
        var paragraphs = body.Where(e => e.Name.LocalName == "div" && HasClass(e, "norm") && e.Elements().Any(c => HasClass(c, "no-parag"))).ToList();

        if (paragraphs.Count == 0)
        {
            // One unnumbered block: the article itself holds the text and its points.
            Add(items, artId, parentId, "article", $"Art. {number}", title, OwnText(body));
            Points(body, artId, prefix, items, isDefinitions ? "definition" : "point");
            return;
        }

        Add(items, artId, parentId, "article", $"Art. {number}", title, OwnText(body.Except(paragraphs)));
        foreach (var p in paragraphs)
        {
            var num = Clean(p.Elements().First(c => HasClass(c, "no-parag")))!.TrimEnd('.', ' ');
            var pid = $"{artId}({num})";
            var content = p.Elements().Where(c => !HasClass(c, "no-parag")).ToList();
            // The paragraph text usually sits in an "inline-element" div; flatten it.
            var inner = content.SelectMany(c => HasClass(c, "inline-element") && c.Name.LocalName == "div" && !IsTextDiv(c) ? c.Elements() : [c]).ToList();
            Add(items, pid, artId, "paragraph", $"Art. {number}({num})", null, OwnText(inner));
            Points(inner, pid, prefix, items, "point");
        }
    }

    // ---- Official Journal layout, for acts EUR-Lex has not consolidated (DORA) ----------------------

    /// <summary>Paragraphs are plain "1. ..." lines in divs "005.001"; points are two-column table rows.</summary>
    private static void OjArticle(XElement art, string number, string? parentId, string prefix, List<Citation> items)
    {
        var artId = $"{prefix} Art. {number}";
        var title = Clean(art.Descendants().FirstOrDefault(d => HasClass(d, "oj-sti-art")));
        var kind = title?.Equals("Definitions", StringComparison.OrdinalIgnoreCase) == true ? "definition" : "point";
        var body = art.Elements().Where(e => !HasClass(e, "oj-ti-art") && !HasClass(e, "eli-title")).ToList();
        var paragraphs = body.Where(e => OjParagraphIdRegex().IsMatch((string?)e.Attribute("id") ?? "")).ToList();
        var loose = body.Except(paragraphs).ToList();

        Add(items, artId, parentId, "article", $"Art. {number}", title, OjText(loose));
        OjPoints(loose, artId, prefix, items, kind);
        foreach (var p in paragraphs)
        {
            var children = p.Elements().ToList();
            var text = OjText(children);
            var m = OjNumberRegex().Match(text ?? "");
            var id = m.Success ? $"{artId}({m.Groups[1].Value})" : artId;
            if (m.Success) Add(items, id, artId, "paragraph", id[(prefix.Length + 1)..], null, text![m.Length..]);
            else if (text is not null && items.First(i => i.Id == artId) is var a) a.Text = a.Text is null ? text : a.Text + "\n" + text;
            OjPoints(children, id, prefix, items, kind);
        }
    }

    private static string? OjText(IEnumerable<XElement> elements)
    {
        var lines = elements.Where(e => e.Name.LocalName == "p" && !HasClass(e, "oj-note")).Select(Clean).OfType<string>().ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private static void OjPoints(IEnumerable<XElement> elements, string parentId, string prefix, List<Citation> items, string kind)
    {
        var indent = 0;
        foreach (var row in elements.Where(e => e.Name.LocalName == "table").SelectMany(t => t.Elements()).SelectMany(e => e.Name.LocalName == "tbody" ? e.Elements() : [e]).Where(e => e.Name.LocalName == "tr"))
        {
            var cells = row.Elements().Where(c => c.Name.LocalName == "td").ToList();
            if (cells.Count != 2 || Clean(cells[0]) is not { } mark) continue;
            var id = IndentMarkerRegex().IsMatch(mark) ? $"{parentId}, indent {++indent}" : $"{parentId}({mark.Trim('(', ')', '.', ' ')})";
            var children = cells[1].Elements().ToList();
            Add(items, id, parentId, kind, id[(prefix.Length + 1)..], null, OjText(children));
            OjPoints(children, id, prefix, items, kind);
        }
    }

    /// <summary>
    /// An annex: optional headings ("Section A. ...", "1. Introduction", "a. ...") that group text, numbered
    /// points and tables. Ids read "Annex III(1)(a)", or "Annex VIII, Section A(1)" under a lettered section.
    /// </summary>
    private static void Annex(XElement annex, string number, string prefix, List<Citation> items)
    {
        var titles = annex.Elements().Where(e => HasClass(e, "title-annex-1") || HasClass(e, "title-annex-2")).Select(Clean).OfType<string>().ToList();
        var annexId = $"{prefix} Annex {number}";
        var title = titles.Skip(1).FirstOrDefault();
        var blocks = annex.Elements().Where(e => !HasClass(e, "title-annex-1") && !HasClass(e, "title-annex-2") && !HasClass(e, "footnote")).ToList();

        // Split the annex at its headings; each part is one citation with its own text and points.
        var parts = new List<(int Level, string? Heading, List<XElement> Content)> { (0, null, []) };
        foreach (var b in blocks)
        {
            var level = HasClass(b, "title-gr-seq-level-1") ? 1 : HasClass(b, "title-gr-seq-level-2") ? 2 : 0;
            if (level == 0) { parts[^1].Content.Add(b); continue; }
            var heading = Clean(b);
            if (heading is null) continue;
            // "Section 1" followed by its title on the next line is one heading.
            if (parts[^1] is { Level: > 0, Heading: { } last, Content.Count: 0 } && SectionOnlyRegex().IsMatch(last) && !AnnexHeadingRegex().IsMatch(heading))
                parts[^1] = (parts[^1].Level, $"{last}. {heading}", []);
            else
                parts.Add((level, heading, []));
        }

        var level1 = annexId;
        foreach (var (level, heading, content) in parts)
        {
            var id = annexId;
            if (level == 0)
            {
                Add(items, annexId, null, "annex", $"Annex {number}", title, AnnexText(content));
            }
            else
            {
                var parent = level == 1 ? annexId : level1;
                var m = AnnexHeadingRegex().Match(heading!);
                id = m.Groups["section"].Success ? $"{parent}, Section {m.Groups["section"].Value}"
                    : m.Groups["number"].Success ? $"{parent}({m.Groups["number"].Value})"
                    : $"{parent}, {heading}";
                var headingTitle = m.Success ? heading![m.Length..].Trim() : heading;
                Add(items, id, parent, "heading", id[(prefix.Length + 1)..], string.IsNullOrEmpty(headingTitle) ? null : headingTitle, AnnexText(content));
                if (level == 1) level1 = id;
            }
            AnnexPoints(content, id, annexId, prefix, items);
        }
    }

    /// <summary>
    /// Annex points come as list grids or as indented "1. ..." / "5.1. ..." paragraphs. A grid right after an
    /// indented paragraph that ends in ":" is that paragraph's own list.
    /// </summary>
    private static void AnnexPoints(List<XElement> content, string containerId, string annexId, string prefix, List<Citation> items)
    {
        Citation? lead = null;
        var grids = new List<XElement>();
        void Flush()
        {
            Points(grids, lead?.Id ?? containerId, prefix, items, "point");
            grids.Clear();
        }
        foreach (var e in content)
        {
            if (HangingPoint(e) is { } point)
            {
                Flush();
                var (mark, text) = point;
                // "5.1." already names its heading 5, so it hangs off the annex number.
                var id = mark.Contains('.', StringComparison.Ordinal) ? $"{annexId}({mark})" : $"{containerId}({mark})";
                Add(items, id, containerId, "point", id[(prefix.Length + 1)..], null, text);
                lead = text?.EndsWith(':') == true ? items[^1] : null;
            }
            else if (HasClass(e, "grid-container"))
            {
                grids.Add(e);
            }
        }
        Flush();
    }

    /// <summary>An indented paragraph whose number is set apart by a wide space: ("5.1", "The purpose of...").</summary>
    private static (string Mark, string? Text)? HangingPoint(XElement e)
    {
        if (e.Name.LocalName != "div" || ((string?)e.Attribute("style"))?.Contains("text-indent", StringComparison.Ordinal) != true) return null;
        var m = HangingNumberRegex().Match(Clean(e) ?? "");
        return m.Success ? (m.Groups[1].Value, Clean(e)![m.Length..]) : null;
    }

    /// <summary>Paragraphs, then any table as one line per row ("cell | cell").</summary>
    private static string? AnnexText(List<XElement> content)
    {
        var rows = content.SelectMany(e => e.DescendantsAndSelf()).Where(e => e.Name.LocalName == "tr" && !e.Ancestors().Any(a => HasClass(a, "grid-container")))
            .Select(r => string.Join(" | ", r.Elements().Where(c => c.Name.LocalName is "td" or "th").Select(c => Clean(c) ?? "")))
            .Where(r => r.Trim(' ', '|').Length > 0);
        var lines = new[] { OwnText(content) }.Concat(rows).OfType<string>().ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private static void Points(IEnumerable<XElement> elements, string parentId, string prefix, List<Citation> items, string kind)
    {
        var indent = 0;
        foreach (var grid in elements.Where(e => HasClass(e, "grid-container")))
        {
            var marker = Clean(grid.Elements().FirstOrDefault(c => HasClass(c, "grid-list-column-1")));
            var content = grid.Elements().FirstOrDefault(c => HasClass(c, "grid-list-column-2"));
            if (marker is null || content is null) continue;
            var mark = marker.Trim();
            // Dashed items carry no number of their own; EU practice cites them as "first indent", "second indent"...
            var id = IndentMarkerRegex().IsMatch(mark)
                ? $"{parentId}, indent {++indent}"
                : parentId + (mark.StartsWith('(') ? mark : $"({mark.TrimEnd('.')})");
            var children = content.Elements().ToList();
            Add(items, id, parentId, kind, id[(prefix.Length + 1)..], null, OwnText(children));
            Points(children, id, prefix, items, kind == "definition" ? "definition" : "point");
        }
    }

    /// <summary>Text of the p elements at this level, skipping nested lists and amendment markers (►B, ▼C1).</summary>
    private static string? OwnText(IEnumerable<XElement> elements)
    {
        var lines = elements
            .Where(e => (e.Name.LocalName == "p" || IsTextDiv(e)) && !HasClass(e, "modref") && !HasClass(e, "arrow") && !HasClass(e, "footnote"))
            .Select(Clean)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>
    /// A div that holds its text directly rather than in a p: a paragraph's "inline-element" with no p inside
    /// (GDPR Art. 1(1)) or a dashed list item (div class="list"). Divs with block children are containers.
    /// </summary>
    private static bool IsTextDiv(XElement e) =>
        e.Name.LocalName == "div"
        && e.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value))
        && !e.Elements().Any(c => c.Name.LocalName is "p" or "div" or "table");

    private static (string? Label, string? Title) DivisionTitles(XElement div)
    {
        if (div.Elements().FirstOrDefault(e => HasClass(e, "oj-ti-section-1")) is { } oj)
        {
            var t = Clean(div.Elements().FirstOrDefault(e => HasClass(e, "eli-title")));
            return (Clean(oj)?.Replace("CHAPTER", "Chapter", StringComparison.Ordinal), t);
        }
        var heads = div.Elements().Where(e => HasClass(e, "title-division-1") || HasClass(e, "title-division-2")).ToList();
        string? Pick(string cls) => Clean(heads.FirstOrDefault(h => HasClass(h, cls)));
        var label = Pick("title-division-1");
        // "CHAPTER I" reads better as "Chapter I".
        if (label is not null && label.StartsWith("CHAPTER", StringComparison.Ordinal)) label = "Chapter" + label["CHAPTER".Length..];
        return (label, Pick("title-division-2"));
    }

    // ---- Recitals (Official Journal text) --------------------------------------------------------

    internal static List<Citation> ParseRecitals(string html, string prefix, int orderOffset)
    {
        var container = Container(html);
        var recitals = container.Descendants()
            .Where(e => e.Name.LocalName == "div" && RecitalIdRegex().IsMatch((string?)e.Attribute("id") ?? ""))
            .ToList();
        var items = new List<Citation>();
        if (recitals.Count == 0) return items;

        var rootId = $"{prefix} Recitals";
        items.Add(new Citation { Id = rootId, Kind = "recitals", Label = "Recitals", Title = "Recitals (preamble)", Order = orderOffset + 1 });
        foreach (var r in recitals)
        {
            var cells = r.Descendants().Where(d => d.Name.LocalName == "td").ToList();
            if (cells.Count < 2) continue;
            var number = Clean(cells[0])!.Trim('(', ')', ' ');
            var text = string.Join("\n", cells[1].Elements().Where(e => e.Name.LocalName == "p").Select(Clean).Where(s => !string.IsNullOrWhiteSpace(s)));
            items.Add(new Citation
            {
                Id = $"{prefix} Recital {number}", Parent = rootId, Kind = "recital", Label = $"Recital {number}",
                Text = text.Length == 0 ? null : text, Order = orderOffset + items.Count + 1,
            });
        }
        return items;
    }

    // ---- Helpers ---------------------------------------------------------------------------------

    /// <summary>
    /// EUR-Lex pages are XHTML whose head is not well-formed, but the document body (from the
    /// "eli-container" div) is; parse just that part as XML so no HTML library is needed.
    /// </summary>
    private static XElement Container(string html)
    {
        var start = html.IndexOf("<div class=\"eli-container\"", StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException("EUR-Lex page has no eli-container (layout changed?).");
        var end = html.LastIndexOf("</body>", StringComparison.Ordinal);
        var body = html[start..(end > start ? end : html.Length)];
        body = ScriptRegex().Replace(body, "");
        var doc = XDocument.Parse($"<root xmlns=\"http://www.w3.org/1999/xhtml\">{body.Replace("&nbsp;", " ", StringComparison.Ordinal)}</root>");
        return doc.Root!;
    }

    private static bool HasClass(XElement e, string cls) =>
        ((string?)e.Attribute("class"))?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls) == true;

    private static string? Clean(XElement? e)
    {
        if (e is null) return null;
        var sb = new StringBuilder();
        foreach (var node in e.DescendantNodes())
        {
            if (node is not XText t) continue;
            // Footnote markers are links to "#..." anchors; they are not part of the legal text.
            if (t.Ancestors().TakeWhile(a => a != e).Any(a => a.Name.LocalName == "a" && ((string?)a.Attribute("href"))?.StartsWith('#') == true)) continue;
            sb.Append(t.Value);
        }
        var s = WhitespaceRegex().Replace(sb.ToString().Replace(' ', ' '), " ").Trim();
        return s.Length == 0 ? null : s;
    }

    private static void Add(List<Citation> items, string id, string? parent, string kind, string label, string? title, string? text)
    {
        if (items.Any(i => i.Id == id)) id += $" #{items.Count(i => i.Id.StartsWith(id, StringComparison.Ordinal)) + 1}";
        items.Add(new Citation { Id = id, Parent = parent, Kind = kind, Label = label, Title = title, Text = text, Order = items.Count + 1 });
    }

    [GeneratedRegex(@"^cpt_([IVXLC]+)(?:\.sct_([IVXLC]+|\d+))?$")]
    private static partial Regex ChapterIdRegex();

    [GeneratedRegex(@"^art_(\d+[a-z]?)$")]
    private static partial Regex ArticleIdRegex();

    [GeneratedRegex(@"^\d{3}\.\d{3}$")]
    private static partial Regex OjParagraphIdRegex();

    [GeneratedRegex(@"^(\d+[a-z]?)\.\s+")]
    private static partial Regex OjNumberRegex();

    [GeneratedRegex(@"^\(?(\d+(?:\.\d+)*[a-z]?|[a-z]{1,4})[.)]\s*")]
    private static partial Regex HangingNumberRegex();

    [GeneratedRegex(@"^anx_([IVXLC]+|\d+)$")]
    private static partial Regex AnnexIdRegex();

    [GeneratedRegex(@"^(?:Section (?<section>[A-Z]|\d+)|(?<number>\d+|[a-z])\.)(?:[\s.—–:]+|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AnnexHeadingRegex();

    [GeneratedRegex(@"^Section ([A-Z]|\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SectionOnlyRegex();

    [GeneratedRegex(@"^rct_\d+$")]
    private static partial Regex RecitalIdRegex();

    [GeneratedRegex(@"CELEX:0\d{4}[A-Z]\d{4}-(\d{8})", RegexOptions.IgnoreCase)]
    private static partial Regex ConsolidatedDateRegex();

    [GeneratedRegex(@"<script\b[^>]*>.*?</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRegex();

    [GeneratedRegex(@"^[—–\-•]$")]
    private static partial Regex IndentMarkerRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
