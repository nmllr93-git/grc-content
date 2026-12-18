using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads a crosswalk from an OLIR workbook (NIST's National Online Informative References format):
/// the first sheet has one row per pair, with the "from" and "to" ids in columns named in
/// crosswalk.yaml. Rows without a "to" id (functions and categories listed for context) are skipped.
/// The version is the workbook's last-modified date.
/// </summary>
public sealed class OlirXlsxLoader(IFetcher fetcher, string? localFile = null) : ICrosswalkLoader
{
    /// <summary>
    /// Downloads the workbook, or reads <c>localFile</c> when given (sync --only {id} --file {path}, for
    /// when the publisher's site is down; the file must be the publisher's own download).
    /// </summary>
    public async Task<CrosswalkSet> LoadAsync(CrosswalkManifest crosswalk, CancellationToken ct = default)
    {
        var spec = crosswalk.Loader ?? throw new InvalidDataException($"{crosswalk.Id}: no loader.");
        var url = spec.Url ?? throw new InvalidDataException($"{crosswalk.Id}: olir-xlsx loader needs url.");
        var bytes = localFile is null ? await fetcher.GetBytesAsync(url, ct) : await File.ReadAllBytesAsync(localFile, ct);
        return Parse(crosswalk, bytes, url, DateTimeOffset.UtcNow);
    }

    public static CrosswalkSet Parse(CrosswalkManifest crosswalk, byte[] workbook, string url, DateTimeOffset retrievedAt)
    {
        var spec = crosswalk.Loader!;
        var (rows, modified) = Xlsx.ReadFirstSheet(workbook);
        if (rows.Count == 0) throw new InvalidDataException($"{crosswalk.Id}: the workbook is empty.");

        var header = rows[0].Select(h => Clean(h)).ToList();
        int Column(string? name, bool required)
        {
            if (name is null) return required ? throw new InvalidDataException($"{crosswalk.Id}: loader needs from-column and to-column.") : -1;
            var i = header.FindIndex(h => string.Equals(h, Clean(name), StringComparison.OrdinalIgnoreCase));
            if (i < 0 && required) throw new InvalidDataException($"{crosswalk.Id}: column '{name}' not found (columns: {string.Join(", ", header)}).");
            return i;
        }
        int from = Column(spec.FromColumn, true), to = Column(spec.ToColumn, true), rel = Column(spec.RelationshipColumn, false);
        var fallback = spec.DefaultRelationship ?? "related";

        var links = new List<CrosswalkLink>();
        var seen = new HashSet<(string, string)>();
        foreach (var row in rows.Skip(1))
        {
            string Cell(int i) => i >= 0 && i < row.Count ? row[i].Trim() : "";
            if (Cell(from).Length == 0 || Cell(to).Length == 0) continue;
            var f = CitationIds.Normalize(Cell(from), spec.FromIds);
            var t = CitationIds.Normalize(Cell(to), spec.ToIds);
            if (!seen.Add((f, t))) continue;
            var relationship = rel >= 0 && Cell(rel).Length > 0 ? Relationship(Cell(rel)) : fallback;
            links.Add(new CrosswalkLink { From = f, To = t, Relationship = relationship });
        }

        return new CrosswalkSet
        {
            Crosswalk = crosswalk.Id,
            Version = (modified ?? retrievedAt).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            From = crosswalk.From,
            To = crosswalk.To,
            Upstream = new Upstream { Url = url, Sha256 = Hashing.Sha256(workbook), RetrievedAt = retrievedAt },
            Links = links,
        };
    }

    /// <summary>OLIR writes "subset of", "intersects with"...; we store the hyphenated form.</summary>
    private static string Relationship(string value)
    {
        var v = value.Trim().ToLowerInvariant().Replace(' ', '-');
        return CrosswalkManifest.Relationships.Contains(v) ? v : throw new InvalidDataException($"Unknown relationship '{value}'.");
    }

    private static string Clean(string s) => string.Join(' ', s.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Just enough of the xlsx format to read the first sheet's cell text (no extra package needed).</summary>
public static class Xlsx
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Terms = "http://purl.org/dc/terms/";
    private const long MaxPartBytes = 50L * 1024 * 1024;

    public static (List<List<string>> Rows, DateTimeOffset? Modified) ReadFirstSheet(byte[] workbook)
    {
        using var zip = new ZipArchive(new MemoryStream(workbook), ZipArchiveMode.Read);
        var shared = Load(zip, "xl/sharedStrings.xml")?.Root?.Elements(Main + "si")
            .Select(si => string.Concat(si.Descendants(Main + "t").Select(t => t.Value))).ToList() ?? [];

        var book = Load(zip, "xl/workbook.xml") ?? throw new InvalidDataException("Not an xlsx workbook (xl/workbook.xml missing).");
        var firstSheet = book.Root?.Element(Main + "sheets")?.Elements(Main + "sheet").FirstOrDefault()
            ?? throw new InvalidDataException("The workbook has no sheets.");
        var relId = (string?)firstSheet.Attribute(Rel + "id");
        var target = Load(zip, "xl/_rels/workbook.xml.rels")?.Root?.Elements(PkgRel + "Relationship")
            .FirstOrDefault(r => (string?)r.Attribute("Id") == relId)?.Attribute("Target")?.Value ?? "worksheets/sheet1.xml";
        var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
        var sheet = Load(zip, path) ?? throw new InvalidDataException($"Sheet {path} is missing.");

        var rows = new List<List<string>>();
        foreach (var row in sheet.Descendants(Main + "row"))
        {
            var cells = new List<string>();
            foreach (var c in row.Elements(Main + "c"))
            {
                var col = ColumnIndex((string?)c.Attribute("r"));
                while (col >= 0 && cells.Count < col) cells.Add("");
                var type = (string?)c.Attribute("t");
                var v = c.Element(Main + "v")?.Value ?? "";
                cells.Add(type switch
                {
                    "s" when int.TryParse(v, out var i) && i >= 0 && i < shared.Count => shared[i],
                    "inlineStr" => string.Concat(c.Descendants(Main + "t").Select(t => t.Value)),
                    _ => v,
                });
            }
            rows.Add(cells);
        }

        DateTimeOffset? modified = null;
        if (Load(zip, "docProps/core.xml")?.Root?.Element(Terms + "modified")?.Value is { } m
            && DateTimeOffset.TryParse(m, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            modified = parsed;
        return (rows, modified);
    }

    /// <summary>"C12" is column 2 (zero-based); no reference means "next column".</summary>
    private static int ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return -1;
        var n = 0;
        foreach (var ch in reference)
        {
            if (!char.IsAsciiLetter(ch)) break;
            n = n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return n - 1;
    }

    private static XDocument? Load(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        if (entry is null) return null;
        if (entry.Length > MaxPartBytes) throw new InvalidDataException($"{name} is too large.");
        using var stream = entry.Open();
        // No DTDs, no external entities.
        using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }
}
