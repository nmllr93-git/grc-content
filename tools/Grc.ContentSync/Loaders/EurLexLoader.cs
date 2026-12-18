using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads an EU regulation from EUR-Lex HTML (loader type "eurlex"). Articles come from the consolidated
/// text (<c>url</c>, CELEX 0yyyyRnnnn-yyyymmdd), which has corrigenda applied; recitals come from the
/// Official Journal text (<c>recitals-url</c>, CELEX 3yyyyRnnnn), because consolidated texts leave them out.
/// Tree: chapter > section > article > paragraph > point > sub-point; recitals sit under one "Recitals" node.
/// Ids follow the usual way of citing EU law, e.g. "GDPR Art. 5(1)(a)" and "GDPR Recital 39".
/// EU legal texts may be reused with acknowledgement of the source (Commission Decision 2011/833/EU).
/// </summary>
public sealed partial class EurLexLoader(IFetcher fetcher, string? sourcesDir = null) : ILoader
{
    /// <summary>
    /// EUR-Lex answers automated clients with a bot check (202, empty page). When the live page is
    /// refused, fall back to a pinned copy saved once from a browser: sources/{folder}/pinned/{CELEX}.html.gz.
    /// The live page is still tried first on every sync, so a newer upstream text wins when reachable.
    /// </summary>
    private async Task<(byte[] Bytes, bool Pinned)> GetAsync(SourceManifest source, string url, CancellationToken ct)
    {
        try
        {
            return (await fetcher.GetBytesAsync(url, ct), false);
        }
        catch (HttpRequestException ex) when (PinnedPath(source, url) is { } path && File.Exists(path))
        {
            Console.Error.WriteLine($"{source.Id}: live page refused ({ex.Message}); using pinned copy {Path.GetFileName(path)}.");
            await using var gz = new System.IO.Compression.GZipStream(File.OpenRead(path), System.IO.Compression.CompressionMode.Decompress);
            using var ms = new MemoryStream();
            await gz.CopyToAsync(ms, ct);
            return (ms.ToArray(), true);
        }
    }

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
            : DateTime.UtcNow.ToString("yyyy-MM-dd");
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
            else
            {
                Walk(e, parentId, prefix, items); // wrappers (eli-container, enacting terms)
            }
        }
    }

    private static void Article(XElement art, string number, string? parentId, string prefix, List<Citation> items)
    {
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

    [GeneratedRegex(@"^cpt_([IVXLC]+)(?:\.sct_(\d+))?$")]
    private static partial Regex ChapterIdRegex();

    [GeneratedRegex(@"^art_(\d+[a-z]?)$")]
    private static partial Regex ArticleIdRegex();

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
