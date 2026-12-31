using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>
/// Defines what each checkout exposes to the editor. The shared restore workflow
/// owns Git operations, pin conflicts and the decision to keep local edits.
/// </summary>
public class ProjectCheckouts
{
    public IReadOnlyList<string> PinnedPaths(BpmManifest manifest, BpmLock locked, string name, BpmCheckout checkout)
    {
        var folders = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var package in locked.Packages.Values)
            if (BpmVersion.Parse(package.Version) is { Kind: BpmVersionKind.Checkout } from && from.Value == name)
            {
                if (!string.IsNullOrWhiteSpace(package.Folder)) folders.Add(package.Folder.Trim('/'));
                foreach (var path in package.BuildFolders ?? [])
                    if (GitUrlPolicy.IsSafeSubPath(path) && path.StartsWith(checkout.PackagesFolder + "/", StringComparison.Ordinal)) folders.Add(path.Trim('/'));
                foreach (var path in package.BuildFiles ?? [])
                    if (GitUrlPolicy.IsSafeSubPath(path) && path.StartsWith(checkout.PackagesFolder + "/", StringComparison.Ordinal)) folders.Add(path.Trim('/'));
            }
        foreach (var extra in checkout.Sparse ?? new List<string>()) if (!string.IsNullOrWhiteSpace(extra)) folders.Add(extra.Replace('\\', '/').Trim('/'));
        folders.UnionWith(AdditionalFolders(manifest, locked, name, checkout));
        if (folders.Count == 0) folders.Add(checkout.PackagesFolder + "/.bpm-none");
        return folders.ToList();
    }

    public IReadOnlyList<string> PinnedFolders(BpmManifest manifest, BpmLock locked, string name, BpmCheckout checkout) =>
        PinnedPaths(manifest, locked, name, checkout);

    protected virtual IEnumerable<string> AdditionalFolders(BpmManifest manifest, BpmLock locked, string name, BpmCheckout checkout) => [];

    public virtual GitSparseCheckout Selection(BpmCheckout checkout, IReadOnlyList<string> folders, bool primary) =>
        folders.Count == 0 ? GitSparseCheckout.Off : new(true, true, folders);

    public virtual Task<GitResult> ClonePackageAsync(GitService git, string url, string destination, string? gitRef,
        string? packagePath, Action<string>? progress, CancellationToken ct) =>
        git.CloneAtAsync(url, destination, gitRef, progress, ct);

    // Only ignored paths explicitly classified by the engine may be displaced by a repository update.
    public virtual bool CanReplaceIgnored(string path) => false;

    public virtual Task<PinnedChanges> InspectPinnedAsync(GitService git, ProjectLayout layout, string folder,
        IReadOnlyList<GitWorkingEntry> changes, CancellationToken ct) => Task.FromResult(new PinnedChanges(changes));

    public virtual async Task<int> CountPinnedChangesAsync(GitService git, ProjectLayout layout, string folder, CancellationToken ct) =>
        (await git.GetChangesAsync(folder, ct).ConfigureAwait(false)).Count;
}

/// <summary>By default every changed path, including both sides of a rename, is a user edit.</summary>
public class PinnedChanges
{
    public PinnedChanges(IReadOnlyList<GitWorkingEntry> changes) : this(changes, _ => false) { }

    protected PinnedChanges(IReadOnlyList<GitWorkingEntry> changes, Func<string, bool> isGenerated)
    {
        Edits = changes.SelectMany(c => c.OriginalPath is null ? new[] { c.Path } : new[] { c.Path, c.OriginalPath })
            .Where(path => !isGenerated(path)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<string> Edits { get; }

    public virtual Task<GitResult> RestoreGeneratedAsync(GitService git, string name, string folder,
        Action<string>? progress, CancellationToken ct) => Task.FromResult(new GitResult(true, 0, ""));

    public virtual void BeforeReset(string folder, IReadOnlyList<string> incoming) { }
    public virtual void AfterReset(string folder) { }
}
