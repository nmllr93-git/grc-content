using Grc.ContentSync;
using Grc.ContentSync.Loaders;

namespace Grc.ContentSync.Tests;

public class ManualLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "grc-content-manual-" + Guid.NewGuid().ToString("N"));
    private readonly string _sourceDir;

    public ManualLoaderTests()
    {
        _sourceDir = Path.Combine(_root, "sources", "manual-one");
        Directory.CreateDirectory(_sourceDir);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private SourceManifest Source() => new()
    {
        Id = "manual-one", Folder = "manual-one", Name = "Manual One", Owner = "Example body",
        Jurisdiction = "US", ContentLevel = "reference", Status = "planned",
        OfficialUrl = "https://example.test/manual",
        Loader = new LoaderSpec { Type = "manual" },
        Mappable = new MappableSpec { Kinds = ["statute"] },
    };

    private void Manual(string json) => File.WriteAllText(Path.Combine(_sourceDir, "manual-citations.json"), json);

    [Fact]
    public async Task Loads_curated_items_with_the_file_version_and_position_order()
    {
        Manual("""
            { "version": "2026-12-12", "items": [
              { "id": "b", "kind": "statute", "label": "B Law", "title": "B", "order": 9 },
              { "id": "a", "kind": "statute", "label": "A Law", "title": "A", "order": 3 }
            ] }
            """);
        CitationSet set = await new ManualLoader(Path.Combine(_root, "sources")).LoadAsync(Source());
        Assert.Equal("manual-one", set.Source);
        Assert.Equal("2026-12-12", set.Version);
        Assert.Equal(["b", "a"], set.Items.Select(i => i.Id));
        Assert.Equal([1, 2], set.Items.Select(i => i.Order));
        Assert.Equal("https://example.test/manual", set.Upstream.Url);
        Assert.False(string.IsNullOrWhiteSpace(set.Upstream.Sha256));
    }

    [Fact]
    public async Task Missing_file_skips_a_planned_source_but_fails_an_active_one()
    {
        var loader = new ManualLoader(Path.Combine(_root, "sources"));
        var ex = await Assert.ThrowsAsync<ManualLoader.ManualNotCuratedException>(() => loader.LoadAsync(Source()));
        Assert.Equal("manual-one", ex.SourceId);
        SourceManifest active = Source();
        active.Status = "active";
        await Assert.ThrowsAsync<InvalidDataException>(() => loader.LoadAsync(active));
    }

    [Fact]
    public async Task Empty_manual_file_fails_loudly()
    {
        Manual("{ \"version\": \"2026-12-12\", \"items\": [] }");
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new ManualLoader(Path.Combine(_root, "sources")).LoadAsync(Source()));
    }

    [Fact]
    public async Task A_utf8_byte_order_mark_is_tolerated()
    {
        var json = "{ \"version\": \"2026-12-12\", \"items\": [ { \"id\": \"a\", \"kind\": \"statute\", \"label\": \"A Law\", \"order\": 1 } ] }";
        File.WriteAllBytes(Path.Combine(_sourceDir, "manual-citations.json"),
            [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(json)]);
        CitationSet set = await new ManualLoader(Path.Combine(_root, "sources")).LoadAsync(Source());
        Assert.Single(set.Items);
    }

    [Fact]
    public async Task Duplicate_ids_fail_loudly()
    {
        Manual("""
            { "version": "2026-12-12", "items": [
              { "id": "a", "kind": "statute", "label": "A Law", "order": 1 },
              { "id": "a", "kind": "statute", "label": "A Law Again", "order": 2 }
            ] }
            """);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => new ManualLoader(Path.Combine(_root, "sources")).LoadAsync(Source()));
        Assert.Contains("duplicate citation id 'a'", ex.Message);
    }

    // ---- text-from: NIST CPRT export (synthetic fixture in the export's shape) ----

    private const string Cprt = """
        { "response": { "requestType": 4, "elements": {
          "documents": [ { "doc_identifier": "X_1_0_0", "name": "Synthetic" } ],
          "elements": [
            { "doc_identifier": "X_1_0_0", "element_identifier": "S", "element_type": "step", "title": "STEP", "text": "Purpose of  the step." },
            { "doc_identifier": "X_1_0_0", "element_identifier": "S-1", "element_type": "task", "title": "TASK", "text": "Do  the synthetic\r\n   task." },
            { "doc_identifier": "X_1_0_0", "element_identifier": "S-1.OUT-1", "element_type": "outcome", "title": "", "text": "First outcome." },
            { "doc_identifier": "X_1_0_0", "element_identifier": "S-1.OUT-2", "element_type": "outcome", "title": "", "text": "Second outcome." },
            { "doc_identifier": "X_1_0_0", "element_identifier": "S-1.DISC-1", "element_type": "discussion", "title": "", "text": "Why it matters." },
            { "doc_identifier": "X_1_0_0", "element_identifier": "S-S-1", "element_type": "sort", "title": "", "text": "" } ],
          "relationships": [
            { "relationship_identifier": "projection", "source_element_identifier": "S", "dest_element_identifier": "S-1" },
            { "relationship_identifier": "projection", "source_element_identifier": "S-1", "dest_element_identifier": "S-1.OUT-1" },
            { "relationship_identifier": "projection", "source_element_identifier": "S-1", "dest_element_identifier": "S-1.OUT-2" },
            { "relationship_identifier": "projection", "source_element_identifier": "S-1", "dest_element_identifier": "S-1.DISC-1" } ] } } }
        """;

    private SourceManifest CprtSource(string kinds) => new()
    {
        Id = "manual-one", Folder = "manual-one", Name = "Manual One", Owner = "Example body",
        Jurisdiction = "US", ContentLevel = "full", Status = "active", OfficialUrl = "https://example.test/manual",
        Loader = new LoaderSpec
        {
            Type = "manual",
            TextFrom = [new TextFromSpec
            {
                Url = "https://example.test/cprt.json", Key = "code", Kinds = [.. kinds.Split(',')],
                Append = new() { ["outcome"] = "Outcomes" }, Guidance = ["discussion"],
            }],
        },
        Mappable = new MappableSpec { Kinds = ["task"] },
    };

    private sealed class OneFetcher(string body) : IFetcher
    {
        public Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default) =>
            Task.FromResult(System.Text.Encoding.UTF8.GetBytes(url == "https://example.test/cprt.json" ? body : throw new HttpRequestException(url)));
    }

    [Fact]
    public async Task Text_from_fills_text_outcomes_and_guidance_from_a_cprt_export()
    {
        Manual("""
            { "version": "2026-12-20", "items": [
              { "id": "step", "kind": "step", "label": "Step", "title": "Step", "order": 1, "props": { "cprt-id": "S" } },
              { "id": "s-1", "parent": "step", "kind": "task", "label": "S-1", "title": "Task in our words", "order": 2, "props": { "code": "S-1" } }
            ] }
            """);
        CitationSet set = await new ManualLoader(Path.Combine(_root, "sources"), new OneFetcher(Cprt)).LoadAsync(CprtSource("step,task"));
        Assert.Equal("Purpose of the step.", set.Items[0].Text);
        Assert.Equal("Do the synthetic\ntask.\n\nOutcomes:\n- First outcome.\n- Second outcome.", set.Items[1].Text);
        Assert.Equal("Why it matters.", set.Items[1].Guidance);
        Assert.Equal("Task in our words", set.Items[1].Title);
        Assert.Equal("https://example.test/cprt.json", set.Upstream.Url);
    }

    [Fact]
    public async Task Text_from_fails_when_a_listed_kind_finds_no_element()
    {
        Manual("""
            { "version": "2026-12-20", "items": [
              { "id": "s-9", "kind": "task", "label": "S-9", "title": "Renumbered upstream", "order": 1, "props": { "code": "S-9" } }
            ] }
            """);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => new ManualLoader(Path.Combine(_root, "sources"), new OneFetcher(Cprt)).LoadAsync(CprtSource("task")));
        Assert.Contains("S-9", ex.Message);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => new ManualLoader(Path.Combine(_root, "sources"), new OneFetcher("""{ "response": { "requestType": 4 } }""")).LoadAsync(CprtSource("task")));
    }
}
