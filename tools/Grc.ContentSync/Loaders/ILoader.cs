namespace Grc.ContentSync.Loaders;

public interface ILoader
{
    /// <summary>Fetches the current upstream text and returns it as a citation set (not yet written).</summary>
    Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default);
}
