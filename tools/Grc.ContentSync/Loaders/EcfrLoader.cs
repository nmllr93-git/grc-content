using System.Text.Json;

namespace Grc.ContentSync.Loaders;

/// <summary>
/// Loads one CFR part, subpart or appendix from the eCFR versioner API (no API key needed).
/// The version is the date of the latest amendment to that scope, so an unchanged rule
/// always maps to the same folder.
/// </summary>
public sealed class EcfrLoader(IFetcher fetcher, string baseUrl = "https://www.ecfr.gov") : ILoader
{
    public async Task<CitationSet> LoadAsync(SourceManifest source, CancellationToken ct = default)
    {
        var spec = source.Loader ?? throw new InvalidDataException($"{source.Id}: loader is required.");
        if (spec.Title is null || string.IsNullOrWhiteSpace(spec.Part))
            throw new InvalidDataException($"{source.Id}: ecfr loader needs title and part.");

        var scope = $"part={Uri.EscapeDataString(spec.Part)}";
        if (!string.IsNullOrWhiteSpace(spec.Subpart)) scope += $"&subpart={Uri.EscapeDataString(spec.Subpart)}";
        if (!string.IsNullOrWhiteSpace(spec.Appendix)) scope += $"&appendix={Uri.EscapeDataString(spec.Appendix)}";
        if (!string.IsNullOrWhiteSpace(spec.Section)) scope += $"&section={Uri.EscapeDataString(spec.Section)}";

        // How current the eCFR is for this title.
        using var titles = JsonDocument.Parse(await fetcher.GetBytesAsync($"{baseUrl}/api/versioner/v1/titles.json", ct));
        var upToDate = titles.RootElement.GetProperty("titles").EnumerateArray()
            .First(t => t.GetProperty("number").GetInt32() == spec.Title)
            .GetProperty("up_to_date_as_of").GetString()!;

        // When this scope last changed. Amendments dated in the future (not yet in force) are ignored.
        using var versions = JsonDocument.Parse(await fetcher.GetBytesAsync(
            $"{baseUrl}/api/versioner/v1/versions/title-{spec.Title}.json?{scope}", ct));
        var latest = versions.RootElement.GetProperty("content_versions").EnumerateArray()
            .Select(v => v.GetProperty("date").GetString()!)
            .Where(d => string.CompareOrdinal(d, upToDate) <= 0)
            .DefaultIfEmpty(upToDate)
            .Max(StringComparer.Ordinal)!;

        // Fetch the text as of today's eCFR date: it is the same text as on the last amendment date,
        // and point-in-time text only goes back to January 2017, so older dates return 404.
        var url = $"{baseUrl}/api/versioner/v1/full/{upToDate}/title-{spec.Title}.xml?{scope}";
        var bytes = await fetcher.GetBytesAsync(url, ct);

        return new CitationSet
        {
            Source = source.Id,
            Version = latest,
            Edition = source.Edition,
            Upstream = new Upstream
            {
                Url = url,
                Sha256 = Hashing.Sha256(bytes),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublisherVersion = $"eCFR up to date as of {upToDate}",
            },
            Items = EcfrParser.Parse(System.Text.Encoding.UTF8.GetString(bytes)),
        };
    }
}
