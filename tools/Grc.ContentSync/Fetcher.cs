namespace Grc.ContentSync;

/// <summary>Downloads upstream files. Kept behind an interface so tests never touch the network.</summary>
public interface IFetcher
{
    Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default);
}

public sealed class HttpFetcher : IFetcher, IDisposable
{
    private readonly HttpClient _http;

    public HttpFetcher()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        // Generic client name: no customer or user details go to upstream services.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("grc-content-sync/1.0");
    }

    public async Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsByteArrayAsync(ct);
            }
            catch (HttpRequestException) when (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct);
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
