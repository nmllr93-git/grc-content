using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads a chapter of the United States Code from govinfo's HTML edition (loader type "uscode",
/// .../USCODE-2024-title50/html/USCODE-2024-title50-chap50.htm). Tree: chapter > subchapter > section >
/// (a) > (1) > (A) > (i) > (I). Only the statute text is read; editorial notes are skipped.
/// The version is the "current through" date printed in the file. The Code is a US government work.
/// </summary>
public sealed partial class UsCodeLoader(IFetcher fetcher) : ILoader
{
    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var url = source.Loader?.Url ?? throw new InvalidDataException($"{source.Id}: loader.url is required.");
        var bytes = await fetcher.GetBytesAsync(url, ct);
        var html = Encoding.UTF8.GetString(bytes);
        // govinfo answers a missing edition with a normal-looking error page, so check for the file's own marker.
        var through = CurrentThroughRegex().Match(html);
        if (!through.Success) throw new InvalidDataException($"{source.Id}: {url} is not a US Code file (edition not published yet?).");
        var version = DateTime.ParseExact(through.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var items = Parse(html);
        if (items.All(i => i.Kind != "section")) throw new InvalidDataException($"{source.Id}: no sections found at {url} (layout changed?).");
        return new CitationSet
        {
            Source = source.Id,
            Version = version,
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = url,
                Sha256 = Hashing.Sha256(bytes),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = $"US Code (govinfo), laws in effect on {version}",
            },
            Items = items,
        };
    }

    internal static List<Citation> Parse(string html)
    {
        var items = new List<Citation>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var code = TitleRegex().Match(html).Groups[1].Value + " U.S.C.";
        string? chapter = null, subchapter = null, section = null;
        var definitions = false;
        var inStatute = false;
        // Open paragraphs by level: 1 (a), 2 (1), 3 (A), 4 (i), 5 (I).
        var open = new Citation?[6];
        Citation? current = null;

        Citation Add(string id, string? parent, string kind, string label, string? title, string? text)
        {
            var unique = id;
            for (var n = 2; !ids.Add(unique); n++) unique = $"{id} #{n}";
            var c = new Citation { Id = unique, Parent = parent, Kind = kind, Label = label, Title = title, Text = text, Order = items.Count + 1 };
            items.Add(c);
            return c;
        }

        foreach (Match m in BlockRegex().Matches(html))
        {
            if (m.Groups["field"].Success)
            {
                inStatute = m.Groups["field"].Value == "start";
                continue;
            }
            var cls = m.Groups["class"].Value;
            var text = Clean(m.Groups["body"].Value);
            if (text.Length == 0) continue;
            switch (cls)
            {
                case "chapter-head":
                    chapter = Add($"{code} {Division(text).Label}", null, "chapter", Division(text).Label, Division(text).Title, null).Id;
                    continue;
                case "subchapter-head":
                    subchapter = Add($"{chapter ?? code}, {Division(text).Label}", chapter, "subchapter", Division(text).Label, Division(text).Title, null).Id;
                    continue;
                case "section-head":
                {
                    var s = SectionHeadRegex().Match(text);
                    if (!s.Success) continue;
                    var title = s.Groups[2].Value.TrimEnd('.');
                    var id = $"{code} {s.Groups[1].Value}";
                    current = Add(id, subchapter ?? chapter, "section", id, title, null);
                    if (GoneRegex().IsMatch(title)) current.Props = new SortedDictionary<string, string> { ["status"] = "withdrawn" };
                    section = current.Id;
                    definitions = title.StartsWith("Definition", StringComparison.OrdinalIgnoreCase);
                    Array.Clear(open);
                    continue;
                }
            }
            if (!inStatute || section is null || current is null) continue;
            var heading = cls.EndsWith("-head", StringComparison.Ordinal);
            if (!heading && !cls.StartsWith("statutory-body", StringComparison.Ordinal)) continue;

            var markers = MarkersRegex().Match(text);
            if (!markers.Success)
            {
                if (!heading) current.Text = current.Text is null ? text : current.Text + "\n" + text;
                continue;
            }
            var em = IndentRegex().Match(cls) is { Success: true } i ? int.Parse(i.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var rest = text[markers.Length..].Trim();
            var captures = markers.Groups[1].Captures;
            for (var k = 0; k < captures.Count; k++)
            {
                var level = Level(captures[k].Value, heading ? HeadLevel(cls) : em + 1 + k, open);
                var parent = open.Take(level).LastOrDefault(p => p is not null)?.Id ?? section;
                Array.Clear(open, level, open.Length - level);
                var last = k == captures.Count - 1;
                current = Add($"{parent}({captures[k].Value})", parent, definitions ? "definition" : "paragraph",
                    $"{parent}({captures[k].Value})", last && heading ? rest.TrimEnd('.') : null, last && !heading && rest.Length > 0 ? rest : null);
                if (last && GoneRegex().IsMatch(rest)) current.Props = new SortedDictionary<string, string> { ["status"] = "withdrawn" };
                open[level] = current;
            }
        }
        return items;
    }

    /// <summary>
    /// Level from the marker's own form. (i), (v), (x), (c)... can be a letter or a roman numeral (and (I), (C)...
    /// a capital letter or a roman one), so those go by how deep the line is set and by what is already open.
    /// </summary>
    private static int Level(string marker, int depth, Citation?[] open)
    {
        if (char.IsDigit(marker[0])) return 2;
        var roman = RomanRegex().IsMatch(marker);
        return char.IsLower(marker[0])
            ? roman && (depth >= 4 || marker.Length > 1 && marker[0] != marker[^1] || open[3] is not null && depth >= 3) ? 4 : 1
            : roman && (depth >= 5 || marker.Length > 1 && marker[0] != marker[^1] || open[4] is not null && depth >= 4) ? 5 : 3;
    }

    private static int HeadLevel(string cls) => cls switch
    {
        "subsection-head" => 1, "paragraph-head" => 2, "subparagraph-head" => 3, "clause-head" => 4, "subclause-head" => 5, _ => 1,
    };

    /// <summary>"SUBCHAPTER I—GENERAL PROVISIONS" gives "Subchapter I" and "GENERAL PROVISIONS".</summary>
    private static (string Label, string? Title) Division(string text)
    {
        var dash = text.IndexOf('—');
        var label = (dash < 0 ? text : text[..dash]).Trim();
        var space = label.IndexOf(' ');
        if (space > 0) label = char.ToUpperInvariant(label[0]) + label[1..space].ToLowerInvariant() + label[space..];
        return (label, dash < 0 ? null : text[(dash + 1)..].Trim());
    }

    private static string Clean(string html) =>
        WhitespaceRegex().Replace(WebUtility.HtmlDecode(TagRegex().Replace(FootnoteRegex().Replace(html, ""), "")).Replace('\u00a0', ' '), " ").Trim();

    [GeneratedRegex(@"currentthrough:(\d{8})")]
    private static partial Regex CurrentThroughRegex();

    [GeneratedRegex(@"expcite:TITLE (\d+)")]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"<!-- field-(?<field>start|end):statute -->|<(?<tag>h3|h4|p) class=""(?<class>[^""]+)"">(?<body>.*?)</\k<tag>>", RegexOptions.Singleline)]
    private static partial Regex BlockRegex();

    [GeneratedRegex(@"^§+\s*([0-9A-Za-z\-–]+(?:, [0-9A-Za-z]+)*)\.\s*(.*)$", RegexOptions.Singleline)]
    private static partial Regex SectionHeadRegex();

    [GeneratedRegex(@"^(?:to \([0-9A-Za-z]+\) )?\[?(Repealed|Omitted|Transferred|Reserved)\b(\.|\]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GoneRegex();

    [GeneratedRegex(@"^(?:\(([a-z]{1,5}|[A-Z]{1,5}|\d{1,3}[A-Z]?)\)\s*)+")]
    private static partial Regex MarkersRegex();

    [GeneratedRegex(@"-(\d)em$")]
    private static partial Regex IndentRegex();

    [GeneratedRegex(@"^[ivxlc]+$", RegexOptions.IgnoreCase)]
    private static partial Regex RomanRegex();

    [GeneratedRegex(@"<sup>.*?</sup>", RegexOptions.Singleline)]
    private static partial Regex FootnoteRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
