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
}
