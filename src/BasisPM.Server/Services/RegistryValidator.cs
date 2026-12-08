using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BasisPM.Core;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Server.Models;

namespace BasisPM.Server.Services;

public sealed record RegistryIssue(string File, string? Package, bool Error, string Message);

public sealed class RegistryCheckResult
{
    public List<(RegistryPackage Package, string File)> Packages { get; } = new();
    public List<RegistryIssue> Issues { get; } = new();
    public int Errors => Issues.Count(i => i.Error);
    public int Warnings => Issues.Count(i => !i.Error);
}

/// <summary>Checks a registry folder (the website's packages/): packages.json, packagelists.json and advisories.json.</summary>
public static class RegistryValidator
{
    private const int MaxIdLength = 214;
    private static readonly Regex IdPattern = new(@"^[a-z0-9][a-z0-9_-]*(\.[a-z0-9_-]+)+$", RegexOptions.CultureInvariant);
    private static readonly Regex UnityPattern = new(@"^\d+\.\d+$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    public static RegistryCheckResult Load(string registryFolder)
    {
        var result = new RegistryCheckResult();
        var file = RegistrySite.PackagesFile;
        var path = Path.Combine(registryFolder, file);
        if (!File.Exists(path))
        {
            result.Issues.Add(new RegistryIssue(file, null, true, "is missing; the registry folder has to hold packages.json."));
        }
        else
        {
            LoadPackages(path, file, result);
        }

        var listsPath = RegistrySite.PackageListsFile(registryFolder);
        var lists = Path.GetFileName(listsPath);
        if (File.Exists(listsPath))
        {
            try
            {
                var text = File.ReadAllText(listsPath);
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    result.Issues.Add(new RegistryIssue(lists, null, true, "has to hold a JSON array of package lists."));
                }
                else
                {
                    foreach (var list in JsonSerializer.Deserialize<List<PackageList>>(text, ReadOptions) ?? new List<PackageList>())
                    {
                        if (list is not null)
                        {
                            result.Issues.AddRange(CheckPackageList(list, lists));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                result.Issues.Add(new RegistryIssue(lists, null, true, $"isn't valid JSON: {ex.Message}"));
            }
        }

        var advisoriesPath = Path.Combine(registryFolder, AdvisoryService.FileName);
        if (File.Exists(advisoriesPath))
        {
            IReadOnlyList<PackageAdvisory>? advisories = null;
            try
            {
                advisories = AdvisoryService.Parse(File.ReadAllText(advisoriesPath));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                result.Issues.Add(new RegistryIssue(AdvisoryService.FileName, null, true, $"isn't valid JSON: {ex.Message}"));
            }
            foreach (var (package, packageFile) in result.Packages)
            {
                if (AdvisoryService.Match(advisories, package.Id, package.GitUrl ?? package.RepoUrl, package.ReviewedCommit, unknownCommitMatches: false) is { Blocks: true })
                {
                    result.Issues.Add(new RegistryIssue(packageFile, package.Id, false, $"is pulled by an advisory in {AdvisoryService.FileName}; remove it from {RegistrySite.PackagesFile}."));
                }
            }
        }
        result.Issues.AddRange(LtsRegistry.Check(registryFolder, result.Packages.Select(p => p.Package).ToList()));
        return result;
    }

    private static void LoadPackages(string path, string file, RegistryCheckResult result)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            result.Issues.Add(new RegistryIssue(file, null, true, $"isn't valid JSON: {ex.Message}"));
            return;
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                result.Issues.Add(new RegistryIssue(file, null, true, "has to hold a JSON array of packages."));
                return;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    result.Issues.Add(new RegistryIssue(file, null, true, $"entry {index} isn't a package object."));
                    continue;
                }
                RegistryPackage? package;
                try
                {
                    package = element.Deserialize<RegistryPackage>(ReadOptions);
                }
                catch (JsonException ex)
                {
                    result.Issues.Add(new RegistryIssue(file, null, true, $"entry {index} can't be read: {ex.Message}"));
                    continue;
                }
                if (package is null || string.IsNullOrWhiteSpace(package.Id))
                {
                    result.Issues.Add(new RegistryIssue(file, null, true, $"entry {index} has no id."));
                    continue;
                }
                if (!seen.Add(package.Id))
                {
                    result.Issues.Add(new RegistryIssue(file, package.Id, true, $"{package.Id} is listed more than once."));
                    continue;
                }
                result.Packages.Add((package, file));
            }
        }
    }

    /// <summary>Checks one published package list. Its packages have to work for anyone who installs it, so a file: folder, which only
    /// exists on the machine the list was made on, is an error.</summary>
    public static IEnumerable<RegistryIssue> CheckPackageList(PackageList list, string file)
    {
        var name = string.IsNullOrWhiteSpace(list.Id) ? null : list.Id.Trim();
        if (name is null) yield return new RegistryIssue(file, null, true, "a package list has no id.");
        else if (!BpmService.IsPresetId(name)) yield return new RegistryIssue(file, name, true, "id may only hold letters, digits, '-', '_' and '.'.");
        foreach (var entry in list.Packages ?? new List<PackageListEntry>())
        {
            if (entry is null) continue;
            foreach (var value in new[] { entry.Version, entry.GitUrl })
            {
                if (value is not null && value.Trim().StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    yield return new RegistryIssue(file, name, true, $"{entry.Id} is the local folder {value.Trim()}, which only exists on the machine the list was made on. Publish the package to a git repository and use its URL.");
            }
        }
    }

    public static IEnumerable<RegistryIssue> CheckEntry(RegistryPackage p, string file, string? iconsFolder)
    {
        RegistryIssue Error(string message) => new(file, p.Id, true, message);
        RegistryIssue Warning(string message) => new(file, p.Id, false, message);

        if (string.IsNullOrWhiteSpace(p.Name)) yield return Error("name is required.");
        if (string.IsNullOrWhiteSpace(p.Description)) yield return Error("description is required.");
        if (string.IsNullOrWhiteSpace(p.Author)) yield return Error("author is required.");
        if (p.Id.Length > MaxIdLength) yield return Error($"id is longer than {MaxIdLength} characters.");
        else if (!IdPattern.IsMatch(p.Id)) yield return Error("id has to be a lowercase package name like com.company.package (letters, digits, '-', '_' and '.').");
        else if (p.Id.Split('.').Length < 3) yield return Warning("ids usually have three parts, like com.company.package.");

        if (string.IsNullOrWhiteSpace(p.GitUrl)) yield return Error("gitUrl is required.");
        else if (!GitUrlPolicy.IsHostedGitUrl(p.GitUrl)) yield return Error("gitUrl has to be an https URL on github.com or gitlab.com.");
        else if (!GitUrlPolicy.IsSafeDependencyUrl(p.GitUrl)) yield return Error("gitUrl has an invalid ?path= sub-folder or #ref.");

        foreach (var (field, value) in new[] { ("repoUrl", p.RepoUrl), ("authorUrl", p.AuthorUrl), ("discord", p.Discord), ("donate", p.Donate), ("link", p.Link) })
            if (!string.IsNullOrWhiteSpace(value) && !GitUrlPolicy.IsWebUrl(value)) yield return Error($"{field} has to be an http(s) URL.");

        if (!string.IsNullOrWhiteSpace(p.Version) && !SemVer.TryParse(p.Version, out _)) yield return Error("version has to be a semantic version such as 1.2.0.");
        if (!string.IsNullOrWhiteSpace(p.Unity) && !UnityPattern.IsMatch(p.Unity.Trim())) yield return Warning("unity should be a Unity version like 6000.0.");

        foreach (var (id, range) in p.Dependencies ?? new Dictionary<string, string>())
            if (!PackageStore.IsSafeId(id) || string.IsNullOrWhiteSpace(range) || !(SemVerRange.TryParse(range, out _) || GitUrlPolicy.IsHostedGitUrl(range)))
                yield return Error($"dependency \"{id}\" needs a package id and a version range or a hosted git URL.");

        if (!string.IsNullOrWhiteSpace(p.Image))
        {
            var image = p.Image.Trim();
            if (image.StartsWith("icons/", StringComparison.OrdinalIgnoreCase))
            {
                var name = image["icons/".Length..];
                if (name.Length == 0 || name.Contains('/') || name.Contains('\\') || name.Contains("..", StringComparison.Ordinal)
                    || iconsFolder is null || !File.Exists(Path.Combine(iconsFolder, name)))
                    yield return Error($"image points at {image}, but there is no such file in the registry's icons folder.");
            }
            else if (!PackageStore.IsOwnRepoImage(p))
                yield return Error("image has to be icons/<file> in the registry or a raw image URL in the package's own repository.");
        }
    }

    public static async Task<List<RegistryIssue>> CheckRemoteAsync(RegistryPackage p, string file, IPackageVersionSource source, CancellationToken ct = default)
    {
        var issues = new List<RegistryIssue>();
        if (UpmGitUrl.Parse(p.GitUrl) is not { } repo || !GitUrlPolicy.IsHostedGitUrl(p.GitUrl)) return issues;
        var exists = await source.RepoExistsAsync(repo, ct).ConfigureAwait(false);
        if (exists == false)
        {
            issues.Add(new RegistryIssue(file, p.Id, true, $"the repository {repo.Slug} on {repo.Host} wasn't found."));
            return issues;
        }
        if (exists is null)
        {
            issues.Add(new RegistryIssue(file, p.Id, false, $"couldn't reach {repo.Host} to check {repo.Slug}."));
            return issues;
        }
        var where = (string.IsNullOrEmpty(repo.Path) ? "the root" : repo.Path) + (repo.Ref is null ? " of the default branch" : $" at {repo.Ref}");
        var lookup = await source.ReadPackageJsonAsync(repo, repo.Ref, isTag: false, ct).ConfigureAwait(false);
        if (!lookup.Reachable)
            issues.Add(new RegistryIssue(file, p.Id, false, $"couldn't read package.json from {where}."));
        else if (lookup.Package is not { } manifest)
            issues.Add(new RegistryIssue(file, p.Id, true, $"there is no package.json in {where}."));
        else
        {
            if (!string.Equals(manifest.Name, p.Id, StringComparison.Ordinal))
                issues.Add(new RegistryIssue(file, p.Id, true, $"package.json in {where} is named \"{manifest.Name}\", not \"{p.Id}\"."));
            if (string.IsNullOrWhiteSpace(p.License) && string.IsNullOrWhiteSpace(manifest.License))
                issues.Add(new RegistryIssue(file, p.Id, true, "has no license: set \"license\" in the package's package.json or in packages.json."));
        }
        return issues;
    }

    public static IEnumerable<RegistryIssue> CheckLicenseOffline(RegistryPackage p, string file)
    {
        if (string.IsNullOrWhiteSpace(p.License))
            yield return new RegistryIssue(file, p.Id, false, "has no license in packages.json; the online check reads it from the package's package.json.");
    }

    public static async Task<RegistryCheckResult> CheckAsync(string registryFolder, IPackageVersionSource? source, CancellationToken ct = default)
    {
        var result = Load(registryFolder);
        var iconsFolder = Path.Combine(registryFolder, RegistrySite.IconsFolder);
        foreach (var (package, file) in result.Packages)
        {
            result.Issues.AddRange(CheckEntry(package, file, iconsFolder));
            if (source is null) result.Issues.AddRange(CheckLicenseOffline(package, file));
            else result.Issues.AddRange(await CheckRemoteAsync(package, file, source, ct).ConfigureAwait(false));
        }
        return result;
    }

    public static string Format(RegistryCheckResult result)
    {
        var text = new StringBuilder();
        foreach (var issue in result.Issues.OrderByDescending(i => i.Error).ThenBy(i => i.File, StringComparer.OrdinalIgnoreCase))
            text.Append(issue.Error ? "error    " : "warning  ").Append(issue.File).Append(": ").AppendLine(issue.Message);
        text.Append($"Checked {result.Packages.Count} package(s): {result.Errors} error(s), {result.Warnings} warning(s).");
        return text.ToString();
    }
}
