using Grc.ContentSync;

namespace Grc.ContentSync.Tests;

public class DifferTests
{
    private static CitationSet Set(string version, params Citation[] items) => new()
    {
        Source = "s", Version = version, Items = [.. items],
        Upstream = new Upstream { Url = "u", Sha256 = "x", RetrievedAt = DateTimeOffset.UnixEpoch },
    };

    private static Citation C(string id, string text) => new() { Id = id, Kind = "section", Label = id, Text = text, Order = 1 };

    [Fact]
    public void Finds_added_changed_and_removed_by_id()
    {
        var diff = Differ.Compare(Set("1", C("a", "one"), C("b", "two")), Set("2", C("a", "one!"), C("c", "three")));
        Assert.Equal(["a"], diff.Changed.Select(c => c.Id));
        Assert.Equal("text", diff.Changed[0].What);
        Assert.Equal(["c"], diff.Added.Select(c => c.Id));
        Assert.Equal(["b"], diff.Removed.Select(c => c.Id));
    }

    [Fact]
    public void Same_items_hash_the_same_even_if_upstream_metadata_differs()
    {
        var a = Set("1", C("a", "one"));
        var b = Set("2", C("a", "one"));
        Assert.Equal(a.ContentHash, b.ContentHash);
        Assert.False(Differ.Compare(a, b).Any);
    }
}

public class ValidatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "grc-content-test-" + Guid.NewGuid().ToString("N"));

    public ValidatorTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sources"));
        Directory.CreateDirectory(Path.Combine(_root, "packs"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Source(string id, string level, string status = "planned", string? shortName = null)
    {
        var dir = Path.Combine(_root, "sources", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "source.yaml"),
            $"id: {id}\nname: Example {id}\n" + (shortName is null ? "" : $"short-name: \"{shortName}\"\n") + $"owner: Example body\njurisdiction: US\ncontent-level: {level}\nstatus: {status}\nofficial-url: https://example.test/{id}\n");
    }

    private void Pack(params string[] sources) =>
        File.WriteAllText(Path.Combine(_root, "packs", "core.yaml"), "id: core\nname: Core\ndescription: test\nsources:\n" + string.Concat(sources.Select(s => $"  - {s}\n")));

    [Fact]
    public void Valid_library_has_no_errors()
    {
        Source("one", "full");
        Pack("one");
        Assert.Empty(Validator.Run(new ContentRepo(_root)));
    }

    [Fact]
    public void Reference_sources_may_not_carry_official_text()
    {
        Source("iso", "reference", "active");
        Pack("iso");
        var repo = new ContentRepo(_root);
        repo.Write(new CitationSet
        {
            Source = "iso", Version = "2022-10-25",
            Upstream = new Upstream { Url = "manual", Sha256 = "x", RetrievedAt = DateTimeOffset.UnixEpoch },
            Items = [new Citation { Id = "A.5.1", Kind = "control", Label = "A.5.1", Text = "copied text", Order = 1 }],
        }, "");
        Assert.Contains(Validator.Run(repo), e => e.Contains("has official text"));
    }

    [Fact]
    public void Short_name_is_read_and_checked()
    {
        Source("one", "full", shortName: "EX 1");
        Source("two", "full", shortName: new string('x', 51));
        Pack("one", "two");
        var repo = new ContentRepo(_root);
        Assert.Equal("EX 1", repo.LoadSources().Single(s => s.Id == "one").ShortName);
        var errors = Validator.Run(repo);
        Assert.Single(errors);
        Assert.Contains("short-name", errors[0]);
    }

    [Fact]
    public void Mapping_levels_are_checked_on_the_latest_version_only()
    {
        Source("acet", "reference", "active");
        File.AppendAllText(Path.Combine(_root, "sources", "acet", "source.yaml"), "mappable:\n  kinds: [component]\n");
        Pack("acet");
        var repo = new ContentRepo(_root);
        CitationSet Version(string v, params string[] kinds) => new()
        {
            Source = "acet", Version = v,
            Upstream = new Upstream { Url = "manual", Sha256 = "x", RetrievedAt = DateTimeOffset.UnixEpoch },
            Items = [.. kinds.Select((k, i) => new Citation { Id = $"{k}-{i}", Kind = k, Label = k, Order = i + 1 })],
        };

        // An older version from before the source was deepened has domains only; that is history, not an error.
        repo.Write(Version("2026-12-13", "domain"), "");
        repo.Write(Version("2026-12-14", "domain", "component"), "");
        Assert.Empty(Validator.Run(repo));

        // The latest version must still contain something to map to.
        repo.Write(Version("2026-12-15", "domain"), "");
        Assert.Contains(Validator.Run(repo), e => e.Contains("2026-12-15") && e.Contains("no citation is mappable"));
    }

    [Fact]
    public void Unknown_pack_sources_and_orphan_sources_are_reported()
    {
        Source("one", "full");
        Pack("missing");
        var errors = Validator.Run(new ContentRepo(_root));
        Assert.Contains(errors, e => e.Contains("unknown source 'missing'"));
        Assert.Contains(errors, e => e.Contains("not in any pack"));
    }
}
