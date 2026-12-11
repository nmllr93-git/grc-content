using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Grc.ContentSync;

/// <summary>
/// One loaded version of a source, flattened to a list of citations.
/// This is the file the product imports into the Citations app.
/// </summary>
public sealed class CitationSet
{
    public required string Source { get; init; }
    /// <summary>Version folder name: the upstream effective or last-modified date (yyyy-MM-dd).</summary>
    public required string Version { get; init; }
    /// <summary>Edition named by the publisher, e.g. "2.0" or "Rev 5.2.0". Empty for regulations.</summary>
    public string? Edition { get; init; }
    public required Upstream Upstream { get; init; }
    public required List<Citation> Items { get; init; }

    /// <summary>Hash of the items only, so a re-download of identical text is not a change.</summary>
    [JsonIgnore]
    public string ContentHash => Hashing.Sha256(Json.Serialize(Items));
}

public sealed class Upstream
{
    public required string Url { get; init; }
    public required string Sha256 { get; init; }
    public required DateTimeOffset RetrievedAt { get; init; }
    /// <summary>Publisher's own version or date string, kept for audit.</summary>
    public string? PublisherVersion { get; init; }
}

public sealed class Citation
{
    /// <summary>Stable ID that survives new versions, e.g. "ac-2.1" or "12 CFR 748.1(b)".</summary>
    public required string Id { get; init; }
    public string? Parent { get; init; }
    /// <summary>What level this is in the source: function, category, control, part, section, paragraph...</summary>
    public required string Kind { get; init; }
    /// <summary>The label people cite, e.g. "AC-2(1)" or "12 CFR 748.1(b)".</summary>
    public required string Label { get; init; }
    public string? Title { get; init; }
    /// <summary>Official text. Always null for reference-level sources.</summary>
    public string? Text { get; set; }
    public string? Guidance { get; set; }
    public required int Order { get; init; }
    public SortedDictionary<string, string>? Props { get; set; }
    /// <summary>
    /// Set only in release files, never in versions/ (it is our editorial call, not upstream text).
    /// True when controls, policies and questions may map to this citation.
    /// </summary>
    public bool? Mappable { get; set; }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Keep §, quotes and dashes readable in diffs.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options) + "\n";

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("Empty JSON document.");
}

public static class Hashing
{
    public static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
