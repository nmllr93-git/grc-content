using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Turns eCFR XML (a part, subpart, section or appendix) into citations:
/// part → subpart → section → paragraph (a)(1)(i)..., and appendix → heading → outline item.
/// </summary>
public static partial class EcfrParser
{
    private static readonly MarkerType[] SectionLevels =
        [MarkerType.Lower, MarkerType.Digit, MarkerType.Roman, MarkerType.Upper, MarkerType.Digit, MarkerType.Roman];

    // Elements that are metadata about a division, not its text.
    private static readonly HashSet<string> Skip = ["HEAD", "CITA", "AUTH", "SOURCE", "EDNOTE", "APPRO", "SECAUTH", "FTNT", "EFFDNOT", "CROSSREF", "XREF"];

    public static List<Citation> Parse(string xml)
    {
        var root = XDocument.Parse(xml, LoadOptions.None).Root ?? throw new InvalidDataException("Empty eCFR document.");
        var ctx = new Context();
        Division(root, null, ctx);
        return ctx.Items;
    }

    private sealed class Context
    {
        public List<Citation> Items { get; } = [];
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

        public bool Has(string id) => _ids.Contains(id);

        public Citation Add(string id, string? parent, string kind, string label, string? title, string? text)
        {
            var unique = id;
            for (var n = 2; !_ids.Add(unique); n++) unique = $"{id} #{n}";
            var c = new Citation { Id = unique, Parent = parent, Kind = kind, Label = label, Title = title, Text = text, Order = Items.Count + 1 };
            Items.Add(c);
            return c;
        }
    }

    private static void Division(XElement div, string? parent, Context ctx)
    {
        var type = (string?)div.Attribute("TYPE");
        var citation = CitationOf(div);
        var head = Clean(div.Element("HEAD")?.Value);

        switch (div.Name.LocalName, type)
        {
            case ("DIV5", "PART"):
            case ("DIV6", "SUBPART"):
            {
                var id = citation ?? head ?? "part";
                // Undesignated subparts get generated names ("Subpart ECFRe106e84e67e2bc9"); use the heading instead.
                if ((string?)div.Attribute("N") is { } subN && subN.StartsWith("ECFR", StringComparison.Ordinal) && citation is not null && citation.Contains(" Subpart ", StringComparison.Ordinal) && head is not null)
                    id = $"{citation[..citation.IndexOf(" Subpart ", StringComparison.Ordinal)]}, {BeforeDash(head)}";
                var item = ctx.Add(id, parent, type!.ToLowerInvariant(), id, AfterDash(head), null);
                AddNotes(div, item);
                foreach (var child in div.Elements()) if (IsDiv(child)) Division(child, item.Id, ctx);
                break;
            }
            case ("DIV8", "SECTION"):
                Section(div, parent, citation ?? head ?? "section", head, ctx);
                break;
            case ("DIV9", "APPENDIX"):
                Appendix(div, parent, head, ctx);
                break;
            default:
                // Subject groups and other wrappers: keep their children, skip the wrapper.
                foreach (var child in div.Elements()) if (IsDiv(child)) Division(child, parent, ctx);
                break;
        }
    }

    private static void Section(XElement div, string? parent, string id, string? head, Context ctx)
    {
        // "§ 748.1 Filing of reports." → title "Filing of reports"
        var title = head is null ? null : SectionHeadRegex().Replace(head, "").TrimEnd('.');
        var section = ctx.Add(id, parent, "section", id, title, null);
        AddNotes(div, section);

        // Paragraph numbering normally runs through the whole section. Definitions break that:
        // "Business associate: (1) ... (2) ..." restarts at (1) under each term, so each defined
        // term opens its own numbering scope until a paragraph continues the outer numbering.
        var outer = new Scope(id, section, new MarkerStack(SectionLevels));
        var scope = outer;
        Citation current = section, outerCurrent = section;
        var intro = new List<string>();

        // Contract clauses (DFARS, FAR) print the clause itself inside <EXTRACT> after "use the following
        // clause:"; its paragraphs are the section's paragraphs. Other extracts (sample notices and forms)
        // stay quoted text. "(End of clause)" closes the extract and is not text of the last paragraph.
        var elements = div.Elements().SelectMany(e => IsClauseExtract(e) ? e.Elements() : [e]);
        foreach (var el in elements)
        {
            if (Skip.Contains(el.Name.LocalName) || IsDiv(el)) continue;
            var (text, italics) = TextOf(el);
            if (text.Length == 0 || EndOfClauseRegex().IsMatch(text)) continue;
            var isParagraph = el.Name.LocalName is "P" or "FP";

            var m = ParagraphMarkerRegex().Match(text);
            if (m.Success && isParagraph)
            {
                if (scope != outer && !scope.Stack.Accepts(m.Groups[1].Captures[0].Value)) scope = outer;

                // One <P> can open several levels: "(1) <I>Reportable cyber incident.</I> (i) A reportable..."
                // or "(2) <I>Filing procedures</I>—(i) <I>Timing.</I> A credit union must...".
                var body = text;
                while (m.Success)
                {
                    var markers = m.Groups[1].Captures;
                    for (var k = 0; k < markers.Count; k++)
                    {
                        var opened = scope.Stack.Push(markers[k].Value);
                        // "(c)(1) text": (c) has no text of its own but must exist as (1)'s parent.
                        if (k < markers.Count - 1) EnsureParagraph(ctx, scope, opened);
                    }
                    var path = scope.Stack.Path;
                    var (ptitle, rest) = SplitTitle(body[m.Length..].Trim(), italics);
                    var pid = scope.IdOf(path);
                    var pparent = path.Count == 1 ? scope.Root.Id : scope.IdOf(path.Take(path.Count - 1));
                    if (!ctx.Has(pparent)) pparent = scope.Root.Id;

                    m = ParagraphMarkerRegex().Match(rest);
                    var ownText = m.Success ? null : rest;
                    current = ctx.Add(pid, pparent, "paragraph", pid, ptitle, string.IsNullOrEmpty(ownText) ? null : ownText);
                    if (scope == outer) outerCurrent = current;
                    body = rest;
                }
            }
            else if (isParagraph && DefinedTerm(text, italics) is { } term)
            {
                // "<I>Compromise</I> means..." or "<I>Business associate:</I> (1) Except as..."
                var rest = text[term.Length..].Trim();
                var name = term.Trim().TrimEnd(':', '.', '—', ',').Trim();
                var did = $"{outerCurrent.Id} \"{name}\"";
                var inline = ParagraphMarkerRegex().Match(rest);
                var defText = term.TrimEnd().EndsWith(':') || term.TrimEnd().EndsWith('.') ? rest : text; // keep "X means..." readable
                current = ctx.Add(did, outerCurrent.Id, "definition", did, name, inline.Success || rest.Length == 0 ? null : defText);
                scope = new Scope(current.Id, current, new MarkerStack(SectionLevels));
                if (inline.Success)
                {
                    foreach (Capture marker in inline.Groups[1].Captures) scope.Stack.Push(marker.Value);
                    var path = scope.Stack.Path;
                    var pid = scope.IdOf(path);
                    var after = rest[inline.Length..].Trim();
                    current = ctx.Add(pid, current.Id, "paragraph", pid, null, after.Length > 0 ? after : null);
                }
            }
            else if (current == section)
            {
                intro.Add(text);
            }
            else
            {
                current.Text = current.Text is null ? text : current.Text + "\n" + text;
            }
        }
        if (intro.Count > 0) section.Text = string.Join("\n", intro);
    }

    private sealed record Scope(string Prefix, Citation Root, MarkerStack Stack)
    {
        public string IdOf(IEnumerable<string> path) => Prefix + string.Concat(path.Select(p => $"({p})"));
    }

    private static readonly string[] DefinitionVerbs =
        ["means", "mean ", "has the", "have the", "includes", "include ", "refers", "shall mean", "is defined", "—", ":", "(", ","];

    /// <summary>The italic term that opens a definition paragraph, or null if this is not one.</summary>
    private static string? DefinedTerm(string text, List<string> italics)
    {
        if (italics.Count == 0) return null;
        var term = italics[0];
        if (term.Length is < 2 or > 120 || !text.StartsWith(term, StringComparison.Ordinal)) return null;
        var rest = text[term.Length..].TrimStart();
        return term.EndsWith(':') || term.EndsWith('.') || DefinitionVerbs.Any(v => rest.StartsWith(v, StringComparison.Ordinal)) ? term : null;
    }

    private static void EnsureParagraph(Context ctx, Scope scope, IReadOnlyList<string> path)
    {
        var pid = scope.IdOf(path);
        if (ctx.Has(pid)) return;
        var parent = path.Count == 1 ? scope.Root.Id : scope.IdOf(path.Take(path.Count - 1));
        ctx.Add(pid, ctx.Has(parent) ? parent : scope.Root.Id, "paragraph", pid, null, null);
    }

    private static void Appendix(XElement div, string? parent, string? head, Context ctx)
    {
        if (InterpretationsRegex().Match((string?)div.Attribute("N") ?? "") is { Success: true } interp)
        {
            Interpretations(div, parent, head, interp.Groups[1].Value, ctx);
            return;
        }
        // N="Appendix A to Part 748" → id "12 CFR Part 748, Appendix A"
        var n = (string?)div.Attribute("N") ?? head ?? "Appendix";
        var part = AppendixPartRegex().Match(n);
        var title = TitleNumber(div);
        var id = part.Success ? $"{title} CFR Part {part.Groups[2].Value}, {part.Groups[1].Value}" : n;
        var appendix = ctx.Add(id, parent, "appendix", id, AfterDash(head), null);
        AddNotes(div, appendix);

        // Heading levels HD1..HD3 form the top of the outline; numbered paragraphs nest under the latest heading.
        var headings = new List<Citation>();
        var stack = new OutlineStack();
        Citation current = appendix, root = appendix;
        var inContents = false;

        foreach (var el in div.Elements())
        {
            var name = el.Name.LocalName;
            if (Skip.Contains(name) || IsDiv(el)) continue;
            var (text, italics) = TextOf(el);
            if (text.Length == 0) continue;

            if (name is "HD1" or "HD2" or "HD3")
            {
                var depth = name[2] - '1';
                if (text.Equals("Table of Contents", StringComparison.OrdinalIgnoreCase)) { inContents = true; continue; }
                inContents = false;
                // "Supplement A to Appendix B..." starts a second outline inside the appendix;
                // its own I, II, III... nest under it instead of clashing with the appendix's.
                var sm = SupplementRegex().Match(text);
                if (sm.Success)
                {
                    var sid = $"{id}, {sm.Groups[1].Value}";
                    current = root = ctx.Add(sid, appendix.Id, "supplement", sid, AfterDash(text), null);
                    headings.Clear();
                    stack.Clear();
                    continue;
                }
                while (headings.Count > depth) headings.RemoveAt(headings.Count - 1);
                var hm = HeadingMarkerRegex().Match(text);
                var key = hm.Success ? hm.Groups[1].Value : Slug(text);
                var hparent = headings.Count > 0 ? headings[^1] : root;
                var hid = hparent == root ? $"{root.Id}, {key}" : $"{hparent.Id}.{key}";
                current = ctx.Add(hid, hparent.Id, "heading", hid, hm.Success ? hm.Groups[2].Value.TrimEnd('.') : text, null);
                headings.Add(current);
                stack.Clear();
                continue;
            }
            if (inContents) continue;

            var anchor = headings.Count > 0 ? headings[^1] : root;
            var m = OutlineMarkerRegex().Match(text);
            if (m.Success && name is "P" or "FP")
            {
                string Join(IEnumerable<string> parts) => anchor == root ? $"{root.Id}, {string.Join(".", parts)}" : $"{anchor.Id}.{string.Join(".", parts)}";
                // "C. <I>Definitions.</I> 1. Except as..." opens C and C.1 in one paragraph.
                var body = text;
                var first = true;
                while (m.Success)
                {
                    var marker = m.Groups[1].Value;
                    if (!first && !OpensChild(stack, marker)) break;
                    stack.Push(marker);
                    var path = stack.Path;
                    var oid = Join(path);
                    var oparent = path.Count == 1 ? anchor.Id : Join(path.Take(path.Count - 1));
                    if (!ctx.Has(oparent)) oparent = anchor.Id;
                    var (otitle, rest) = SplitTitle(body[m.Length..].Trim(), italics);
                    var next = otitle is null ? Match.Empty : OutlineMarkerRegex().Match(rest);
                    current = ctx.Add(oid, oparent, "paragraph", oid, otitle, next.Success && OpensChild(stack, next.Groups[1].Value) || rest.Length == 0 ? null : rest);
                    body = rest;
                    m = next;
                    first = false;
                }
            }
            else
            {
                current.Text = current.Text is null ? text : current.Text + "\n" + text;
            }
        }
    }

    /// <summary>
    /// "Supplement I to Part 1026—Official Interpretations". Comments are cited the way examiners cite them:
    /// "comment 2(c)(1)(ii)-1", with sub-items "-1.i" and "-1.i.A". Headings name the regulation paragraph a
    /// comment interprets ("2(c) Adverse action." or "Paragraph 2(c)(1)(ii)."), and nest under each other.
    /// Interpretations explain the rules; they are not requirements, so they are never mappable.
    /// </summary>
    private static void Interpretations(XElement div, string? parent, string? head, string part, Context ctx)
    {
        var title = TitleNumber(div);
        var rootId = $"{title} CFR Part {part}, Supplement I";
        var root = ctx.Add(rootId, parent, "interpretation", rootId, AfterDash(head) ?? "Official Interpretations", null);
        AddNotes(div, root);

        // Open anchors, outermost first: (key, citation). A key is the cited paragraph, e.g. "2", "2(c)", "2(c)(1)(i)".
        var anchors = new List<(string Key, Citation Item)>();
        Citation current = root;
        var stack = new OutlineStack();

        Citation Anchor(string key, string? anchorTitle, bool isSection)
        {
            while (anchors.Count > 0 && !IsWithin(key, anchors[^1].Key)) anchors.RemoveAt(anchors.Count - 1);
            var p = anchors.Count > 0 ? anchors[^1].Item : root;
            var id = isSection ? $"{rootId}, Section {part}.{key}" : $"{rootId}, {key}";
            var item = ctx.Add(id, p.Id, "heading", isSection ? $"Section {part}.{key}" : key, anchorTitle, null);
            anchors.Add((key, item));
            stack.Clear();
            return item;
        }

        foreach (var el in div.Elements())
        {
            var name = el.Name.LocalName;
            if (Skip.Contains(name) || IsDiv(el)) continue;
            var (text, italics) = TextOf(el);
            if (text.Length == 0) continue;
            var isHeading = name is "HD1" or "HD2" or "HD3";
            var allItalic = name is "P" or "FP" && italics.Count > 0 && string.Concat(italics).Replace(" ", "") == text.Replace(" ", "");

            if (isHeading || allItalic)
            {
                var sec = InterpSectionRegex().Match(text);
                var anc = InterpAnchorRegex().Match(text);
                var app = InterpAppendixRegex().Match(text);
                if (sec.Success && sec.Groups[1].Value == part)
                {
                    anchors.Clear();
                    current = Anchor(sec.Groups[2].Value, AfterDash(text), true);
                    continue;
                }
                if (anc.Success)
                {
                    var rest = text[anc.Length..].Trim().TrimEnd('.');
                    current = Anchor(anc.Groups[1].Value, rest.Length == 0 ? null : rest, false);
                    continue;
                }
                if (app.Success)
                {
                    anchors.Clear();
                    current = Anchor($"app. {app.Groups[1].Value}", AfterDash(text), false);
                    continue;
                }
                if (isHeading)
                {
                    // "Introduction", "Subpart A—General": a plain heading that resets the anchors.
                    anchors.Clear();
                    var key = BeforeDash(text);
                    current = ctx.Add($"{rootId}, {key}", root.Id, "heading", key, AfterDash(text) == key ? null : AfterDash(text), null);
                    anchors.Add((key, current));
                    stack.Clear();
                    continue;
                }
            }

            var anchorKey = anchors.Count > 0 ? anchors[^1].Key : "Introduction";
            var anchorItem = anchors.Count > 0 ? anchors[^1].Item : root;
            var m = OutlineMarkerRegex().Match(text);
            if (m.Success && name is "P" or "FP")
            {
                string IdOf(IEnumerable<string> path) => $"{rootId}, comment {anchorKey}-{string.Join(".", path)}";
                var body = text;
                var first = true;
                while (m.Success)
                {
                    var marker = m.Groups[1].Value;
                    if (!first && !OpensChild(stack, marker)) break;
                    var path = stack.Push(marker);
                    var oid = IdOf(path);
                    var oparent = path.Count == 1 ? anchorItem.Id : IdOf(path.Take(path.Count - 1));
                    if (!ctx.Has(oparent)) oparent = anchorItem.Id;
                    var (otitle, rest) = SplitTitle(body[m.Length..].Trim(), italics);
                    var next = otitle is null ? Match.Empty : OutlineMarkerRegex().Match(rest);
                    current = ctx.Add(oid, oparent, "comment", $"{anchorKey}-{string.Join(".", path)}", otitle,
                        next.Success && OpensChild(stack, next.Groups[1].Value) || rest.Length == 0 ? null : rest);
                    body = rest;
                    m = next;
                    first = false;
                }
            }
            else
            {
                current.Text = current.Text is null ? text : current.Text + "\n" + text;
            }
        }
    }

    /// <summary>"2(c)(1)" is within "2(c)" and "2", but "20(a)" is not within "2".</summary>
    private static bool IsWithin(string key, string outer) =>
        key.StartsWith(outer, StringComparison.Ordinal) && (key.Length == outer.Length || key[outer.Length] == '(');

    /// <summary>True when the marker is the first item one level below the current one ("1." under "C.").</summary>
    private static bool OpensChild(OutlineStack stack, string marker)
    {
        var probe = stack.Clone();
        var before = probe.Path.Count;
        return probe.Push(marker).Count == before + 1 && marker is "1" or "a" or "A" or "i";
    }

    private static void AddNotes(XElement div, Citation item)
    {
        var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Put(string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) props[key] = value; }

        Put("authority", Clean(div.Element("AUTH")?.Elements("PSPACE").FirstOrDefault()?.Value));
        Put("source-note", Clean(div.Element("SOURCE")?.Elements("PSPACE").FirstOrDefault()?.Value)
                           ?? Clean(div.Element("CITA")?.Value)?.Trim('[', ']'));
        var footnotes = div.Elements("FTNT").Select(f => TextOf(f).Text).Where(t => t.Length > 0).ToList();
        if (footnotes.Count > 0) Put("footnotes", string.Join("\n", footnotes));
        if (props.Count > 0) item.Props = props;
    }

    /// <summary>Plain text of an element, with footnote markers dropped and tables flattened to rows.</summary>
    private static (string Text, List<string> Italics) TextOf(XElement el)
    {
        var sb = new StringBuilder();
        var italics = new List<string>();

        void Walk(XNode node)
        {
            switch (node)
            {
                case XText t:
                    sb.Append(t.Value);
                    break;
                case XElement e when e.Name.LocalName is "SU" or "FTREF":
                    break; // footnote reference numbers
                case XElement e when e.Name.LocalName == "ROW":
                    sb.Append('\n').Append(string.Join(" | ", e.Elements().Select(c => Clean(c.Value) ?? "")));
                    break;
                case XElement e:
                    if (e.Name.LocalName is "I" or "E" && Clean(e.Value) is { } it) italics.Add(it);
                    var block = e.Name.LocalName is "P" or "FP" or "HD1" or "HD2" or "HD3" && e != el;
                    if (block) sb.Append('\n');
                    foreach (var n in e.Nodes()) Walk(n);
                    break;
            }
        }

        foreach (var n in el.Nodes()) Walk(n);
        return (Clean(sb.ToString()) ?? "", italics);
    }

    /// <summary>
    /// "<I>Catastrophic act report.</I> Each credit union..." → title + text. An italic run counts as a
    /// paragraph heading when it opens the paragraph and ends with a period or an em dash follows it.
    /// </summary>
    private static (string? Title, string Text) SplitTitle(string body, List<string> italics)
    {
        foreach (var italic in italics)
        {
            if (italic.Length is < 2 or > 150 || !body.StartsWith(italic, StringComparison.Ordinal)) continue;
            var rest = body[italic.Length..].Trim();
            if (italic.EndsWith('.') || rest.StartsWith('—'))
                return (italic.TrimEnd('.'), rest.TrimStart('—').Trim());
        }
        return (null, body);
    }

    private static string? CitationOf(XElement div)
    {
        var meta = (string?)div.Attribute("hierarchy_metadata");
        if (meta is null) return null;
        // Some responses double-encode the JSON (&amp;quot;), so decode once more if needed.
        meta = meta.Replace("&quot;", "\"");
        try
        {
            using var doc = JsonDocument.Parse(meta);
            return doc.RootElement.TryGetProperty("citation", out var c) ? c.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string TitleNumber(XElement div)
    {
        var meta = (string?)div.Attribute("hierarchy_metadata") ?? "";
        var m = TitleRegex().Match(meta);
        return m.Success ? m.Groups[1].Value : "?";
    }

    private static bool IsDiv(XElement e) => e.Name.LocalName.StartsWith("DIV", StringComparison.Ordinal);

    private static string? AfterDash(string? head)
    {
        if (head is null) return null;
        var i = head.IndexOf('—');
        return (i >= 0 ? head[(i + 1)..] : head).Trim().TrimEnd('.');
    }

    private static string BeforeDash(string head)
    {
        var i = head.IndexOf('—');
        return (i >= 0 ? head[..i] : head).Trim();
    }

    internal static string? Clean(string? s)
    {
        if (s is null) return null;
        var lines = s.Split('\n').Select(l => WhitespaceRegex().Replace(l, " ").Trim()).Where(l => l.Length > 0);
        var joined = string.Join("\n", lines);
        return joined.Length == 0 ? null : joined;
    }

    private static string Slug(string s) => string.Concat(s.Where(char.IsLetterOrDigit).Take(24));

    // Captures each "(x)" at the start of a paragraph, e.g. "(c)(1) text" → c, 1.
    [GeneratedRegex(@"^(?:\(([a-z]{1,3}|[A-Z]{1,3}|\d{1,3}|[ivxlc]{1,7})\)\s*)+")]
    private static partial Regex ParagraphMarkerRegex();

    // "A. ", "1. ", "a. ", "iv. " at the start of an appendix paragraph.
    [GeneratedRegex(@"^([A-Z]|\d{1,3}|[a-z]|[ivx]{1,5})\.\s+")]
    private static partial Regex OutlineMarkerRegex();

    // "III. Development and Implementation..." or "A. Scope"
    [GeneratedRegex(@"^([IVXLC]+|[A-Z]|\d{1,3})\.\s+(.+)$")]
    private static partial Regex HeadingMarkerRegex();

    [GeneratedRegex(@"^§+\s*[\d.A-Za-z()-]+\s*")]
    private static partial Regex SectionHeadRegex();

    [GeneratedRegex(@"^(Appendix [A-Z0-9-]+) to Part ([\dA-Za-z]+)")]
    private static partial Regex AppendixPartRegex();

    [GeneratedRegex(@"^(Supplement [A-Z0-9]+) to Appendix")]
    private static partial Regex SupplementRegex();

    [GeneratedRegex(@"^Supplement I to Part (\d+[A-Za-z]?)$")]
    private static partial Regex InterpretationsRegex();

    // "Section 1026.2—Definitions" → part 1026, section 2
    [GeneratedRegex(@"^Section (\d+)\.(\d+[a-z]?)\b")]
    private static partial Regex InterpSectionRegex();

    // "2(c) Adverse action.", "Paragraph 2(c)(1)(ii).", "Paragraphs 5(b)(1) and (2)." → 2(c), 2(c)(1)(ii), 5(b)(1)
    [GeneratedRegex(@"^(?:Paragraphs?\s+)?(\d+[a-z]?(?:\([a-zA-Z0-9]{1,5}\))+)")]
    private static partial Regex InterpAnchorRegex();

    // "Appendix J—Annual Percentage Rate Computations" → J
    [GeneratedRegex(@"^Appendix ([A-Z0-9-]+)\b")]
    private static partial Regex InterpAppendixRegex();

    [GeneratedRegex(@"title-(\d+)")]
    private static partial Regex TitleRegex();

    private static bool IsClauseExtract(XElement e) =>
        e.Name.LocalName == "EXTRACT"
        && e.ElementsBeforeSelf().LastOrDefault(x => x.Name.LocalName is "P" or "FP") is { } lead
        && ClauseLeadInRegex().IsMatch(lead.Value);

    [GeneratedRegex(@"(use|insert) the following (clause|provision)", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseLeadInRegex();

    [GeneratedRegex(@"^\(End of (clause|provision)\)$")]
    private static partial Regex EndOfClauseRegex();

    [GeneratedRegex(@"[ \t\r\u00a0]+")]
    private static partial Regex WhitespaceRegex();
}
