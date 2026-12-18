namespace Grc.ContentSync.Loaders;

public interface ILoader
{
    /// <summary>Fetches the current upstream text and returns it as a citation set (not yet written).</summary>
    Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default);
}

public interface ICrosswalkLoader
{
    /// <summary>Fetches the publisher's current mapping and returns it as a link set (not yet written).</summary>
    Task<CrosswalkSet> LoadAsync(CrosswalkManifest crosswalk, CancellationToken ct = default);
}
