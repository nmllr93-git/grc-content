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
        // eCFR's full-text endpoint refuses (406) requests that don't accept compressed responses.
        var handler = new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        // Generic client name: no customer or user details go to upstream services.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("grc-content-sync/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json, application/xml;q=0.9, text/xml;q=0.9, */*;q=0.8");
    }

    public async Task<byte[]> GetBytesAsync(string url, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                var body = await resp.Content.ReadAsByteArrayAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var snippet = System.Text.Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 200)).ReplaceLineEndings(" ");
                    throw new HttpRequestException($"{(int)resp.StatusCode} {resp.ReasonPhrase} from {url}: {snippet}", null, resp.StatusCode);
                }
                // Bot checks (EUR-Lex answers 202 with an empty page) must never pass as a successful load.
                if (resp.StatusCode == System.Net.HttpStatusCode.Accepted || body.Length == 0)
                    throw new HttpRequestException($"{(int)resp.StatusCode} with {(body.Length == 0 ? "an empty body" : "a holding page")} from {url} (bot check or not ready); treated as a failure.", null, null);
                return body;
            }
            catch (HttpRequestException ex) when (attempt < 4 && ex.StatusCode is null or >= System.Net.HttpStatusCode.InternalServerError or System.Net.HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct);
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
