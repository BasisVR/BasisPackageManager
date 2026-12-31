using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>Indexed checkouts available to a package during lock resolution.</summary>
public sealed record PackageSources(string? DefaultCheckout,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, BpmPackageInfo>> Checkouts)
{
    public bool InDefault(string id) => DefaultCheckout is not null && Checkouts.GetValueOrDefault(DefaultCheckout)?.ContainsKey(id) == true;
}

/// <summary>
/// Shared resolution owns explicit BPM and Git dependencies. Engines can discover
/// additional requirements from their editor manifest and build files. Both Git
/// and working-tree indexing pass paths relative to the checkout's package folder.
/// </summary>
public abstract class ProjectPackageRules
{
    public virtual string? ManifestFile => null;
    public virtual void IndexManifest(Dictionary<string, BpmPackageInfo> index, string? text,
        string packagesFolder, IReadOnlySet<string> files) { }

    public virtual string BuildFilePattern => "*";
    public abstract bool IsBuildFile(string path);
    public abstract void IndexBuildFiles(Dictionary<string, BpmPackageInfo> index, string packagesFolder,
        IReadOnlyDictionary<string, string> files, IReadOnlyCollection<string> folders);

    public virtual string? Provider(PackageSources sources, BpmLockPackage requester, string id) =>
        sources.InDefault(id) ? sources.DefaultCheckout : null;

    public virtual bool UseRegistry(string id) => true;

    protected virtual IEnumerable<KeyValuePair<string, string>> ImplicitDependencies(BpmPackageInfo package, PackageSources sources) =>
        package.AssemblyNeeds.Order(StringComparer.Ordinal).Select(id => KeyValuePair.Create(id, "*"));

    public Dictionary<string, string> Dependencies(BpmPackageInfo package, PackageSources sources)
    {
        var needs = new Dictionary<string, string>(package.Needs, StringComparer.Ordinal);
        foreach (var (id, version) in package.GitNeeds) needs.TryAdd(id, version);
        var explicitNames = needs.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, version) in ImplicitDependencies(package, sources))
            if (explicitNames.Add(id)) needs.Add(id, version);
        return needs;
    }
}
