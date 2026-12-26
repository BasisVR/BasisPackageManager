using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.Cli;

internal sealed partial class ConsoleApplication
{
    private sealed class NotAPackageException(string message) : InvalidOperationException(message);

    /// <summary>The package zip a GitHub release carries, or null (also when GitHub can't be reached).</summary>
    private async Task<ReleasePackage?> FindReleaseAsync(string owner, string repo, string? tag, string? packageId, CancellationToken ct = default)
    {
        try { return await _releasePackages.FindAsync(owner, repo, tag, packageId, await TryGitHubTokenAsync(), ct); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            DiagnosticLog.Write($"Looking for a package zip on {owner}/{repo} {tag}", ex);
            return null;
        }
    }

    /// <summary>Downloads, reviews and installs a release zip into Packages/&lt;id&gt;.</summary>
    private async Task InstallReleaseAsync(BasisInstall install, ReleasePackage release, Func<PackageReview, Task<bool>> review)
    {
        if (ReleasePackageService.Blocker(install.UnityProjectPath, release.PackageId) is { } blocker) throw new InvalidOperationException(blocker);
        if (WorkingCloneMount(install, release.PackageId) is { } mount)
            throw new InvalidOperationException($"{release.PackageId} is installed as an editable working copy in {RelativeTo(install.UnityProjectPath, mount.FolderPath)}. Remove it first with '{Prefix}remove-package {release.PackageId}'.");
        StagedRelease staged = null!;
        await RunOperationAsync(async ct => staged = await _releasePackages.StageAsync(install.UnityProjectPath, release, Out.Progress, ct), $"Downloading {release.ZipName}" + Out.Ellipsis);
        bool approved;
        try
        {
            var source = UpmGitUrl.Parse($"{release.Repository}.git#{release.Tag}")!;
            approved = await review(new PackageReview(release.PackageId, staged.Folder, staged.Folder, source, null) { Package = staged.Package });
        }
        catch
        {
            ReleasePackageService.Discard(staged.Folder);
            throw;
        }
        if (!approved)
        {
            ReleasePackageService.Discard(staged.Folder);
            throw new DeclinedException();
        }
        await _releasePackages.CommitAsync(install, staged);
    }

    /// <summary>add-git for a release that carries a package zip.</summary>
    private async Task AddReleaseAsync(BasisInstall install, ReleasePackage release, bool force, bool assumeYes, bool noDeps)
    {
        var id = release.PackageId;
        var shipped = await LoadShippedPackagesAsync(install);
        if (shipped.IsIncluded(id) && ReleasePackageService.ReadMarker(install.UnityProjectPath, id) is null && !force)
            throw new InvalidOperationException($"{id} ships with Basis; replacing it could break the project. Add --force if you mean it.");
        await RefuseAdvisedAsync(id, release.Repository + ".git", id);
        var catalog = await LoadCatalogAsync();
        var listed = _catalogs.AllLatest(catalog).FirstOrDefault(p => p.Name.Equals(id, StringComparison.OrdinalIgnoreCase) && p.Url is { Length: > 0 } url && AdvisoryService.SameRepository(url, release.Repository + ".git"));
        var registry = listed is not null && !_unofficialIds.Contains(listed.Name);
        try { await InstallReleaseAsync(install, release, ReviewGate($"{id} isn't in the Basis registry, so nobody has checked it for you.", listed, registry, assumeYes)); }
        catch (DeclinedException)
        {
            Out.Warning($"Left {id} uninstalled.");
            return;
        }
        Out.Success($"Added {id} {release.Tag} from its release zip ({release.ZipName}) into Packages/{id}.");
        if (!noDeps) await InstallMissingDependenciesAsync(install, catalog, id, assumeYes, shipped, 0);
        await RemoveReplacedAsync(install, new[] { id }, catalog, shipped, assumeYes, noDeps);
    }
}
