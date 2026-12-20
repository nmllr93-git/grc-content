using System.Text.Json;
using System.Text.RegularExpressions;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Reads a NIST Cybersecurity and Privacy Reference Tool (CPRT) export: a flat list of elements
/// (requirement, discussion, task, outcome...) and "projection" relationships from parent to child.
/// Used by the manual loader's text-from option to fill curated items with NIST's public-domain text.
/// </summary>
public sealed partial class CprtText
{
    private readonly Dictionary<string, (string Type, string Text)> _elements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _children = new(StringComparer.Ordinal);

    public CprtText(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("response", out var response) || !response.TryGetProperty("elements", out var root)
            || !root.TryGetProperty("elements", out var elements))
        {
            throw new InvalidDataException("CPRT export has no elements (the framework id may be wrong).");
        }
        foreach (var e in elements.EnumerateArray())
        {
            var id = e.GetProperty("element_identifier").GetString() ?? "";
            var type = e.GetProperty("element_type").GetString() ?? "";
            var text = e.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            // Ids are unique within one export; "sort" helper rows can reuse an id, so the first real element wins.
            if (id.Length > 0 && (type != "sort" || !_elements.ContainsKey(id))) _elements.TryAdd(id, (type, Clean(text)));
        }
        if (root.TryGetProperty("relationships", out var relationships))
        {
            foreach (var r in relationships.EnumerateArray())
            {
                if (r.GetProperty("relationship_identifier").GetString() != "projection") continue;
                var from = r.GetProperty("source_element_identifier").GetString() ?? "";
                var to = r.GetProperty("dest_element_identifier").GetString() ?? "";
                if (!_children.TryGetValue(from, out var list)) _children[from] = list = [];
                list.Add(to);
            }
        }
    }

    public int Count => _elements.Count;

    /// <summary>The element's own text, or null when the export has no such element (or it has no text).</summary>
    public string? Text(string id) => _elements.TryGetValue(id, out var e) && e.Text.Length > 0 ? e.Text : null;

    /// <summary>Texts of the element's children of one type, in the export's relationship order.</summary>
    public IReadOnlyList<string> Children(string id, string type) =>
        _children.TryGetValue(id, out var list)
            ? list.Where(c => _elements.TryGetValue(c, out var e) && e.Type == type && e.Text.Length > 0).Select(c => _elements[c].Text).ToList()
            : [];

    /// <summary>CPRT text keeps the PDF's line-break spacing: runs of spaces become one, lines are trimmed.</summary>
    internal static string Clean(string text) =>
        string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(l => Spaces().Replace(l, " ").Trim())).Trim();

    [GeneratedRegex(@"[ \t\u00A0]{2,}")]
    private static partial Regex Spaces();
}
