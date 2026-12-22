using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads a UK act or assimilated EU regulation from legislation.gov.uk's XML (loader type "uk-legislation",
/// url ".../data.xml"). Tree: chapter > section > article > paragraph > point > sub-point, then annexes, then recitals.
/// Ids follow the EUR-Lex loader's, e.g. "UK GDPR Art. 5(1)(a)", so the UK and EU texts can be compared side by side.
/// The version is the date the latest change shown took effect. Provisions the UK omitted (printed as rows of dots)
/// stay as entries marked withdrawn, so the numbering has no silent gaps. Crown copyright, Open Government Licence v3.0.
/// </summary>
public sealed partial class UkLegislationLoader(IFetcher fetcher) : ILoader
{
    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var url = source.Loader?.Url ?? throw new InvalidDataException($"{source.Id}: loader.url is required.");
        var bytes = await fetcher.GetBytesAsync(url, ct);
        var root = XDocument.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')).Root!;
        var version = (string?)root.Attribute("RestrictStartDate")
            ?? throw new InvalidDataException($"{source.Id}: no RestrictStartDate at {url} (layout changed?).");
        var items = Parse(root, source.Loader.CitePrefix ?? source.ShortName ?? source.Id);
        if (items.All(i => i.Kind != "article")) throw new InvalidDataException($"{source.Id}: no articles found at {url} (layout changed?).");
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
                PublisherVersion = $"legislation.gov.uk, changes in force on {version}",
            },
            Items = items,
        };
    }

    internal static List<Citation> Parse(XElement root, string prefix)
    {
        var w = new Writer(prefix);
        foreach (var body in Named(root, "EUBody")) Walk(body, null, w);
        foreach (var schedule in Named(root, "Schedule")) Annex(schedule, w);
        Recitals(root, w);
        return w.Items;
    }

    private static void Walk(XElement parent, string? parentId, Writer w)
    {
        foreach (var e in parent.Elements())
        {
            switch (e.Name.LocalName)
            {
                case "EUChapter" or "EUSection":
                {
                    var kind = e.Name.LocalName == "EUChapter" ? "chapter" : "section";
                    // "CHAPTER 8A" -> "Chapter 8A"; "Section 4A" keeps its chapter in the id.
                    var number = (Child(e, "Number") ?? "").Split(' ').Last();
                    var label = kind == "chapter" ? $"Chapter {number}" : $"Section {number}";
                    var id = kind == "chapter" ? $"{w.Prefix} {label}" : $"{parentId}, {label}";
                    Walk(e, w.Add(id, parentId, kind, label, Child(e, "Title"), null, false), w);
                    break;
                }
                case "P1group":
                    foreach (var p1 in e.Elements().Where(x => x.Name.LocalName == "P1")) Article(p1, Child(e, "Title"), parentId, w);
                    break;
                case "P1":
                    Article(e, null, parentId, w);
                    break;
            }
        }
    }

    private static void Article(XElement p1, string? title, string? parentId, Writer w)
    {
        var number = (Child(p1, "Pnumber") ?? "").Replace("Article", "", StringComparison.OrdinalIgnoreCase).Trim(' ', '.');
        var definitions = title?.Equals("Definitions", StringComparison.OrdinalIgnoreCase) == true;
        Provision(p1, $"{w.Prefix} Art. {number}", parentId, "article", title, definitions, w);
    }

    private static void Annex(XElement schedule, Writer w)
    {
        var number = (Child(schedule, "Number") ?? "").Split(' ').Last();
        var title = Child(schedule.Elements().FirstOrDefault(e => e.Name.LocalName == "TitleBlock") ?? schedule, "Title");
        var id = w.Add($"{w.Prefix} Annex {number}", null, "annex", $"Annex {number}", title, null, false);
        foreach (var p1 in Named(schedule, "P1"))
        {
            var heading = p1.Parent is { } g && g.Name.LocalName == "P1group" ? Child(g, "Title") : null;
            Provision(p1, $"{id}({(Child(p1, "Pnumber") ?? "").Trim(' ', '.')})", id, "paragraph", heading, false, w);
        }
    }

    /// <summary>One numbered provision (P1 to P5): its own text, then the numbered provisions and lists inside it.</summary>
    private static void Provision(XElement p, string id, string? parentId, string kind, string? title, bool definitions, Writer w)
    {
        var blocks = p.Elements().Where(e => e.Name.LocalName.EndsWith("para", StringComparison.Ordinal)).SelectMany(e => e.Elements()).ToList();
        var text = string.Join("\n", blocks.Where(b => b.Name.LocalName == "Text").Select(Clean).Where(t => t.Length > 0));
        var omitted = text.Length > 0 && OmittedRegex().IsMatch(text);
        var self = w.Add(id, parentId, kind, id[(w.Prefix.Length + 1)..], title, omitted || text.Length == 0 ? null : text, omitted);
        foreach (var b in blocks)
        {
            if (b.Name.LocalName is "P2" or "P3" or "P4" or "P5")
            {
                var childKind = definitions && b.Name.LocalName != "P2" ? "definition" : kind == "article" && b.Name.LocalName == "P2" ? "paragraph" : "point";
                Provision(b, $"{self}({(Child(b, "Pnumber") ?? "").Trim(' ', '.', '(', ')')})", self, childKind, null, definitions, w);
            }
            else if (b.Name.LocalName is "OrderedList" or "UnorderedList")
            {
                ListItems(b, self, definitions ? "definition" : "point", w);
            }
        }
    }

    private static void ListItems(XElement list, string parentId, string kind, Writer w)
    {
        var indent = 0;
        foreach (var li in list.Elements().Where(e => e.Name.LocalName == "ListItem"))
        {
            // Dashed items carry no number of their own; cite them as "indent 1", like the EUR-Lex loader.
            var number = ((string?)li.Attribute("NumberOverride"))?.Trim('(', ')', '.', ' ');
            var id = string.IsNullOrEmpty(number) || !char.IsLetterOrDigit(number[0]) ? $"{parentId}, indent {++indent}" : $"{parentId}({number})";
            var paras = li.Elements().SelectMany(e => e.Name.LocalName == "Para" ? e.Elements() : [e]).ToList();
            var text = string.Join("\n", paras.Where(e => e.Name.LocalName == "Text").Select(Clean).Where(t => t.Length > 0));
            var self = w.Add(id, parentId, kind, id[(w.Prefix.Length + 1)..], null, text.Length == 0 ? null : text, false);
            foreach (var nested in paras.Where(e => e.Name.LocalName is "OrderedList" or "UnorderedList")) ListItems(nested, self, kind, w);
        }
    }

    private static void Recitals(XElement root, Writer w)
    {
        var recitals = Named(root, "EUPreamble").SelectMany(p => Named(p, "Division")).ToList();
        if (recitals.Count == 0) return;
        var parent = w.Add($"{w.Prefix} Recitals", null, "recitals", "Recitals", "Recitals (preamble)", null, false);
        foreach (var r in recitals)
        {
            var number = (Child(r, "Number") ?? "").Trim('(', ')', ' ');
            var text = string.Join("\n", Named(r, "Text").Select(Clean).Where(t => t.Length > 0));
            w.Add($"{w.Prefix} Recital {number}", parent, "recital", $"Recital {number}", null, text.Length == 0 ? null : text, false);
        }
    }

    private static IEnumerable<XElement> Named(XElement e, string name) => e.Descendants().Where(d => d.Name.LocalName == name);

    private static string? Child(XElement e, string name) =>
        e.Elements().FirstOrDefault(c => c.Name.LocalName == name) is { } c && Clean(c) is { Length: > 0 } t ? t : null;

    private static string Clean(XElement e) => WhitespaceRegex().Replace(string.Concat(e.DescendantNodes().OfType<XText>().Select(t => t.Value)), " ").Trim();

    private sealed class Writer(string prefix)
    {
        public string Prefix => prefix;
        public List<Citation> Items { get; } = [];
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

        public string Add(string id, string? parent, string kind, string label, string? title, string? text, bool omitted)
        {
            var unique = id;
            for (var n = 2; !_ids.Add(unique); n++) unique = $"{id} #{n}";
            Items.Add(new Citation
            {
                Id = unique, Parent = parent, Kind = kind, Label = label, Title = title, Text = text, Order = Items.Count + 1,
                Props = omitted ? new SortedDictionary<string, string> { ["status"] = "withdrawn" } : null,
            });
            return unique;
        }
    }

    [GeneratedRegex(@"^[\s.…]+$")]
    private static partial Regex OmittedRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
