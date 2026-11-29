using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CSharp.Explorer;

/// <summary>A package found on nuget.org.</summary>
public sealed record NuGetPackage(string Id, string Version, string Description, long Downloads, bool Verified, IReadOnlyList<string> Versions, string? Authors);

/// <summary>nuget.org's public API: search, and a package's versions.</summary>
public static class NuGetClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static string? _searchUrl;

    /// <summary>Searches nuget.org (relevance order, as the website does).</summary>
    public static async Task<IReadOnlyList<NuGetPackage>> SearchAsync(string query, bool prerelease, CancellationToken cancellationToken = default)
    {
        _searchUrl ??= await SearchServiceAsync(cancellationToken);
        var url = $"{_searchUrl}?q={Uri.EscapeDataString(query)}&take=30&prerelease={(prerelease ? "true" : "false")}&semVerLevel=2.0.0";
        var json = JsonNode.Parse(await Http.GetStringAsync(url, cancellationToken));
        return json?["data"]?.AsArray().OfType<JsonObject>().Select(p => new NuGetPackage(
            p["id"]?.GetValue<string>() ?? string.Empty,
            p["version"]?.GetValue<string>() ?? string.Empty,
            p["description"]?.GetValue<string>() ?? string.Empty,
            p["totalDownloads"]?.GetValue<long>() ?? 0,
            p["verified"]?.GetValue<bool>() ?? false,
            p["versions"]?.AsArray().Select(v => v?["version"]?.GetValue<string>()).OfType<string>().Reverse().ToList() ?? [],
            p["authors"] is JsonArray authors ? string.Join(", ", authors.Select(a => a?.GetValue<string>())) : p["authors"]?.ToString()))
            .Where(p => p.Id.Length > 0)
            .ToList() ?? [];
    }

    /// <summary>The newest version that isn't a prerelease, or null when the package isn't on nuget.org.</summary>
    public static async Task<string?> LatestStableAsync(string id, CancellationToken cancellationToken = default)
    {
        var versions = await VersionsAsync(id, cancellationToken);
        return versions.LastOrDefault(v => !v.Contains('-', StringComparison.Ordinal)) ?? versions.LastOrDefault();
    }

    /// <summary>Every published version, oldest first.</summary>
    public static async Task<IReadOnlyList<string>> VersionsAsync(string id, CancellationToken cancellationToken = default)
    {
        try
        {
            var json = JsonNode.Parse(await Http.GetStringAsync($"https://api.nuget.org/v3-flatcontainer/{id.ToLowerInvariant()}/index.json", cancellationToken));
            return json?["versions"]?.AsArray().Select(v => v?.GetValue<string>()).OfType<string>().ToList() ?? [];
        }
        catch (HttpRequestException)
        {
            return [];
        }
    }

    /// <summary>"12.3M downloads".</summary>
    public static string FormatDownloads(long count) => count switch
    {
        >= 1_000_000_000 => (count / 1_000_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "B downloads",
        >= 1_000_000 => (count / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M downloads",
        >= 1_000 => (count / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "K downloads",
        _ => count.ToString(CultureInfo.InvariantCulture) + " downloads",
    };

    /// <summary>Compares NuGet versions (1.10.0 after 1.9.0; a prerelease before its release).</summary>
    public static int Compare(string a, string b)
    {
        static (Version Number, string Pre) Split(string v)
        {
            var dash = v.IndexOf('-', StringComparison.Ordinal);
            var core = (dash < 0 ? v : v[..dash]).Split('+')[0];
            return (Version.TryParse(core.Count(c => c == '.') == 0 ? core + ".0" : core, out var number) ? number : new Version(0, 0), dash < 0 ? string.Empty : v[(dash + 1)..]);
        }

        var (na, pa) = Split(a);
        var (nb, pb) = Split(b);
        var byNumber = na.CompareTo(nb);
        if (byNumber != 0)
        {
            return byNumber;
        }

        return (pa.Length == 0, pb.Length == 0) switch
        {
            (true, true) => 0,
            (true, false) => 1,
            (false, true) => -1,
            _ => string.CompareOrdinal(pa, pb),
        };
    }

    private static async Task<string> SearchServiceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var index = JsonNode.Parse(await Http.GetStringAsync("https://api.nuget.org/v3/index.json", cancellationToken));
            return index?["resources"]?.AsArray().OfType<JsonObject>()
                       .FirstOrDefault(r => r["@type"]?.GetValue<string>()?.StartsWith("SearchQueryService", StringComparison.Ordinal) == true)?["@id"]?.GetValue<string>()
                   ?? "https://azuresearch-usnc.nuget.org/query";
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            return "https://azuresearch-usnc.nuget.org/query";
        }
    }
}
