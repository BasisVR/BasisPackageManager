using System.Globalization;
using System.Text.Json;
using BasisPM.Core;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Server.Models;

namespace BasisPM.Server.Services;

public sealed record LtsCutResult(bool Ok, string Message, IReadOnlyDictionary<string, string> Packages, IReadOnlyList<string> Skipped);

/// <summary>lts.json in the registry folder: each Basis long-term-support branch's known-good package versions.</summary>
public static class LtsRegistry
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string PathIn(string registryFolder) => Path.Combine(registryFolder, LtsService.FileName);

    public static Dictionary<string, LtsRelease> Read(string registryFolder)
    {
        var path = PathIn(registryFolder);
        if (!File.Exists(path))
        {
            return new Dictionary<string, LtsRelease>(StringComparer.OrdinalIgnoreCase);
        }
        var read = JsonSerializer.Deserialize<Dictionary<string, LtsRelease>>(File.ReadAllText(path), ReadOptions);
        return LtsService.Normalize(read).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Records the known-good set for <paramref name="branch"/>: every package the registry's preset lists name, at the tagged
    /// version the list asks for, or at the package's newest tagged version when the list names a git URL or an untagged version.</summary>
    public static LtsCutResult Cut(string registryFolder, string branch, DateOnly today, bool replace)
    {
        var empty = new Dictionary<string, string>();
        branch = (branch ?? "").Trim();
        if (BasisChannels.Classify(branch) != BasisChannel.LongTermSupport || BasisChannels.LongTermSupportDate(branch) is null)
        {
            return new LtsCutResult(false, $"\"{branch}\" isn't a long-term-support branch name. Use long-term-support-YYYYMMDD.", empty, Array.Empty<string>());
        }
        Dictionary<string, LtsRelease> releases;
        try
        {
            releases = Read(registryFolder);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new LtsCutResult(false, $"{LtsService.FileName} couldn't be read: {ex.Message}", empty, Array.Empty<string>());
        }
        if (releases.ContainsKey(branch) && !replace)
        {
            return new LtsCutResult(false, $"{branch} already has a known-good set in {LtsService.FileName}. Pass --replace to record it again.", empty, Array.Empty<string>());
        }

        var packages = PackageStore.LoadRegistry(Path.Combine(registryFolder, RegistrySite.PackagesFile)).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var listsPath = RegistrySite.PackageListsFile(registryFolder);
        var lists = File.Exists(listsPath)
            ? JsonSerializer.Deserialize<List<PackageList>>(File.ReadAllText(listsPath), ReadOptions) ?? new List<PackageList>()
            : new List<PackageList>();
        var presets = lists.Where(l => l is not null && l.Preset).ToList();
        if (presets.Count == 0)
        {
            return new LtsCutResult(false, $"{Path.GetFileName(listsPath)} has no preset lists, so there's nothing to record.", empty, Array.Empty<string>());
        }

        var known = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var skipped = new List<string>();
        foreach (var entry in presets.SelectMany(l => l.Packages ?? new List<PackageListEntry>()).Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Id)))
        {
            var id = entry.Id.Trim();
            if (known.ContainsKey(id))
            {
                continue;
            }
            if (!packages.TryGetValue(id, out var package))
            {
                skipped.Add($"{id} (not in {RegistrySite.PackagesFile})");
                continue;
            }
            var tagged = (package.Versions ?? new List<RegistryVersion>())
                .Where(v => !string.IsNullOrWhiteSpace(v.Ref) && SemVer.TryParse(v.Version, out _))
                .OrderByDescending(v => SemVer.Parse(v.Version))
                .ToList();
            var asked = entry.Version?.Trim();
            var pick = tagged.FirstOrDefault(v => string.Equals(v.Version, asked, StringComparison.Ordinal)) ?? tagged.FirstOrDefault();
            if (pick is null)
            {
                skipped.Add($"{id} (no tagged release)");
                continue;
            }
            known[id] = pick.Version;
        }

        releases[branch] = new LtsRelease
        {
            Cut = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Packages = new Dictionary<string, string>(known, StringComparer.OrdinalIgnoreCase),
        };
        Write(registryFolder, releases);
        return new LtsCutResult(true, $"Recorded {known.Count} known-good package version(s) for {branch} in {LtsService.FileName}.", known, skipped);
    }

    public static void Write(string registryFolder, Dictionary<string, LtsRelease> releases)
    {
        var ordered = releases.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(
            p => p.Key,
            p => new LtsRelease { Cut = p.Value.Cut, Packages = p.Value.Packages.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value) });
        AtomicFile.WriteAllText(PathIn(registryFolder), JsonSerializer.Serialize(ordered, WriteOptions).Replace("\r\n", "\n") + "\n");
    }

    /// <summary>Problems in lts.json: branch names that aren't long-term-support branches, bad dates, unknown packages or versions.</summary>
    public static IEnumerable<RegistryIssue> Check(string registryFolder, IReadOnlyCollection<RegistryPackage> packages)
    {
        var file = LtsService.FileName;
        if (!File.Exists(PathIn(registryFolder)))
        {
            yield break;
        }
        Dictionary<string, LtsRelease>? releases = null;
        string? problem = null;
        try
        {
            releases = Read(registryFolder);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            problem = ex.Message;
        }
        if (releases is null)
        {
            yield return new RegistryIssue(file, null, true, $"isn't valid JSON: {problem}");
            yield break;
        }
        var byId = packages.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var (branch, release) in releases)
        {
            if (BasisChannels.Classify(branch) != BasisChannel.LongTermSupport)
            {
                yield return new RegistryIssue(file, null, true, $"lists \"{branch}\", which isn't a long-term-support branch name (long-term-support-YYYYMMDD).");
            }
            if (!DateOnly.TryParseExact(release.Cut, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                yield return new RegistryIssue(file, null, true, $"gives {branch} the cut date \"{release.Cut}\"; use yyyy-MM-dd.");
            }
            foreach (var (id, version) in release.Packages)
            {
                if (!SemVer.TryParse(version, out _))
                {
                    yield return new RegistryIssue(file, id, true, $"holds {id} at \"{version}\" on {branch}, which isn't a version.");
                    continue;
                }
                if (!byId.TryGetValue(id, out var package))
                {
                    yield return new RegistryIssue(file, id, true, $"holds {id} on {branch}, but {RegistrySite.PackagesFile} doesn't list it.");
                    continue;
                }
                if (package.Versions is { Count: > 0 } versions && !versions.Any(v => string.Equals(v.Version, version, StringComparison.Ordinal)))
                {
                    yield return new RegistryIssue(file, id, false, $"holds {id} at {version} on {branch}, but the registry has no release {version} of it.");
                }
            }
        }
    }
}
