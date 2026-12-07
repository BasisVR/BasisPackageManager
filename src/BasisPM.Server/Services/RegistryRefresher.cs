using System.Text.Json;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Server.Models;

namespace BasisPM.Server.Services;

public sealed record RegistryRefreshResult(int Packages, int PackageLists, int MissingStats, IReadOnlyList<string> Written);

/// <summary>
/// Refreshes a registry folder in place: reads packages.json and packagelists.json, fills in sources, repository stats,
/// versions, licenses and images, then writes packages.json, catalog.json, packagelists.json and bundles.json back.
/// Every other file in the folder (the site's page, advisories.json, checks.json, icons/) is left alone.
/// </summary>
public sealed class RegistryRefresher
{
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly Func<Task<HashSet<string>>>? _builtInIds;
    private readonly RepoStatsService? _stats;
    private readonly PackageVersionCrawler? _crawler;
    private readonly bool _crawlVersions;
    private readonly TextWriter _log;
    private readonly TextWriter _errors;

    /// <param name="builtInIds">Ids that ship with Basis, or null when offline (the sources already in packages.json are kept).</param>
    /// <param name="stats">Repository stats, or null when offline (the stats already in packages.json are kept).</param>
    /// <param name="crawler">Version reader, or null when offline (the versions already in packages.json are kept).</param>
    public RegistryRefresher(Func<Task<HashSet<string>>>? builtInIds, RepoStatsService? stats, PackageVersionCrawler? crawler, bool crawlVersions, TextWriter? log = null, TextWriter? errors = null)
    {
        _builtInIds = builtInIds;
        _stats = stats;
        _crawler = crawler;
        _crawlVersions = crawlVersions;
        _log = log ?? TextWriter.Null;
        _errors = errors ?? TextWriter.Null;
    }

    public async Task<RegistryRefreshResult> RefreshAsync(string registryFolder, CancellationToken ct = default)
    {
        var packagesPath = Path.Combine(registryFolder, RegistrySite.PackagesFile);
        if (!File.Exists(packagesPath))
        {
            throw new FileNotFoundException($"{packagesPath} doesn't exist.", packagesPath);
        }
        var packages = PackageStore.LoadRegistry(packagesPath);
        var previousSources = PreviousSources(packagesPath);

        // Packages present in the Basis developer-branch manifest ship with Basis, so they are "built-in".
        // This wins over the official/community derivation for the source badge.
        var builtInIds = _builtInIds is null
            ? previousSources.Where(s => s.Value == "built-in").Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : await _builtInIds().ConfigureAwait(false);
        foreach (var p in packages)
        {
            if (builtInIds.Contains(p.Id))
            {
                p.Source = "built-in";
            }
        }
        _log.WriteLine($"  built-in (in developer manifest): {packages.Count(p => p.Source == "built-in")} of {packages.Count}");

        // BasisVR packages a preset list brings in are Basis Labs, not part of Basis itself.
        var packageLists = PackageListStore.LoadRegistry(RegistrySite.PackageListsFile(registryFolder));
        var presetIds = packageLists
            .Where(l => l.Preset)
            .SelectMany(l => l.Packages.Select(e => e.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in packages)
        {
            if (presetIds.Contains(p.Id) && PackageStore.DeriveSource(p.RepoUrl, p.GitUrl) == "official")
            {
                p.Source = "basis-labs";
            }
        }
        _log.WriteLine($"  basis-labs (BasisVR packages in a preset): {packages.Count(p => p.Source == "basis-labs")} of {packages.Count}");

        // A package can be several of these at once: made by the Basis team (official) and part of Basis Labs.
        foreach (var p in packages)
        {
            var sources = new List<string> { PackageStore.DeriveSource(p.RepoUrl, p.GitUrl) };
            if (presetIds.Contains(p.Id))
            {
                sources.Add("basis-labs");
            }
            else if (builtInIds.Contains(p.Id))
            {
                sources.Add("built-in");
            }
            p.Sources = sources;
        }

        var missingStats = 0;
        foreach (var p in packages)
        {
            var s = _stats is null ? null : await _stats.FetchAsync(p.RepoUrl ?? p.GitUrl, ct).ConfigureAwait(false);
            if (_stats is not null && s is null)
            {
                missingStats++;
            }

            var released = new List<RegistryVersion>();
            if (_crawler is not null)
            {
                var current = await _crawler.ReadCurrentAsync(p, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(current?.Version))
                {
                    p.Version = current!.Version;
                }
                // License: a value already in packages.json wins; otherwise take what the package declares.
                if (string.IsNullOrWhiteSpace(p.License) && !string.IsNullOrWhiteSpace(current?.License))
                {
                    p.License = current!.License;
                }
                released = _crawlVersions ? await _crawler.CrawlAsync(p, ct).ConfigureAwait(false) : new List<RegistryVersion>();
                if (released.Count > 0)
                {
                    p.Version = released[0].Version;
                }
                else if (current is not null)
                {
                    current.Version = p.Version;
                }
                if (released.Count > 0)
                {
                    p.Versions = released;
                }
                else if (current is not null)
                {
                    if (p.Versions is { Count: > 0 })
                    {
                        if (!p.Versions.Any(v => v.Version == current.Version))
                        {
                            p.Versions.Insert(0, current);
                        }
                    }
                    else
                    {
                        p.Versions = new List<RegistryVersion> { current };
                    }
                }
            }

            if (s is not null)
            {
                p.Stars = s.Stars;
                p.Forks = s.Forks;
                if (!string.IsNullOrWhiteSpace(s.Updated))
                {
                    p.Updated = s.Updated.Length >= 10 ? s.Updated[..10] : s.Updated!;
                }
                if (string.IsNullOrWhiteSpace(p.Description) && !string.IsNullOrWhiteSpace(s.Description))
                {
                    p.Description = s.Description!;
                }
            }
            _log.WriteLine($"  · {p.Id}: {p.Stars} stars, {p.Forks} forks, v{p.Version}, {(released.Count == 1 ? "1 release" : $"{released.Count} releases")}, {p.License ?? "no license"}");
        }

        PackageStore.ResolveImages(packages, Path.Combine(registryFolder, RegistrySite.IconsFolder));

        // "Basis Recommended" always holds every registry package: refill it from the current list so
        // it can never drift behind newly-added packages.
        var recommended = packageLists.FirstOrDefault(pl => pl.Id == "basis-recommended");
        if (recommended is not null)
        {
            recommended.Packages = packages
                .Where(p => !string.IsNullOrWhiteSpace(p.GitUrl))
                .Select(p => new PackageListEntry { Id = p.Id, Name = p.Name, GitUrl = p.GitUrl })
                .ToList();
        }

        var written = new List<string>();
        void Write<T>(string name, T value)
        {
            if (RegistrySite.WriteJsonIfChanged(Path.Combine(registryFolder, name), value))
            {
                written.Add(name);
            }
        }
        Write(RegistrySite.PackagesFile, packages);
        Write(RegistrySite.CatalogFile, PackageStore.BuildCatalog(packages));
        Write(RegistrySite.PackageListsFileName, packageLists);
        var packageListsText = File.ReadAllText(Path.Combine(registryFolder, RegistrySite.PackageListsFileName));
        var legacyPath = Path.Combine(registryFolder, RegistrySite.LegacyPackageListsFile);
        if (!File.Exists(legacyPath) || !string.Equals(File.ReadAllText(legacyPath), packageListsText, StringComparison.Ordinal))
        {
            AtomicFile.WriteAllText(legacyPath, packageListsText);
            written.Add(RegistrySite.LegacyPackageListsFile);
        }

        var advisoriesPath = Path.Combine(registryFolder, AdvisoryService.FileName);
        if (File.Exists(advisoriesPath))
        {
            try
            {
                var advisories = AdvisoryService.Parse(File.ReadAllText(advisoriesPath));
                var advised = packages.Where(p => AdvisoryService.Match(advisories, p.Id, p.GitUrl ?? p.RepoUrl, p.ReviewedCommit, unknownCommitMatches: false) is { Blocks: true }).Select(p => p.Id).ToList();
                if (advised.Count > 0)
                {
                    _errors.WriteLine($"Warning: {string.Join(", ", advised)} {(advised.Count == 1 ? "is" : "are")} still listed but pulled by an advisory. Remove {(advised.Count == 1 ? "it" : "them")} from {RegistrySite.PackagesFile}.");
                }
            }
            catch (JsonException ex)
            {
                DiagnosticLog.Write($"Reading package advisories from {advisoriesPath}", ex);
                _errors.WriteLine($"Warning: {advisoriesPath} isn't valid JSON: {ex.Message}");
            }
        }

        return new RegistryRefreshResult(packages.Count, packageLists.Count, missingStats, written);
    }

    private static Dictionary<string, string> PreviousSources(string packagesPath)
    {
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in JsonSerializer.Deserialize<List<RegistryPackage>>(File.ReadAllText(packagesPath), ReadOptions) ?? new List<RegistryPackage>())
            {
                if (p is not null && !string.IsNullOrWhiteSpace(p.Id))
                {
                    sources.TryAdd(p.Id, p.Source);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading the sources already in {packagesPath}", ex);
        }
        return sources;
    }
}
