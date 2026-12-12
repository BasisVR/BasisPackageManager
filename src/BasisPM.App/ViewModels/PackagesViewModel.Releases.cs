using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BasisPM.App.Localization;
using BasisPM.Core;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed partial class PackagesViewModel
{
    /// <summary>The newest published release (or release-like tag) of a repo, falling back to its newest prerelease, or
    /// null when it has never published one. Only then does a plain repository link install the default branch.</summary>
    private async Task<string?> LatestReleaseTagAsync(UpmGitUrl repo, string? token)
    {
        var versions = await _versionService.GetVersionsAsync(repo.ToManifestUrl(null, repo.Path), token);
        return versions.LatestStable?.Ref ?? versions.Options.FirstOrDefault(o => o.Kind != VersionKind.Branch && o.Ref is not null)?.Ref;
    }

    /// <summary>The package zip a release carries, when the link (or a catalog entry pinned to one) names a release.</summary>
    private async Task<ReleasePackage?> FindReleasePackageAsync(string owner, string repo, string? tag, string? packageId)
    {
        try { return await _releasePackages.FindAsync(owner, repo, tag, packageId, await CheckTokenAsync()); }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Looking for a package zip on {owner}/{repo} {tag}", ex);
            return null;
        }
    }

    /// <summary>Installs a package zip from a GitHub release into Packages/&lt;id&gt; after the same review a clone gets.</summary>
    private async Task<bool> InstallReleaseNowAsync(BasisInstall target, ReleasePackage release, InstallOrigin origin, CatalogPackageVersion? entry = null, string? claimedName = null)
    {
        var id = release.PackageId;
        var label = entry?.DisplayName is { Length: > 0 } name ? name : id;
        var key = QueueKey(target, id);
        if (IsIncluded(id) && ReferenceEquals(target, _install) && ReleasePackageService.ReadMarker(target.UnityProjectPath, id) is null || ReleasePackageService.Blocker(target.UnityProjectPath, id) is not null)
        {
            SetStatus(L.Tr("packages.status.embeddedConflict", label), StatusKind.Error, target.DisplayName, key: key);
            return false;
        }
        if (RefuseAdvised(target, id, release.Repository, label)) return false;
        if (WorkingCloneMount(target, id) is not null)
        {
            if (!await ConfirmDiscardEditsAsync(target, id, label)) return false;
            var swap = await _mountService.UnmountAsync(target, id, restoreManifest: false);
            if (!swap.Ok) throw new InvalidOperationException(swap.Error ?? L.Tr("develop.status.swapBackFailed"));
        }

        var staged = await _releasePackages.StageAsync(target.UnityProjectPath, release, line => Avalonia.Threading.Dispatcher.UIThread.Post(() => ReportCloneProgress(line)));
        bool approved;
        try
        {
            var source = UpmGitUrl.Parse($"{release.Repository}.git#{release.Tag}")!;
            approved = await ReviewGate(target, origin, entry, claimedName)(new PackageReview(id, staged.Folder, staged.Folder, source, null) { Package = staged.Package });
        }
        catch
        {
            ReleasePackageService.Discard(staged.Folder);
            throw;
        }
        if (!approved)
        {
            ReleasePackageService.Discard(staged.Folder);
            throw new ReviewDeclinedException();
        }
        await _releasePackages.CommitAsync(target, staged);
        _mountEditedIds.Remove(id);
        _mountEditSummaries.Remove(id);
        await ReloadManifestAsync(target);
        NoteInstalled(target, id);

        var package = staged.Package;
        var needs = (package.Dependencies ?? new Dictionary<string, string>())
            .Concat((package.VpmDependencies ?? new Dictionary<string, string>()).Where(v => package.Dependencies?.ContainsKey(v.Key) != true))
            .ToList();
        if (needs.Count > 0)
        {
            await InstallCatalogDependenciesAsync(target, id, needs.Select(d => (d.Key, SemVer.TryParse(d.Value, out _) ? ">=" + d.Value.Trim() : d.Value)),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id });
        }
        SetStatus(L.Tr("packages.status.installedRelease", string.IsNullOrWhiteSpace(package.DisplayName) ? id : package.DisplayName, release.Tag, target.DisplayName),
            StatusKind.Success, target.DisplayName, key: key);
        RefreshInstalled();
        return true;
    }

    private Task InstallReleaseAsync(BasisInstall target, ReleasePackage release, InstallOrigin origin, CatalogPackageVersion? entry = null, string? claimedName = null) =>
        PackageWorkAsync(target, release.PackageId, L.Tr("packages.status.installingNow", entry?.DisplayName ?? release.PackageId), async () =>
        {
            var key = QueueKey(target, release.PackageId);
            IsBusy = true;
            try { await InstallReleaseNowAsync(target, release, origin, entry, claimedName); }
            catch (ReviewDeclinedException)
            {
                SetStatus(L.Tr("packages.status.reviewDeclined", entry?.DisplayName ?? release.PackageId), StatusKind.Info, target.DisplayName, key: key);
                RefreshInstalled();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Installing {release.PackageId} from {release.ZipUrl}", ex);
                SetStatus(L.Tr("packages.status.installError", ex.Message), StatusKind.Error, target.DisplayName, () => InstallReleaseAsync(target, release, origin, entry, claimedName), key);
            }
            finally { IsBusy = false; }
        }, alwaysQueue: true);
}
