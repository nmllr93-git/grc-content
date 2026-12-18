using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Grc.ContentSync;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync.Tests;

public class CitationIdTests
{
    [Theory]
    [InlineData("AC-01", "ac-1")]
    [InlineData("PM-30(01)", "pm-30.1")]
    [InlineData("CP-02(08)", "cp-2.8")]
    [InlineData("SA-15(13)", "sa-15.13")]
    [InlineData(" PM-09\n", "pm-9")]
    [InlineData("PT", "pt")]
    public void Sp800_53_ids_become_oscal_ids(string raw, string expected) => Assert.Equal(expected, CitationIds.Normalize(raw, "sp800-53"));

    [Fact]
    public void As_is_keeps_the_id_and_bad_ids_are_refused()
    {
        Assert.Equal("PR.AA-01", CitationIds.Normalize(" PR.AA-01 ", "as-is"));
        Assert.Throws<InvalidDataException>(() => CitationIds.Normalize("Access control policy", "sp800-53"));
    }
}

public class OlirXlsxTests
{
    private static readonly CrosswalkManifest Manifest = new()
    {
        Id = "a__b", From = "a", To = "b", Name = "A to B", Publisher = "NIST", Distribution = "bundled", Status = "planned",
        Loader = new CrosswalkLoaderSpec
        {
            Type = "olir-xlsx", Url = "https://example.test/x.xlsx", FromColumn = "Focal Document Element", ToColumn = "Reference Document Element",
            RelationshipColumn = "Relationship", DefaultRelationship = "related", ToIds = "sp800-53",
        },
    };

    /// <summary>Builds a minimal workbook the way Excel stores it (shared strings, a sheet, core properties).</summary>
    internal static byte[] Workbook(string[] header, params string[][] rows)
    {
        var strings = new List<string>();
        int S(string v) { var i = strings.IndexOf(v); if (i < 0) { strings.Add(v); i = strings.Count - 1; } return i; }
        var sheet = new StringBuilder("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        var all = new[] { header }.Concat(rows).ToArray();
        for (var r = 0; r < all.Length; r++)
        {
            sheet.Append($"<row r=\"{r + 1}\">");
            for (var c = 0; c < all[r].Length; c++)
                if (all[r][c].Length > 0) sheet.Append($"<c r=\"{(char)('A' + c)}{r + 1}\" t=\"s\"><v>{S(all[r][c])}</v></c>");
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");
        var sst = "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                  string.Concat(strings.Select(s => $"<si><t xml:space=\"preserve\">{System.Security.SecurityElement.Escape(s)}</t></si>")) + "</sst>";
        var parts = new Dictionary<string, string>
        {
            ["xl/workbook.xml"] = "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Relationships\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>",
            ["xl/_rels/workbook.xml.rels"] = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\" Type=\"x\"/></Relationships>",
            ["xl/worksheets/sheet1.xml"] = sheet.ToString(),
            ["xl/sharedStrings.xml"] = sst,
            ["docProps/core.xml"] = "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dcterms=\"http://purl.org/dc/terms/\"><dcterms:modified>2025-09-25T16:53:34Z</dcterms:modified></cp:coreProperties>",
        };
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, xml) in parts)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(xml);
            }
        return ms.ToArray();
    }

    [Fact]
    public void Reads_pairs_skips_context_rows_and_duplicates_and_dates_the_version_from_the_workbook()
    {
        var bytes = Workbook(["Focal Document\nElement", "Description", "Reference Document\nElement", "Relationship"],
            ["GV", "Govern", "", ""],
            ["GV.OC-01", "Mission", "PM-11", ""],
            ["GV.OC-01", "Mission", "PM-11", ""],
            ["PR.AA-01", "Identities", "AC-02", "subset of"],
            ["GV.OC-04", "Critical", "CP-02(08)", ""]);
        var set = OlirXlsxLoader.Parse(Manifest, bytes, "https://example.test/x.xlsx", DateTimeOffset.UnixEpoch);

        Assert.Equal("2025-09-25", set.Version);
        Assert.Equal(["GV.OC-01 pm-11 related", "PR.AA-01 ac-2 subset-of", "GV.OC-04 cp-2.8 related"],
            set.Links.Select(l => $"{l.From} {l.To} {l.Relationship}"));
        Assert.Equal(Hashing.Sha256(bytes), set.Upstream.Sha256);
    }

    [Fact]
    public void A_missing_column_is_reported_by_name()
    {
        var bytes = Workbook(["Something else"], ["x"]);
        var ex = Assert.Throws<InvalidDataException>(() => OlirXlsxLoader.Parse(Manifest, bytes, "u", DateTimeOffset.UnixEpoch));
        Assert.Contains("Focal Document Element", ex.Message);
    }
}

public class CrosswalkValidationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "grc-content-xw-" + Guid.NewGuid().ToString("N"));
    private readonly ContentRepo _repo;

    public CrosswalkValidationTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sources"));
        Directory.CreateDirectory(Path.Combine(_root, "packs"));
        _repo = new ContentRepo(_root);
        Source("hub", "subcategory", "GV.OC-01", "PR.AA-01");
        Source("controls", "control", "ac-1", "ac-2");
        File.WriteAllText(Path.Combine(_root, "packs", "core.yaml"), "id: core\nname: Core\ndescription: test\nsources:\n  - hub\n  - controls\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Source(string id, string kind, params string[] citations)
    {
        var dir = Path.Combine(_root, "sources", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "source.yaml"),
            $"id: {id}\nname: {id}\nowner: Example\njurisdiction: US\ncontent-level: full\nstatus: active\nofficial-url: https://example.test/{id}\nmappable:\n  kinds: [{kind}]\n");
        _repo.Write(new CitationSet
        {
            Source = id, Version = "2026-01-01", Upstream = new Upstream { Url = "u", Sha256 = "x", RetrievedAt = DateTimeOffset.UnixEpoch },
            Items = citations.Select((c, i) => new Citation { Id = c, Kind = kind, Label = c, Text = "t", Order = i + 1 }).ToList(),
        }, "");
    }

    private CrosswalkManifest Crosswalk(string distribution, string status = "active")
    {
        var dir = Path.Combine(_root, "crosswalks", "hub__controls");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "crosswalk.yaml"),
            $"id: hub__controls\nname: Hub to controls\nfrom: hub\nto: controls\npublisher: NIST\nofficial-url: https://example.test/x\nlicense: public domain\n" +
            $"distribution: {distribution}\nstatus: {status}\nloader:\n  type: manual\n");
        return _repo.LoadCrosswalks().Single();
    }

    private void Links(params (string From, string To)[] links) => _repo.WriteCrosswalk(new CrosswalkSet
    {
        Crosswalk = "hub__controls", Version = "2026-02-01", From = "hub", To = "controls",
        Upstream = new Upstream { Url = "u", Sha256 = "x", RetrievedAt = DateTimeOffset.UnixEpoch },
        Links = links.Select(l => new CrosswalkLink { From = l.From, To = l.To, Relationship = "related" }).ToList(),
    }, "");

    [Fact]
    public void A_bundled_crosswalk_whose_links_exist_is_valid_and_ships_in_the_release()
    {
        Crosswalk("bundled");
        Links(("GV.OC-01", "ac-1"), ("PR.AA-01", "ac-2"));
        Assert.Empty(Validator.Run(_repo));

        var zip = ReleaseBuilder.Build(_repo, "2026.12.9", Path.Combine(_root, "dist"));
        using var archive = ZipFile.OpenRead(zip);
        Assert.NotNull(archive.GetEntry("crosswalks/hub__controls/links.json"));
        using var manifest = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
        var x = manifest.RootElement.GetProperty("crosswalks")[0];
        Assert.Equal(2, x.GetProperty("links").GetInt32());
        Assert.Equal("NIST", x.GetProperty("publisher").GetString());
        Assert.Contains(File.ReadAllLines(Path.Combine(_root, "dist", "grc-content-2026.12.9", "SHA256SUMS")), l => l.EndsWith("crosswalks/hub__controls/links.json"));
    }

    [Fact]
    public void Links_to_unknown_citations_are_reported()
    {
        Crosswalk("bundled");
        Links(("GV.OC-01", "ac-99"));
        Assert.Contains(Validator.Run(_repo), e => e.Contains("controls ac-99"));
    }

    [Fact]
    public void A_customer_import_crosswalk_may_not_carry_links_and_ships_as_a_pointer_only()
    {
        Crosswalk("customer-import");
        Assert.Empty(Validator.Run(_repo));
        var zip = ReleaseBuilder.Build(_repo, "2026.12.9", Path.Combine(_root, "dist"));
        using (var archive = ZipFile.OpenRead(zip))
        {
            Assert.DoesNotContain(archive.Entries, e => e.FullName.StartsWith("crosswalks/", StringComparison.Ordinal));
            using var manifest = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
            Assert.Equal("customer-import", manifest.RootElement.GetProperty("crosswalks")[0].GetProperty("distribution").GetString());
        }

        Links(("GV.OC-01", "ac-1"));
        Assert.Contains(Validator.Run(_repo), e => e.Contains("customer-import crosswalks must not have versions"));
    }

    [Fact]
    public async Task Sync_writes_a_new_version_only_when_links_change_and_activates_the_crosswalk()
    {
        Crosswalk("bundled", "planned");
        var yaml = Path.Combine(_root, "crosswalks", "hub__controls", "crosswalk.yaml");
        File.WriteAllText(yaml, File.ReadAllText(yaml).Replace("type: manual", "type: olir-xlsx\n  url: https://example.test/x.xlsx\n  from-column: From\n  to-column: To\n  to-ids: sp800-53"));
        var fetcher = new FakeFetcher(OlirXlsxTests.Workbook(["From", "To"], ["GV.OC-01", "AC-01"]));
        var log = new StringWriter();

        var (changed, failed, _) = await new Syncer(_repo, _ => null, log, _ => new OlirXlsxLoader(fetcher)).RunAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal((1, 0), (changed, failed));
        Assert.Equal("active", _repo.LoadCrosswalks().Single().Status);
        Assert.Equal(["2025-09-25"], _repo.CrosswalkVersions("hub__controls"));
        Assert.Empty(Validator.Run(_repo));

        (changed, _, _) = await new Syncer(_repo, _ => null, log, _ => new OlirXlsxLoader(fetcher)).RunAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(0, changed);
        Assert.Contains("no change", log.ToString());
    }

    private sealed class FakeFetcher(byte[] bytes) : IFetcher
    {
        public Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default) => Task.FromResult(bytes);
    }
}
