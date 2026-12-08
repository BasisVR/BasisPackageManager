using System.Net.Http.Json;
using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>Reads the registry's lts.json and decides which version of a package a long-term-support project gets.</summary>
public sealed class LtsService
{
    public const string FileName = "lts.json";
    public const string DefaultLtsUrl = "https://basisvr.org/packages/lts.json";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly HttpClient _http;

    public LtsService(HttpClient? http = null)
    {
        _http = http ?? HttpRetryHandler.CreateClient(TimeSpan.FromSeconds(20));
    }

    public static string LtsUrlFor(string? catalogUrl) => PackageListService.UrlFor(catalogUrl, FileName, DefaultLtsUrl);

    /// <summary>The registry's LTS records by branch name, an empty map when it has none, or null when it couldn't be read.</summary>
    public async Task<IReadOnlyDictionary<string, LtsRelease>?> TryLoadAsync(string? catalogUrl, CancellationToken ct = default)
    {
        var url = LtsUrlFor(catalogUrl);
        try
        {
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new Dictionary<string, LtsRelease>(StringComparer.OrdinalIgnoreCase);
            }
            response.EnsureSuccessStatusCode();
            var read = await response.Content.ReadFromJsonAsync<Dictionary<string, LtsRelease>>(JsonOpts, ct).ConfigureAwait(false);
            return Normalize(read);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Loading LTS records from {url}", ex);
            return null;
        }
    }

    public static IReadOnlyDictionary<string, LtsRelease> Normalize(Dictionary<string, LtsRelease>? read)
    {
        var result = new Dictionary<string, LtsRelease>(StringComparer.OrdinalIgnoreCase);
        foreach (var (branch, release) in read ?? new Dictionary<string, LtsRelease>())
        {
            if (string.IsNullOrWhiteSpace(branch) || release is null)
            {
                continue;
            }
            release.Packages = new Dictionary<string, string>(release.Packages ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            result[branch.Trim()] = release;
        }
        return result;
    }

    /// <summary>The record for <paramref name="branch"/> when it is a long-term-support branch the registry knows.</summary>
    public static LtsRelease? Find(IReadOnlyDictionary<string, LtsRelease>? releases, string? branch)
    {
        if (releases is null || string.IsNullOrWhiteSpace(branch) || BasisChannels.Classify(branch) != BasisChannel.LongTermSupport)
        {
            return null;
        }
        return releases.TryGetValue(branch.Trim(), out var release) ? release : null;
    }

    /// <summary>The version a project on <paramref name="branch"/> gets: the known-good version, or a newer release whose package.json
    /// lists the branch under basis.lts. Null when the record doesn't cover the package.</summary>
    public static string? KnownGood(LtsRelease release, string branch, string id, CatalogPackage? entry)
    {
        if (!release.Packages.TryGetValue(id, out var known) || string.IsNullOrWhiteSpace(known))
        {
            return null;
        }
        known = known.Trim();
        if (entry is null || !SemVer.TryParse(known, out var floor))
        {
            return known;
        }
        string best = known;
        var bestVersion = floor;
        foreach (var (key, version) in entry.Versions)
        {
            if (!SemVer.TryParse(key, out var candidate) || candidate.CompareTo(bestVersion) <= 0)
            {
                continue;
            }
            if (version.Basis?.Lts is { Count: > 0 } lts && lts.Any(b => string.Equals(b.Trim(), branch.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                best = key;
                bestVersion = candidate;
            }
        }
        return best;
    }
}
