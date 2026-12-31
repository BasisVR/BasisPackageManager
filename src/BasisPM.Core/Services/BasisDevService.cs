using System.Text.Json;
using System.Text.RegularExpressions;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed class BasisDevService
{
    private const int HistorySearchDepth = 2000;
    private const int PackageSearchDepth = 4;
    private static readonly HashSet<string> CommonSkippedFolders = new(StringComparer.OrdinalIgnoreCase) { "obj", "bin", "node_modules" };
    private static readonly Regex CommitSha = new("^[0-9a-fA-F]{7,64}$", RegexOptions.CultureInvariant);

    private readonly GitService _git;
    private readonly ProjectService _projects;
    private readonly MountRegistry _registry;
    private readonly MountService _mounts;
    private readonly ServerPackageService _serverPackages;
    private readonly PackageUpdateService _updates;

    public BasisDevService(GitService git, ProjectService projects, MountRegistry registry, MountService mounts, PackageUpdateService? updates = null)
    {
        _git = git;
        _projects = projects;
        _registry = registry;
        _mounts = mounts;
        _serverPackages = new ServerPackageService(git);
        _updates = updates ?? new PackageUpdateService(git, mounts, registry);
    }

    public Func<PackageUpdateTarget, CancellationToken, Task<bool>>? ApproveUpdate { get; set; }

    public BasisDevReport Scan(BasisInstall install) => Classify(install, install.Manifest.Dependencies, null);

    public async Task<BasisDevReport> ScanAsync(BasisInstall install, bool compare = true, CancellationToken ct = default)
    {
        var manifest = await LoadDependenciesAsync(install, ct).ConfigureAwait(false);
        var tracked = await TrackedPackageFoldersAsync(install, ct).ConfigureAwait(false);
        var report = Classify(install, manifest, tracked);
        if (!_git.IsAvailable) return report;

        var packages = new List<BasisDevPackage>(report.Packages.Count);
        foreach (var package in report.Packages)
        {
            ct.ThrowIfCancellationRequested();
            var current = package;
            if (current.CloneExists && current.PackageRoot is null)
                current = current with { PackageRoot = FindPackageRoot(current.CloneFolder!, current.Id, current.Sidecar?.Upstream.Path ?? UpmGitUrl.Parse(current.RecordOriginal)?.Path, null, SkippedFolders(install.Engine), deep: true) };
            if (current.CloneExists && current.Sidecar is null)
                current = current with { Proposed = await ProposeAsync(install, current, ct).ConfigureAwait(false) };
            if (compare && (current.Issues.Contains(BasisDevIssueKind.Shadowed)))
                current = current with { Comparison = await CompareAsync(install, current, ct).ConfigureAwait(false) };
            packages.Add(current);
        }
        return report with { Packages = packages };
    }

    public async Task<BasisDevResult> ApplyAsync(BasisInstall install, string packageId, BasisDevAction action, bool force = false, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var package = (await ScanAsync(install, compare: false, ct).ConfigureAwait(false)).Find(packageId);
        if (package is null) return BasisDevResult.Fail($"{packageId} isn't part of this project.");
        if (!package.Actions.Contains(action) && !(action == BasisDevAction.Release && package.CloneExists))
            return BasisDevResult.Fail($"{Describe(action)} doesn't apply to {package.Id} right now.");
        try
        {
            return action switch
            {
                BasisDevAction.Record => await RecordAsync(install, package, ct).ConfigureAwait(false),
                BasisDevAction.Prune => Prune(install, package),
                BasisDevAction.UseClone => await UseCloneAsync(install, package, force, ct).ConfigureAwait(false),
                BasisDevAction.Release => await ReleaseAsync(install, package, force, ct).ConfigureAwait(false),
                BasisDevAction.Restore => await RestoreAsync(install, package, ct).ConfigureAwait(false),
                BasisDevAction.Reclone => await RecloneAsync(install, package, onProgress, ct).ConfigureAwait(false),
                BasisDevAction.Move => await MoveAsync(install, package, ct).ConfigureAwait(false),
                BasisDevAction.Switch => await SwitchAsync(install, package, onProgress, ct).ConfigureAwait(false),
                _ => BasisDevResult.Fail($"{Describe(action)} isn't supported."),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            DiagnosticLog.Write($"Applying {action} to {package.Id}", ex);
            return BasisDevResult.Fail($"{Describe(action)} failed for {package.Id}: {ex.Message}");
        }
    }

    public async Task<BasisDevResult> ReconcileAsync(BasisInstall install, CancellationToken ct = default)
    {
        var report = await ScanAsync(install, compare: false, ct).ConfigureAwait(false);
        int recorded = 0, pruned = 0;
        var problems = new List<string>();
        foreach (var package in report.Packages)
        {
            var record = package.Actions.Contains(BasisDevAction.Record);
            if (!record && !package.Actions.Contains(BasisDevAction.Prune)) continue;
            BasisDevResult result;
            try { result = record ? await RecordAsync(install, package, ct).ConfigureAwait(false) : Prune(install, package); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                DiagnosticLog.Write($"Reconciling {package.Id}", ex);
                result = BasisDevResult.Fail($"{package.Id}: {ex.Message}");
            }
            if (!result.Ok) problems.Add(result.Message);
            else if (record) recorded++;
            else pruned++;
        }
        var summary = $"Recorded {recorded} clone(s) and forgot {pruned} stale mount record(s).";
        return problems.Count == 0 ? BasisDevResult.Success(summary) : BasisDevResult.Fail(summary + " " + string.Join(" ", problems));
    }

    public static string Describe(BasisDevAction action) => action switch
    {
        BasisDevAction.Record => "Record",
        BasisDevAction.Prune => "Forget",
        BasisDevAction.UseClone => "Restore",
        BasisDevAction.Release => "Delete clone",
        BasisDevAction.Restore => "Restore",
        BasisDevAction.Reclone => "Clone again",
        BasisDevAction.Move => "Move to " + BasisDevStore.FolderName,
        BasisDevAction.Switch => "Use the listed version",
        _ => action.ToString(),
    };

    private BasisDevReport Classify(BasisInstall install, IReadOnlyDictionary<string, string> manifest, IReadOnlySet<string>? trackedFolders)
    {
        var project = install.ProjectPath;
        var layout = install.Layout;
        var embedded = new Dictionary<string, LocalPackage>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in _projects.ListEmbeddedPackages(layout)) embedded.TryAdd(package.Id, package);
        var sidecars = new Dictionary<string, BasisDevSidecar>(StringComparer.OrdinalIgnoreCase);
        foreach (var sidecar in BasisDevStore.List(layout)) sidecars.TryAdd(sidecar.Package, sidecar);
        var listed = BasisPackagesStore.Read(layout);
        var records = new Dictionary<string, MountRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in _registry.ForInstall(project)) records[record.PackageId] = record;
        var clones = BasisDevStore.ListClones(layout);

        var ids = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        ids.UnionWith(manifest.Keys);
        ids.UnionWith(embedded.Keys);
        ids.UnionWith(sidecars.Keys);
        ids.UnionWith(listed.Keys);
        ids.UnionWith(records.Keys);
        ids.UnionWith(clones.Keys);

        var skippedFolders = SkippedFolders(install.Engine);
        var packages = new List<BasisDevPackage>(ids.Count);
        foreach (var id in ids)
        {
            manifest.TryGetValue(id, out var value);
            embedded.TryGetValue(id, out var local);
            sidecars.TryGetValue(id, out var sidecar);
            listed.TryGetValue(id, out var entry);
            records.TryGetValue(id, out var record);
            clones.TryGetValue(id, out var looseClone);
            packages.Add(Classify(layout, id, value, local, sidecar, entry, record, looseClone, trackedFolders, skippedFolders));
        }
        return new BasisDevReport(project, packages);
    }

    private BasisDevPackage Classify(ProjectLayout layout, string id, string? value, LocalPackage? local, BasisDevSidecar? sidecar, BasisPackageEntry? entry, MountRecord? record, string? looseClone, IReadOnlySet<string>? trackedFolders, IReadOnlySet<string> skippedFolders)
    {
        var project = layout.Root;
        var recorded = sidecar;
        sidecar ??= entry is null ? null : BasisPackagesStore.SidecarFor(layout, id, entry);
        var candidates = new[] { sidecar is null ? null : BasisDevStore.ResolveFolder(layout, sidecar.Folder), record?.FolderPath, looseClone };
        var cloneFolder = candidates.FirstOrDefault(MountService.IsWorkingClone) ?? candidates.FirstOrDefault(c => c is not null);
        if (cloneFolder is null && local is not null && trackedFolders is not null && !trackedFolders.Contains(local.FolderName) && MountService.IsWorkingClone(local.FolderPath))
            cloneFolder = local.FolderPath;

        var cloneExists = MountService.IsWorkingClone(cloneFolder);
        var embeddedIsClone = cloneExists && local is not null && SamePath(local.FolderPath, cloneFolder!);
        var target = LocalTarget(layout, value);
        var pointsAtClone = cloneFolder is not null && target is not null && IsInside(target, cloneFolder);
        var cloneActive = cloneExists && (embeddedIsClone || (local is null && pointsAtClone));
        var tracked = local is not null && !embeddedIsClone && (trackedFolders?.Contains(local.FolderName) ?? !MountService.IsWorkingClone(local.FolderPath));

        var source = local is not null
            ? embeddedIsClone ? PackageSourceKind.DevClone : tracked ? PackageSourceKind.ProjectRepo : PackageSourceKind.LocalFolder
            : SourceOf(value, pointsAtClone);

        var issues = new List<BasisDevIssueKind>();
        if (cloneExists)
        {
            if (!cloneActive) issues.Add(local is not null ? BasisDevIssueKind.Shadowed : BasisDevIssueKind.Detached);
            if (sidecar is null) issues.Add(BasisDevIssueKind.Unrecorded);
            else if (entry is null && cloneActive && BasisDevStore.IsCloneFolder(layout, cloneFolder) && !string.IsNullOrWhiteSpace(sidecar.Upstream.Url)) issues.Add(BasisDevIssueKind.Unlisted);
            if (embeddedIsClone && (sidecar is not null || record is not null)) issues.Add(BasisDevIssueKind.InPackages);
            if (entry is not null && recorded is not null && DiffersFromListed(recorded.Upstream, entry)) issues.Add(BasisDevIssueKind.VersionMismatch);
        }
        else if ((sidecar is not null || record is not null) && cloneFolder is not null)
        {
            var vanished = local is null && value is null && SamePath(cloneFolder, Path.Combine(layout.Packages, id));
            issues.Add(pointsAtClone || vanished || entry is not null ? BasisDevIssueKind.MissingClone : BasisDevIssueKind.StaleRecord);
        }

        return new BasisDevPackage
        {
            Id = id,
            Source = source,
            ManifestValue = value,
            EmbeddedFolder = local?.FolderPath,
            EmbeddedTracked = tracked,
            Sidecar = sidecar,
            Listed = entry,
            RecordFolder = record?.FolderPath,
            RecordOriginal = string.IsNullOrWhiteSpace(record?.OriginalManifestValue) ? null : record.OriginalManifestValue,
            CloneFolder = cloneFolder,
            CloneExists = cloneExists,
            CloneActive = cloneActive,
            PackageRoot = cloneExists ? FindPackageRoot(cloneFolder!, id, sidecar?.Upstream.Path ?? UpmGitUrl.Parse(record?.OriginalManifestValue)?.Path, pointsAtClone ? target : null, skippedFolders, deep: false) : null,
            Issues = issues,
        };
    }

    public static bool DiffersFromListed(BasisDevUpstream upstream, BasisPackageEntry entry)
    {
        if (!PackageUpdateService.SameRepository(upstream.Url, entry.Url)) return true;
        if (!string.Equals(Blank(upstream.Ref), Blank(entry.Ref), StringComparison.Ordinal)) return true;
        return Blank(upstream.Commit) is { } mine && Blank(entry.Commit) is { } listed && !string.Equals(mine, listed, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<BasisDevResult> RestoreAllAsync(BasisInstall install, bool switchListed, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var report = await ScanAsync(install, compare: false, ct).ConfigureAwait(false);
        int restored = 0, switched = 0;
        var problems = new List<string>();
        var recloning = report.Packages
            .Where(p => p.Issues.Contains(BasisDevIssueKind.MissingClone) && p.Actions.Contains(BasisDevAction.Reclone))
            .Select(p => (Url: p.Upstream?.Url is { Length: > 0 } recorded ? recorded : UpmGitUrl.Parse(p.OriginalManifestValue)?.CloneUrl, Ref: p.Upstream?.Commit ?? p.Upstream?.Ref ?? UpmGitUrl.Parse(p.OriginalManifestValue)?.Ref))
            .Where(p => !string.IsNullOrWhiteSpace(p.Url))
            .DistinctBy(p => p.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (recloning.Count > 1 && _git.IsAvailable)
        {
            await Parallel.ForEachAsync(recloning, new ParallelOptions { MaxDegreeOfParallelism = PackageBatchInstaller.DefaultConcurrency, CancellationToken = ct },
                async (item, token) => await _git.WarmCacheAsync(item.Url!, item.Ref, null, token).ConfigureAwait(false)).ConfigureAwait(false);
        }
        foreach (var package in report.Packages)
        {
            ct.ThrowIfCancellationRequested();
            BasisDevAction? action = package.Issues.Contains(BasisDevIssueKind.MissingClone) && package.Actions.Contains(BasisDevAction.Reclone) ? BasisDevAction.Reclone
                : switchListed && package.Actions.Contains(BasisDevAction.Switch) ? BasisDevAction.Switch
                : null;
            if (action is null) continue;
            onProgress?.Invoke((action == BasisDevAction.Reclone ? "Cloning " : "Switching ") + package.Id + "…");
            var result = await ApplyAsync(install, package.Id, action.Value, false, onProgress, ct).ConfigureAwait(false);
            if (!result.Ok) problems.Add(result.Message);
            else if (action == BasisDevAction.Reclone) restored++;
            else switched++;
        }
        var summary = restored == 0 && switched == 0 && problems.Count == 0
            ? "Every listed package is already here."
            : $"Cloned {restored} missing package(s) and moved {switched} to the version {BasisPackagesStore.FileName} lists.";
        return problems.Count == 0 ? BasisDevResult.Success(summary) : BasisDevResult.Fail(summary + " " + string.Join(" ", problems));
    }

    private async Task<BasisDevResult> SwitchAsync(BasisInstall install, BasisDevPackage package, Action<string>? onProgress, CancellationToken ct)
    {
        if (package.Listed is not { } entry) return BasisDevResult.Fail($"{package.Id} isn't listed in {BasisPackagesStore.FileName}.");
        var request = new PackageUpdateRequest(entry.Ref, entry.Url, entry.Commit, entry.ForkOf, ReplaceForkOf: true);
        var result = await _updates.UpdateCloneAsync(install, package.Id, request, ApproveUpdate, onProgress, ct).ConfigureAwait(false);
        return result.Ok ? BasisDevResult.Success(result.Message) : BasisDevResult.Fail(result.Message);
    }

    private static PackageSourceKind SourceOf(string? value, bool pointsAtClone)
    {
        if (string.IsNullOrWhiteSpace(value)) return PackageSourceKind.None;
        if (pointsAtClone) return PackageSourceKind.DevClone;
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return IsTarball(value) ? PackageSourceKind.Tarball : PackageSourceKind.LocalPath;
        return UpmGitUrl.Parse(value) is not null ? PackageSourceKind.Git : PackageSourceKind.Registry;
    }

    private async Task<BasisDevResult> RecordAsync(BasisInstall install, BasisDevPackage package, CancellationToken ct)
    {
        var sidecar = package.Sidecar ?? package.Proposed;
        if (sidecar is null) return BasisDevResult.Fail($"Couldn't work out where {package.Id} comes from, so it wasn't recorded.");
        if (package.Sidecar is null)
        {
            sidecar.Recorded = DateTimeOffset.UtcNow;
            BasisDevStore.Write(install.Layout, sidecar);
        }
        ExcludeFromProject(install, package.CloneFolder);
        var listed = package.Listed is null && package.CloneActive && await ListAsync(install, package.Id, package.CloneFolder, sidecar.Upstream, ct).ConfigureAwait(false);
        return BasisDevResult.Success($"Recorded {package.Id}: {DescribeUpstream(sidecar.Upstream)}" + (listed ? $", listed in {BasisPackagesStore.FileName}." : "."));
    }

    private async Task<bool> ListAsync(BasisInstall install, string id, string? cloneFolder, BasisDevUpstream upstream, CancellationToken ct)
    {
        if (cloneFolder is null || !BasisDevStore.IsCloneFolder(install.Layout, cloneFolder) || string.IsNullOrWhiteSpace(upstream.Url)) return false;
        var listed = new BasisDevUpstream { Url = upstream.Url, Ref = upstream.Ref, Path = upstream.Path, Commit = upstream.Commit ?? await _git.ResolveCommitAsync(cloneFolder, "HEAD", ct).ConfigureAwait(false) };
        BasisPackagesStore.Set(install.Layout, id, BasisPackagesStore.EntryFor(listed, BasisDevStore.PackageRoot(cloneFolder, upstream.Path)));
        return true;
    }

    private BasisDevResult Prune(BasisInstall install, BasisDevPackage package)
    {
        _mounts.Forget(install, package.Id, package.CloneFolder);
        return BasisDevResult.Success($"Forgot the stale mount record for {package.Id}; {RelativeTo(install, package.CloneFolder)} was left as it is.");
    }

    private async Task<BasisDevResult> UseCloneAsync(BasisInstall install, BasisDevPackage package, bool force, CancellationToken ct)
    {
        if (package.CloneFolder is null || package.PackageRoot is null) return BasisDevResult.Fail($"No package.json for {package.Id} was found in its clone.");
        if (package.EmbeddedFolder is not null) return BasisDevResult.Fail($"{RelativeTo(install, package.EmbeddedFolder)} takes precedence over the clone. Delete one of them first.");
        if (!IsSafeCloneFolder(install, package.CloneFolder)) return BasisDevResult.Fail($"{package.CloneFolder} is outside this project's {install.Layout.PackagesRelative} and {install.Layout.WorkspaceName} folders.");

        var layout = install.Layout;
        var line = BasisDevStore.ManifestLine(layout, package.PackageRoot);
        var manifest = await LoadManifestAsync(install, ct).ConfigureAwait(false);
        manifest.Dependencies.TryGetValue(package.Id, out var previous);
        if (!force && !string.IsNullOrWhiteSpace(previous) && string.Equals(previous, await CommittedLineAsync(install, package.Id, ct).ConfigureAwait(false), StringComparison.Ordinal))
            return BasisDevResult.Fail($"The project has committed {package.Id} as {previous}. Restoring the clone changes that line in {install.Engine.ManifestRelativePath} until you delete the clone, so don't commit {install.Engine.ManifestRelativePath} in the meantime.", needsForce: true);
        manifest.Dependencies[package.Id] = line;
        await SaveManifestAsync(install, manifest, ct).ConfigureAwait(false);
        install.Manifest = manifest;

        var sidecar = package.Sidecar ?? package.Proposed ?? new BasisDevSidecar
        {
            Package = package.Id,
            Folder = BasisDevStore.RelativeFolder(install.ProjectPath, package.CloneFolder),
            Tool = BasisDevStore.ToolName,
        };
        var previousTarget = LocalTarget(layout, previous);
        if (!string.IsNullOrWhiteSpace(previous) && (previousTarget is null || !IsInside(previousTarget, package.CloneFolder)))
            sidecar.Manifest.Original = previous;
        sidecar.Manifest.Mounted = line;
        sidecar.Recorded = DateTimeOffset.UtcNow;
        BasisDevStore.Write(layout, sidecar);
        ExcludeFromProject(install, package.CloneFolder);
        var note = await TryListAsync(install, package.Id, package.CloneFolder, sidecar.Upstream, ct).ConfigureAwait(false);
        return BasisDevResult.Success($"{package.Id} now loads from {RelativeTo(install, package.PackageRoot)}.{note}");
    }

    private async Task<BasisDevResult> ReleaseAsync(BasisInstall install, BasisDevPackage package, bool force, CancellationToken ct)
    {
        if (!package.CloneExists || package.CloneFolder is null) return BasisDevResult.Fail($"{package.Id} has no clone to delete.");
        if (!IsSafeCloneFolder(install, package.CloneFolder)) return BasisDevResult.Fail($"{package.CloneFolder} is outside this project's {install.Layout.PackagesRelative} and {install.Layout.WorkspaceName} folders, so it was left alone.");
        var folder = RelativeTo(install, package.CloneFolder);
        if (!force && await _mounts.HasLocalWorkAsync(package.CloneFolder, ct).ConfigureAwait(false))
            return BasisDevResult.Fail($"{folder} has uncommitted or unpushed work. Delete it anyway to lose that work.", needsForce: true);

        var target = LocalTarget(install.Layout, package.ManifestValue);
        var pointsAtClone = target is not null && IsInside(target, package.CloneFolder);
        var shadowed = package.EmbeddedFolder is not null && !SamePath(package.EmbeddedFolder, package.CloneFolder);
        var restore = !shadowed && (package.CloneActive || pointsAtClone);
        var line = restore ? await RestoreLineAsync(install, package, ct).ConfigureAwait(false) : null;
        var result = await _mounts.UnmountAsync(install, package.Id, restore, package.CloneFolder, line, ct).ConfigureAwait(false);
        if (!result.Ok) return BasisDevResult.Fail(result.Error ?? $"Couldn't delete {folder}.");

        if (shadowed && pointsAtClone)
        {
            var manifest = await LoadManifestAsync(install, ct).ConfigureAwait(false);
            if (manifest.Dependencies.Remove(package.Id))
            {
                await SaveManifestAsync(install, manifest, ct).ConfigureAwait(false);
                install.Manifest = manifest;
            }
        }
        return BasisDevResult.Success(restore
            ? $"Deleted {folder}; {package.Id} is back on {install.Manifest.Dependencies.GetValueOrDefault(package.Id)}."
            : $"Deleted {folder}; {package.Id} still loads from {DescribeSource(install, package)}.");
    }

    private async Task<BasisDevResult> RestoreAsync(BasisInstall install, BasisDevPackage package, CancellationToken ct)
    {
        var line = await RestoreLineAsync(install, package, ct).ConfigureAwait(false) ?? package.Upstream?.ManifestUrl;
        var manifest = await LoadManifestAsync(install, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(line)) manifest.Dependencies[package.Id] = line;
        else manifest.Dependencies.Remove(package.Id);
        await SaveManifestAsync(install, manifest, ct).ConfigureAwait(false);
        install.Manifest = manifest;
        _mounts.Forget(install, package.Id, package.CloneFolder);
        return BasisDevResult.Success(string.IsNullOrWhiteSpace(line)
            ? $"Removed the broken manifest line for {package.Id}; its original source wasn't recorded."
            : $"{package.Id} is back on {line}.");
    }

    private async Task<BasisDevResult> RecloneAsync(BasisInstall install, BasisDevPackage package, Action<string>? onProgress, CancellationToken ct)
    {
        var folder = package.CloneFolder;
        if (folder is null || !IsSafeCloneFolder(install, folder)) return BasisDevResult.Fail($"{package.Id} has no clone folder inside this project.");
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) return BasisDevResult.Fail($"{RelativeTo(install, folder)} already exists and isn't empty.");
        if (!_git.IsAvailable) return BasisDevResult.Fail("Git was not found on PATH.");

        var original = UpmGitUrl.Parse(package.OriginalManifestValue);
        var url = package.Upstream?.Url is { Length: > 0 } recorded ? recorded : original?.CloneUrl;
        if (string.IsNullOrWhiteSpace(url)) return BasisDevResult.Fail($"The upstream of {package.Id} wasn't recorded, so it can't be cloned again.");
        var gitRef = package.Upstream?.Ref ?? package.Upstream?.Commit ?? original?.Ref;
        var clone = await install.Engine.Checkouts.ClonePackageAsync(_git, url, folder, gitRef, package.Upstream?.Path ?? original?.Path, onProgress, ct).ConfigureAwait(false);
        var pinned = package.Upstream?.Commit;
        var moved = "";
        if (clone.Ok && pinned is { Length: >= 7 } && await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false) is { } head && !PackageScanService.SameCommit(head, pinned))
        {
            var checkout = await _git.CheckoutDetachedAsync(folder, pinned, ct).ConfigureAwait(false);
            clone = checkout.Ok ? clone : new GitResult(false, checkout.Code, $"{gitRef ?? "its default branch"} now points at {PackageScanService.ShortCommit(head)}, not the recorded {PackageScanService.ShortCommit(pinned)}, and that commit is no longer in the repository. Its history was rewritten, so check the package before installing it again.");
            if (checkout.Ok) moved = $" {gitRef ?? "Its default branch"} has moved on to {PackageScanService.ShortCommit(head)}, so the recorded {PackageScanService.ShortCommit(pinned)} was checked out.";
        }
        if (!clone.Ok)
        {
            try { if (Directory.Exists(folder)) await BasisInstallService.DeleteFolderAsync(folder).ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticLog.Write($"Cleaning up the failed clone {folder}", ex); }
            return BasisDevResult.Fail($"Clone failed: {clone.Output}");
        }

        var sidecar = package.Sidecar ?? new BasisDevSidecar
        {
            Package = package.Id,
            Folder = BasisDevStore.RelativeFolder(install.ProjectPath, folder),
            Upstream = new BasisDevUpstream { Url = url, Ref = original?.Ref, Path = original?.Path },
            Manifest = new BasisDevManifestLine { Original = package.OriginalManifestValue, Mounted = package.ManifestValue },
            Tool = BasisDevStore.ToolName,
        };
        sidecar.Upstream.Commit = await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false);
        sidecar.Recorded = DateTimeOffset.UtcNow;
        BasisDevStore.Write(install.Layout, sidecar);
        ExcludeFromProject(install, folder);
        var note = package.Listed is null && LocalTarget(install.Layout, package.ManifestValue) is { } target && IsInside(target, folder)
            ? await TryListAsync(install, package.Id, folder, sidecar.Upstream, ct).ConfigureAwait(false) : "";
        return BasisDevResult.Success($"Cloned {package.Id} again into {RelativeTo(install, folder)}.{moved}{note}");
    }

    private async Task<BasisDevResult> MoveAsync(BasisInstall install, BasisDevPackage package, CancellationToken ct)
    {
        var project = install.ProjectPath;
        var from = package.CloneFolder;
        if (!package.CloneExists || from is null || package.PackageRoot is null) return BasisDevResult.Fail($"{package.Id} has no clone to move.");
        if (!IsSafeCloneFolder(install, from)) return BasisDevResult.Fail($"{from} is outside this project's {install.Layout.PackagesRelative} and {install.Layout.WorkspaceName} folders, so it was left alone.");
        if (!BasisDevStore.IsValidId(package.Id)) return BasisDevResult.Fail($"\"{package.Id}\" can't be used as a folder name.");
        var layout = install.Layout;
        var to = BasisDevStore.CloneFolder(layout, package.Id);
        if (SamePath(from, to)) return BasisDevResult.Fail($"{package.Id} is already in {BasisDevStore.FolderName}.");
        if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any()) return BasisDevResult.Fail($"{RelativeTo(install, to)} already exists. Move or delete it, then try again.");
        if (await Task.Run(() => MountService.DeleteBlocker(project, from, install.Engine), ct).ConfigureAwait(false) is { } blocker)
            return BasisDevResult.Fail($"Couldn't move {RelativeTo(install, from)}: {blocker}");

        var line = BasisDevStore.ManifestLine(layout, Path.GetFullPath(Path.Combine(to, Path.GetRelativePath(from, package.PackageRoot))));
        var manifest = await LoadManifestAsync(install, ct).ConfigureAwait(false);
        manifest.Dependencies.TryGetValue(package.Id, out var previous);
        manifest.Dependencies[package.Id] = line;
        try
        {
            if (Directory.Exists(to)) Directory.Delete(to);
            Directory.CreateDirectory(BasisDevStore.Root(layout));
            Directory.Move(from, to);
            await SaveManifestAsync(install, manifest, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            DiagnosticLog.Write($"Moving {from} to {to}", ex);
            try { if (Directory.Exists(to) && !Directory.Exists(from)) Directory.Move(to, from); }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            { DiagnosticLog.Write($"Restoring {from} after a failed move", rollback); }
            if (ex is OperationCanceledException) throw;
            var reason = OperatingSystem.IsWindows() && install.IsEditorOpen() ? $"{ex.Message} Close {install.Engine.Name}, then try again." : ex.Message;
            return BasisDevResult.Fail($"Couldn't move {RelativeTo(install, from)} to {RelativeTo(install, to)}: {reason}");
        }
        install.Manifest = manifest;

        var sidecar = package.Sidecar ?? package.Proposed ?? new BasisDevSidecar { Package = package.Id, Tool = BasisDevStore.ToolName };
        sidecar.Folder = BasisDevStore.RelativeFolder(project, to);
        sidecar.Manifest.Original ??= package.RecordOriginal ?? (previous is { Length: > 0 } && LocalTarget(layout, previous) is null ? previous : null);
        sidecar.Manifest.Mounted = line;
        sidecar.Recorded ??= DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(sidecar.Upstream.Url) && UpmGitUrl.Parse(sidecar.Manifest.Original) is { } original)
            sidecar.Upstream = new BasisDevUpstream { Url = original.CloneUrl, Ref = original.Ref, Path = original.Path };
        BasisDevStore.Write(layout, sidecar);
        if (_registry.Find(project, package.Id) is { } record) _registry.Add(record with { FolderPath = to });
        GitExclude.Remove(install.RepoRoot, from, _git.GetCommonGitDir);
        ExcludeFromProject(install, to);
        var notes = await TryListAsync(install, package.Id, to, sidecar.Upstream, ct).ConfigureAwait(false) + await RelinkServerAsync(install, package.Id, from, to, ct).ConfigureAwait(false);
        return BasisDevResult.Success($"Moved {RelativeTo(install, from)} to {RelativeTo(install, to)}; {install.Engine.ManifestRelativePath} loads {package.Id} from {line}.{notes}");
    }

    private async Task<string> TryListAsync(BasisInstall install, string id, string folder, BasisDevUpstream upstream, CancellationToken ct)
    {
        try
        {
            await ListAsync(install, id, folder, upstream, ct).ConfigureAwait(false);
            return "";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            DiagnosticLog.Write($"Listing {id} in {BasisPackagesStore.FileName}", ex);
            return $" It isn't listed in {BasisPackagesStore.FileName} yet: {ex.Message}";
        }
    }

    private async Task<string> RelinkServerAsync(BasisInstall install, string id, string from, string to, CancellationToken ct)
    {
        try
        {
            if (!ServerPackageService.HasServer(install.RepoRoot) || !_serverPackages.LoadLinks(install.RepoRoot).TryGetValue(id, out var link) || !IsInside(link, from)) return "";
            var moved = Path.GetFullPath(Path.Combine(to, Path.GetRelativePath(from, link)));
            var result = await _serverPackages.LinkAsync(install.RepoRoot, id, moved, ct).ConfigureAwait(false);
            return result.Ok ? $" The Basis Server builds it from {RelativeTo(install, moved)} now." : $" The Basis Server still points at the old folder: {result.Message}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Relinking the Basis Server side of {id}", ex);
            return $" The Basis Server still points at the old folder: {ex.Message}";
        }
    }

    private async Task<BasisDevSidecar?> ProposeAsync(BasisInstall install, BasisDevPackage package, CancellationToken ct)
    {
        var clone = package.CloneFolder!;
        var relative = BasisDevStore.RelativeFolder(install.ProjectPath, clone);
        if (BasisDevStore.ResolveFolder(install.Layout, relative) is null) return null;
        try
        {
            var origin = await _git.GetRemoteUrlAsync(clone, "origin", ct).ConfigureAwait(false);
            var original = UpmGitUrl.Parse(package.RecordOriginal);
            var url = UpmGitUrl.Parse(origin)?.CloneUrl ?? (GitUrlPolicy.IsSafeUrl(origin) ? origin!.Trim() : null) ?? original?.CloneUrl ?? "";
            var branch = await _git.GetCurrentBranchAsync(clone, ct).ConfigureAwait(false);
            var gitRef = branch ?? (original?.Ref is { } pinned && !CommitSha.IsMatch(pinned) ? pinned : null);
            var path = package.PackageRoot is { } root ? GitPath(clone, root) : original?.Path;
            var target = LocalTarget(install.Layout, package.ManifestValue);
            var pointsAtClone = target is not null && IsInside(target, clone);
            var line = package.RecordOriginal
                ?? (!pointsAtClone && UpmGitUrl.Parse(package.ManifestValue) is not null ? package.ManifestValue : null)
                ?? (UpmGitUrl.Parse(url) is { } parsed ? parsed.ToManifestUrl(gitRef, string.IsNullOrEmpty(path) ? null : path) : null);
            return new BasisDevSidecar
            {
                Package = package.Id,
                Folder = relative,
                Upstream = new BasisDevUpstream
                {
                    Url = url,
                    Ref = gitRef,
                    Path = string.IsNullOrEmpty(path) ? null : path,
                    Commit = await _git.ResolveCommitAsync(clone, "HEAD", ct).ConfigureAwait(false),
                },
                Manifest = new BasisDevManifestLine { Original = line, Mounted = pointsAtClone ? package.ManifestValue : null },
                Tool = BasisDevStore.ToolName,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Reading the upstream of {clone}", ex);
            return null;
        }
    }

    private async Task<BasisDevComparison?> CompareAsync(BasisInstall install, BasisDevPackage package, CancellationToken ct)
    {
        if (!install.IsGitRepo || !package.EmbeddedTracked || package.EmbeddedFolder is null || package.CloneFolder is null || package.PackageRoot is null) return null;
        var embeddedPath = GitPath(install.RepoRoot, package.EmbeddedFolder);
        var clonePath = GitPath(package.CloneFolder, package.PackageRoot);
        if (string.IsNullOrEmpty(embeddedPath) || clonePath is null) return null;
        try
        {
            if (await _git.IsPartialCloneAsync(package.CloneFolder, ct).ConfigureAwait(false)) return null;
            var embeddedTree = await _git.ResolveObjectAsync(install.RepoRoot, "HEAD:" + embeddedPath, ct).ConfigureAwait(false);
            var cloneTree = await _git.ResolveObjectAsync(package.CloneFolder, clonePath.Length == 0 ? "HEAD^{tree}" : "HEAD:" + clonePath, ct).ConfigureAwait(false);
            if (embeddedTree is null || cloneTree is null) return null;
            if (string.Equals(embeddedTree, cloneTree, StringComparison.OrdinalIgnoreCase))
                return new BasisDevComparison(true, 0, 0, 0, await _git.ResolveCommitAsync(package.CloneFolder, "HEAD", ct).ConfigureAwait(false));

            var ours = await _git.ListTreeBlobsAsync(install.RepoRoot, embeddedTree, ct).ConfigureAwait(false);
            var theirs = await _git.ListTreeBlobsAsync(package.CloneFolder, cloneTree, ct).ConfigureAwait(false);
            if (ours is null || theirs is null) return null;
            int added = 0, removed = 0, modified = 0;
            foreach (var (path, blob) in ours)
            {
                if (!theirs.TryGetValue(path, out var other)) added++;
                else if (!string.Equals(blob, other, StringComparison.OrdinalIgnoreCase)) modified++;
            }
            foreach (var path in theirs.Keys)
                if (!ours.ContainsKey(path)) removed++;
            var match = await _git.FindCommitWithTreeAsync(package.CloneFolder, clonePath, embeddedTree, HistorySearchDepth, ct).ConfigureAwait(false);
            return new BasisDevComparison(false, added, removed, modified, match);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Comparing {package.EmbeddedFolder} with {package.CloneFolder}", ex);
            return null;
        }
    }

    private async Task<string?> RestoreLineAsync(BasisInstall install, BasisDevPackage package, CancellationToken ct)
    {
        var original = package.OriginalManifestValue is { Length: > 0 } value && !value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? value : null;
        var committed = await CommittedLineAsync(install, package.Id, ct).ConfigureAwait(false);
        if (committed is null || original is null || string.Equals(committed, original, StringComparison.Ordinal)) return original ?? committed;
        var gitFolder = package.CloneFolder is null ? null : Path.Combine(package.CloneFolder, ".git");
        var cloned = gitFolder is not null && Directory.Exists(gitFolder) ? new DateTimeOffset(Directory.GetCreationTimeUtc(gitFolder), TimeSpan.Zero) : package.Sidecar?.Recorded;
        var changed = ManifestGitPath(install) is { } path ? await _git.GetLastCommitTimeAsync(install.RepoRoot, path, ct).ConfigureAwait(false) : null;
        return changed is { } committedAt && cloned is { } clonedAt && committedAt > clonedAt ? committed : original;
    }

    private async Task<string?> CommittedLineAsync(BasisInstall install, string packageId, CancellationToken ct)
    {
        if (!install.IsGitRepo || !_git.IsAvailable || ManifestGitPath(install) is not { } path) return null;
        try
        {
            var text = await _git.ShowFileAsync(install.RepoRoot, "HEAD", path, ct).ConfigureAwait(false);
            if (text is null) return null;
            return install.Engine.Manifest.ReadDependenciesFromText(text).GetValueOrDefault(packageId) is { Length: > 0 } committed &&
                !committed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? committed : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            DiagnosticLog.Write($"Reading the committed manifest line for {packageId}", ex);
            return null;
        }
    }

    private static string? ManifestGitPath(BasisInstall install) =>
        GitPath(install.RepoRoot, Path.Combine(install.ProjectPath, install.Engine.ManifestRelativePath)) is { Length: > 0 } path ? path : null;

    private async Task<IReadOnlyDictionary<string, string>> LoadDependenciesAsync(BasisInstall install, CancellationToken ct)
    {
        try { return (await LoadManifestAsync(install, ct).ConfigureAwait(false)).Dependencies; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Reading the manifest of {install.ProjectPath}", ex);
            return install.Manifest.Dependencies;
        }
    }

    private async Task<IReadOnlySet<string>?> TrackedPackageFoldersAsync(BasisInstall install, CancellationToken ct)
    {
        if (!install.IsGitRepo || !_git.IsAvailable) return null;
        var relative = GitPath(install.RepoRoot, install.Layout.Packages);
        if (relative is null) return null;
        try
        {
            var names = await _git.ListTreeNamesAsync(install.RepoRoot, relative.Length == 0 ? "HEAD^{tree}" : "HEAD:" + relative, ct).ConfigureAwait(false);
            return names is null ? null : new HashSet<string>(names, StringComparer.FromComparison(Platform.PathComparison()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Listing the packages tracked by {install.RepoRoot}", ex);
            return null;
        }
    }

    private static string? FindPackageRoot(string clone, string id, string? hintPath, string? manifestTarget, IReadOnlySet<string> skippedFolders, bool deep)
    {
        if (manifestTarget is not null && IsInside(manifestTarget, clone) && File.Exists(Path.Combine(manifestTarget, "package.json"))) return manifestTarget;
        if (BasisDevStore.PackageRoot(clone, hintPath) is { } hinted) return hinted;
        if (File.Exists(Path.Combine(clone, "package.json"))) return clone;
        return deep ? SearchPackageRoot(clone, id, skippedFolders) : null;
    }

    private static IReadOnlySet<string> SkippedFolders(ProjectEngine engine) =>
        CommonSkippedFolders.Concat(engine.Setup.GeneratedFolders).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string? SearchPackageRoot(string clone, string id, IReadOnlySet<string> skippedFolders)
    {
        var pending = new Queue<(string Folder, int Depth)>();
        pending.Enqueue((clone, 0));
        while (pending.Count > 0)
        {
            var (folder, depth) = pending.Dequeue();
            List<string> children;
            try { children = Directory.EnumerateDirectories(folder).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (name.StartsWith('.') || skippedFolders.Contains(name)) continue;
                var packageJson = Path.Combine(child, "package.json");
                if (File.Exists(packageJson) && string.Equals(ReadPackageName(packageJson), id, StringComparison.OrdinalIgnoreCase)) return child;
                if (depth + 1 < PackageSearchDepth) pending.Enqueue((child, depth + 1));
            }
        }
        return null;
    }

    private static string? ReadPackageName(string packageJson)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packageJson), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? LocalTarget(ProjectLayout layout, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || IsTarball(value)) return null;
        var path = value[5..].Trim();
        if (path.Length == 0 || path.Any(char.IsControl)) return null;
        try { return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(layout.Packages, path.Replace('/', Path.DirectorySeparatorChar))); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private void ExcludeFromProject(BasisInstall install, string? cloneFolder)
    {
        var root = BasisDevStore.Root(install.Layout);
        GitExclude.Add(install.RepoRoot, root, _git.GetCommonGitDir);
        if (cloneFolder is not null && !IsInside(cloneFolder, root)) GitExclude.Add(install.RepoRoot, cloneFolder, _git.GetCommonGitDir);
    }

    private static bool IsTarball(string value) =>
        value.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) || value.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeCloneFolder(BasisInstall install, string folder) =>
        BasisDevStore.ResolveFolder(install.Layout, BasisDevStore.RelativeFolder(install.ProjectPath, folder)) is { } resolved && SamePath(resolved, folder);

    private static bool IsInside(string path, string folder)
    {
        var inner = Normalize(path);
        var outer = Normalize(folder);
        return string.Equals(inner, outer, Platform.PathComparison()) || inner.StartsWith(outer + Path.DirectorySeparatorChar, Platform.PathComparison());
    }

    private static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), Platform.PathComparison());

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string? GitPath(string root, string folder)
    {
        var relative = Path.GetRelativePath(Normalize(root), Normalize(folder)).Replace('\\', '/');
        if (relative == ".") return "";
        return relative.StartsWith("../", StringComparison.Ordinal) || relative == ".." || Path.IsPathRooted(relative) ? null : relative;
    }

    private static string RelativeTo(BasisInstall install, string? folder)
    {
        if (folder is null) return "";
        var project = install.ProjectPath;
        if (GitPath(project, folder) is { Length: > 0 } relative) return relative;
        return Path.GetDirectoryName(Normalize(BasisDevStore.Root(install.Layout))) is { } owner && GitPath(owner, folder) is { Length: > 0 } fromOwner ? fromOwner : folder;
    }

    private async Task<PackageManifest> LoadManifestAsync(BasisInstall install, CancellationToken ct) =>
        (await _projects.LoadAsync(install.Engine, install.ProjectPath, ct).ConfigureAwait(false)).Manifest;

    private async Task SaveManifestAsync(BasisInstall install, PackageManifest manifest, CancellationToken ct)
    {
        var result = await _projects.ApplySelectionAsync(install.Engine, install.Layout, manifest,
            BpmStore.ReadManifest(install.Layout).Settings, ct).ConfigureAwait(false);
        if (!result.Ok) throw new InvalidOperationException(string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
    }

    private static string DescribeUpstream(BasisDevUpstream upstream)
    {
        var text = string.IsNullOrWhiteSpace(upstream.Url) ? "unknown upstream" : upstream.Url;
        if (!string.IsNullOrWhiteSpace(upstream.Path)) text += " (" + upstream.Path + ")";
        if (!string.IsNullOrWhiteSpace(upstream.Ref)) text += " #" + upstream.Ref;
        if (upstream.Commit is { Length: >= 7 } commit) text += " @ " + commit[..7];
        return text;
    }

    private static string DescribeSource(BasisInstall install, BasisDevPackage package) => package.Source switch
    {
        PackageSourceKind.ProjectRepo or PackageSourceKind.LocalFolder => RelativeTo(install, install.Layout.Package(Path.GetFileName(package.EmbeddedFolder!))),
        _ => package.ManifestValue ?? "its manifest entry",
    };
}
