using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <param name="Embedded">The replaced package is a folder inside <c>Packages/</c>, so it's the project's own copy.</param>
public sealed record PackageReplacement(string Id, string ReplacedBy, bool Embedded);

/// <summary>
/// Packages that take the place of others. A package lists the ids it replaces in <c>legacyPackages</c> in its package.json, and
/// a registry entry can add ids for a package whose author hasn't. Installing it removes those, and they count as provided after that.
/// </summary>
public static class PackageReplacements
{
    /// <summary>The usable ids of a <c>legacyPackages</c> list: valid package names, without the package itself or Unity's own packages.</summary>
    public static IReadOnlyList<string> Clean(string packageId, params IEnumerable<string>?[] lists) =>
        lists.SelectMany(l => l ?? Enumerable.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Where(id => BasisDevStore.IsValidId(id) && !id.StartsWith("com.unity.", StringComparison.OrdinalIgnoreCase) && !id.Equals(packageId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>What <paramref name="packageId"/> at <paramref name="version"/> replaces: its own list plus the registry's for that same version.</summary>
    public static IReadOnlyList<string> Of(string packageId, string? version, IEnumerable<string>? declared, Catalog? catalog)
    {
        var versions = catalog?.Packages.FirstOrDefault(p => string.Equals(p.Key, packageId, StringComparison.OrdinalIgnoreCase)).Value?.Versions;
        var listed = version is null ? null : versions?.GetValueOrDefault(version)?.LegacyPackages;
        return Clean(packageId, declared, listed);
    }

    /// <summary>Every id some installed package replaces, with the package that replaces it.</summary>
    public static IReadOnlyDictionary<string, string> InProject(string projectPath, Catalog? catalog = null) =>
        InProject(ProjectService.Default.Resolve(projectPath), projectPath, catalog);

    public static IReadOnlyDictionary<string, string> InProject(ProjectEngine engine, string projectPath, Catalog? catalog = null) =>
        InProject(engine.PackageMap(projectPath).List(includeProject: false), catalog);

    internal static IReadOnlyDictionary<string, string> InProject(IReadOnlyList<ProjectPackageRef> installed, Catalog? catalog)
    {
        var replaced = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in installed)
        {
            foreach (var id in ReplacedBy(reference, catalog))
            {
                replaced.TryAdd(id, reference.Id);
            }
        }
        return replaced;
    }

    /// <summary>The packages in the project that <paramref name="packageId"/>, which is installed, replaces.</summary>
    public static IReadOnlyList<PackageReplacement> Find(string projectPath, string packageId, Catalog? catalog = null)
        => Find(ProjectService.Default.Resolve(projectPath), projectPath, packageId, catalog);

    public static IReadOnlyList<PackageReplacement> Find(ProjectEngine engine, string projectPath, string packageId, Catalog? catalog = null)
    {
        var map = engine.PackageMap(projectPath);
        var installed = map.List(includeProject: false);
        var lines = new Dictionary<string, string>(map.Dependencies, StringComparer.OrdinalIgnoreCase);
        // A package the editor hasn't downloaded yet has no folder to read, so only the registry can say what it replaces.
        var replaced = installed.FirstOrDefault(p => string.Equals(p.Id, packageId, StringComparison.OrdinalIgnoreCase)) is { } replacer ? ReplacedBy(replacer, catalog)
            : lines.TryGetValue(packageId, out var version) ? Of(packageId, version, null, catalog)
            : Array.Empty<string>();
        var found = new List<PackageReplacement>();
        foreach (var id in replaced)
        {
            var embedded = installed.Any(p => p.Origin == PackageOrigin.Embedded && string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            if (embedded || lines.ContainsKey(id))
            {
                found.Add(new PackageReplacement(id, packageId, embedded));
            }
        }
        return found;
    }

    private static IReadOnlyList<string> ReplacedBy(ProjectPackageRef reference, Catalog? catalog) =>
        PackageJsonFile.Read(reference.Root) is { } package ? Of(reference.Id, package.Version, package.LegacyPackages, catalog) : Array.Empty<string>();
}
