using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>A package cloned into <c>.basisdev/</c> and reviewed, not yet in the project's manifest.</summary>
public sealed record FetchedClone(string PackageId, string Folder, string PackageRoot, string MountedValue);

public sealed record MountResult(bool Ok, string? FolderPath, string? Error)
{
    public string? ManifestValue { get; init; }
    public bool NotAPackage { get; init; }
    public bool Declined { get; init; }
    public static MountResult Success(string folderPath, string? manifestValue = null) => new(true, folderPath, null) { ManifestValue = manifestValue };
    public static MountResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// Mounts a git-loaded package into a project's <c>.basisdev/</c> folder for editing, and swaps it back.
/// Mount = clone the repo into <c>.basisdev/&lt;id&gt;/</c>, point its <c>manifest.json</c> line at the clone with a
/// <c>file:</c> path and list it in <c>bpm-manifest.json</c>. Swap-back = restore the manifest line and delete the folder.
/// </summary>
public sealed class MountService
{
    private readonly GitService _git;
    private readonly ProjectService _projects;
    private readonly MountRegistry _registry;

    public MountService(GitService git, ProjectService projects, MountRegistry registry)
    {
        _git = git;
        _projects = projects;
        _registry = registry;
    }

    public static bool IsWorkingClone(string? folder) => !string.IsNullOrEmpty(folder) && Directory.Exists(Path.Combine(folder, ".git"));

    public MountRecord? FindMount(string projectPath, string packageId)
    {
        return FindMount(projectPath, _projects.Resolve(projectPath).Layout(projectPath), packageId);
    }

    public MountRecord? FindMount(BasisInstall install, string packageId)
        => FindMount(install.ProjectPath, install.Layout, packageId);

    private MountRecord? FindMount(string projectPath, ProjectLayout layout, string packageId)
    {
        var sidecar = BasisDevStore.Read(layout, packageId) ?? BasisPackagesStore.SidecarFor(layout, packageId);
        if (sidecar is not null && BasisDevStore.ResolveFolder(layout, sidecar.Folder) is { } folder)
            return new MountRecord(projectPath, packageId, folder, sidecar.Manifest.Original ?? _registry.Find(projectPath, packageId)?.OriginalManifestValue ?? "");
        return _registry.Find(projectPath, packageId);
    }

    public IReadOnlyList<MountRecord> ListMounts(string projectPath)
    {
        return ListMounts(projectPath, _projects.Resolve(projectPath).Layout(projectPath));
    }

    public IReadOnlyList<MountRecord> ListMounts(BasisInstall install)
        => ListMounts(install.ProjectPath, install.Layout);

    private IReadOnlyList<MountRecord> ListMounts(string projectPath, ProjectLayout layout)
    {
        var mounts = new Dictionary<string, MountRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in _registry.ForInstall(projectPath)) mounts[record.PackageId] = record;
        foreach (var sidecar in BasisPackagesStore.Sidecars(layout).Concat(BasisDevStore.List(layout)))
        {
            if (BasisDevStore.ResolveFolder(layout, sidecar.Folder) is not { } folder) continue;
            mounts.TryGetValue(sidecar.Package, out var record);
            mounts[sidecar.Package] = new MountRecord(projectPath, sidecar.Package, folder, sidecar.Manifest.Original ?? record?.OriginalManifestValue ?? "");
        }
        return mounts.Values.OrderBy(m => m.PackageId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<bool> HasLocalWorkAsync(string folder, CancellationToken ct = default)
    {
        if (!IsWorkingClone(folder)) return false;
        var changes = ApiUpgradeService.WithoutUpgrades(folder, await _git.GetChangesAsync(folder, ct).ConfigureAwait(false));
        return changes.Count > 0 || await _git.HasUnpublishedWorkAsync(folder, ct).ConfigureAwait(false);
    }

    public async Task RecordAsync(BasisInstall install, string packageId, string folder, string originalManifestValue, string? mountedManifestValue)
    {
        try
        {
            var parsed = UpmGitUrl.Parse(originalManifestValue);
            var origin = parsed is null ? await _git.GetRemoteUrlAsync(folder, "origin").ConfigureAwait(false) : null;
            var upstream = new BasisDevUpstream
            {
                Url = parsed?.CloneUrl ?? UpmGitUrl.Parse(origin)?.CloneUrl ?? origin ?? "",
                Ref = parsed?.Ref,
                Path = parsed?.Path,
                Commit = await _git.ResolveCommitAsync(folder, "HEAD").ConfigureAwait(false),
            };
            BasisDevStore.Write(install.Layout, new BasisDevSidecar
            {
                Package = packageId,
                Folder = Path.GetRelativePath(install.Layout.Root, folder).Replace('\\', '/'),
                Upstream = upstream,
                Manifest = new BasisDevManifestLine { Original = string.IsNullOrWhiteSpace(originalManifestValue) ? null : originalManifestValue, Mounted = mountedManifestValue },
                Recorded = DateTimeOffset.UtcNow,
                Tool = BasisDevStore.ToolName,
            });
            GitExclude.Add(install.RepoRoot, BasisDevStore.Root(install.Layout), _git.GetCommonGitDir);
            ListClone(install, packageId, folder, upstream);
        }
        catch (Exception ex) { DiagnosticLog.Write($"Recording the {BasisDevStore.FolderName} sidecar for {packageId}", ex); }
    }

    public static void ListClone(BasisInstall install, string packageId, string folder, BasisDevUpstream upstream)
    {
        if (!BasisDevStore.IsCloneFolder(install.Layout, folder) || string.IsNullOrWhiteSpace(upstream.Url)) return;
        try { BasisPackagesStore.Set(install.Layout, packageId, BasisPackagesStore.EntryFor(upstream, BasisDevStore.PackageRoot(folder, upstream.Path))); }
        catch (Exception ex) { DiagnosticLog.Write($"Listing {packageId} in {BasisPackagesStore.FileName}", ex); }
    }

    public async Task<MountResult> MountAsync(BasisInstall install, string packageId, string manifestGitValue, Action<string>? onProgress = null, CancellationToken ct = default, bool orDefaultBranch = false, Func<PackageReview, Task<bool>>? review = null)
    {
        var fetched = await FetchCloneAsync(install, packageId, manifestGitValue, onProgress, ct, orDefaultBranch, review).ConfigureAwait(false);
        if (fetched.Clone is not { } clone)
        {
            return fetched.Result;
        }
        await ApplyClonesAsync(install, new[] { clone }, ct).ConfigureAwait(false);
        return MountResult.Success(clone.Folder, clone.MountedValue);
    }

    /// <summary>
    /// The download half of <see cref="MountAsync"/>: clones the package into <c>.basisdev/&lt;id&gt;</c>, checks it holds the
    /// package and runs the review. Nothing outside that folder changes, so several can run at once; <see cref="ApplyClonesAsync"/>
    /// then points the project at them in one pass.
    /// </summary>
    public async Task<(FetchedClone? Clone, MountResult Result)> FetchCloneAsync(BasisInstall install, string packageId, string manifestGitValue, Action<string>? onProgress = null, CancellationToken ct = default, bool orDefaultBranch = false, Func<PackageReview, Task<bool>>? review = null)
    {
        var parsed = UpmGitUrl.Parse(manifestGitValue);
        if (parsed is null) return (null, MountResult.Fail("Couldn't parse this package's git URL."));
        if (!GitUrlPolicy.IsSafeUrl(parsed.CloneUrl))
            return (null, MountResult.Fail("This package's git URL uses an unsupported or unsafe transport."));
        if (!GitUrlPolicy.IsSafeRef(parsed.Ref))
            return (null, MountResult.Fail("This package pins an invalid git ref."));
        if (!GitUrlPolicy.IsSafeSubPath(parsed.Path))
            return (null, MountResult.Fail("This package's sub-path escapes the repository."));
        if (!BasisDevStore.IsValidId(packageId))
            return (null, MountResult.Fail($"\"{packageId}\" can't be used as a folder name."));

        // Keep an editable clone for the contribution workflow.
        var folder = install.Layout.Clone(packageId);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            return (null, MountResult.Fail($"{folder} already exists and isn't empty."));

        var clone = await install.Engine.Checkouts.ClonePackageAsync(_git, parsed.CloneUrl, folder, parsed.Ref, parsed.Path, onProgress, ct).ConfigureAwait(false);
        if (!clone.Ok) { TryForceDelete(folder); return (null, MountResult.Fail($"Clone failed: {clone.Output}")); }

        var mountedValue = await PackageCheckoutAsync(folder, manifestGitValue, orDefaultBranch, ct).ConfigureAwait(false);
        if (mountedValue is null || BasisDevStore.PackageRoot(folder, parsed.Path) is not { } packageRoot)
        {
            TryForceDelete(folder);
            return (null, MountResult.Fail(NotAPackageMessage(install.Engine, parsed, orDefaultBranch)) with { NotAPackage = true });
        }

        if (review is not null)
        {
            bool approved;
            try
            {
                var commit = await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false);
                approved = await review(new PackageReview(packageId, folder, packageRoot, UpmGitUrl.Parse(mountedValue) ?? parsed, commit) { Package = PackageJsonFile.Read(packageRoot) }).ConfigureAwait(false);
            }
            catch { TryForceDelete(folder); throw; }
            if (!approved)
            {
                TryForceDelete(folder);
                return (null, MountResult.Fail($"{packageId} wasn't installed.") with { Declined = true });
            }
        }
        var fetched = new FetchedClone(packageId, folder, packageRoot, mountedValue);
        return (fetched, MountResult.Success(folder, mountedValue));
    }

    /// <summary>
    /// The apply half of <see cref="MountAsync"/>: adds every clone to the engine's selected package set in one operation,
    /// then records each mount. When the engine can't apply the selection, every clone is deleted again.
    /// </summary>
    public async Task ApplyClonesAsync(BasisInstall install, IReadOnlyList<FetchedClone> clones, CancellationToken ct = default)
    {
        if (clones.Count == 0)
        {
            return;
        }
        ProjectInfo info;
        try
        {
            info = await _projects.LoadAsync(install.Engine, install.ProjectPath, ct).ConfigureAwait(false);
            foreach (var clone in clones)
            {
                info.Manifest.Dependencies[clone.PackageId] = BasisDevStore.ManifestLine(install.Layout, clone.PackageRoot);
            }
            await ApplySelectionAsync(install, info.Manifest, ct).ConfigureAwait(false);
        }
        catch
        {
            foreach (var clone in clones)
            {
                TryForceDelete(clone.Folder);
            }
            throw;
        }
        install.Manifest = info.Manifest;

        GitExclude.Add(install.RepoRoot, BasisDevStore.Root(install.Layout), _git.GetCommonGitDir);
        foreach (var clone in clones)
        {
            _registry.Add(new MountRecord(install.ProjectPath, clone.PackageId, clone.Folder, clone.MountedValue));
            await RecordAsync(install, clone.PackageId, clone.Folder, clone.MountedValue, BasisDevStore.ManifestLine(install.Layout, clone.PackageRoot)).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes a fetched clone that won't be applied.</summary>
    public static void Discard(FetchedClone clone) => TryForceDelete(clone.Folder);

    /// <summary>
    /// Installing a package whose clone is already in <c>.basisdev/</c> updates that clone in place, which leaves
    /// <c>manifest.json</c> alone. When the line is missing or points elsewhere (the clone was detached, or marked as
    /// handled by the project), Unity never loads it. This points the line at the clone and clears the
    /// handled-by-project flag. A <c>Packages/&lt;id&gt;</c> folder still wins in Unity, so that case is left alone.
    /// </summary>
    /// <returns>True when the manifest now loads the package from the clone.</returns>
    public async Task<bool> ActivateCloneAsync(BasisInstall install, string packageId, CancellationToken ct = default)
    {
        var project = install.ProjectPath;
        if (FindMount(install, packageId)?.FolderPath is not { } folder || !IsWorkingClone(folder)) return false;
        var embedded = install.Layout.Package(packageId);
        if (install.Engine.PackageMap(project).PreferEmbedded && Directory.Exists(embedded) && !string.Equals(Path.GetFullPath(embedded).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return false;

        var layout = install.Layout;
        var sidecar = BasisDevStore.Read(layout, packageId);
        var subPath = sidecar?.Upstream.Path ?? UpmGitUrl.Parse(FindMount(install, packageId)?.OriginalManifestValue)?.Path;
        if ((BasisDevStore.PackageRoot(folder, subPath) ?? BasisDevStore.PackageRoot(folder, null)) is not { } packageRoot) return false;
        var line = BasisDevStore.ManifestLine(install.Layout, packageRoot);

        var info = await _projects.LoadAsync(install.Engine, project, ct).ConfigureAwait(false);
        var key = info.Manifest.Dependencies.Keys.FirstOrDefault(k => string.Equals(k, packageId, StringComparison.OrdinalIgnoreCase));
        if (key is null || !string.Equals(info.Manifest.Dependencies[key], line, StringComparison.Ordinal))
        {
            if (key is not null && key != packageId) info.Manifest.Dependencies.Remove(key);
            info.Manifest.Dependencies[packageId] = line;
        }
        await ApplySelectionAsync(install, info.Manifest, ct).ConfigureAwait(false);
        install.Manifest = info.Manifest;

        if (sidecar is not null && !string.Equals(sidecar.Manifest.Mounted, line, StringComparison.Ordinal))
        {
            sidecar.Manifest.Mounted = line;
            try { BasisDevStore.Write(layout, sidecar); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Recording the {BasisDevStore.FolderName} sidecar for {packageId}", ex); }
        }
        return true;
    }

    public async Task<string?> PackageCheckoutAsync(string folder, string manifestGitValue, bool orDefaultBranch, CancellationToken ct = default)
    {
        if (UpmGitUrl.Parse(manifestGitValue) is not { } parsed) return null;
        if (HasPackageJson(folder, parsed.Path)) return manifestGitValue;
        if (!orDefaultBranch || parsed.Ref is null) return null;
        var heads = (await _git.ListRefsAsync(folder, new[] { "refs/heads" }, 10, ct).ConfigureAwait(false))
            .Select(head => head["refs/heads/".Length..])
            .Where(head => !string.Equals(head, parsed.Ref, StringComparison.Ordinal))
            .ToList();
        if (heads.Count != 1 || !(await _git.CheckoutAsync(folder, heads[0], ct).ConfigureAwait(false)).Ok) return null;
        return HasPackageJson(folder, parsed.Path) ? parsed.ToManifestUrl(null, parsed.Path) : null;
    }

    private static bool HasPackageJson(string folder, string? subPath) =>
        File.Exists(Path.Combine(subPath is null ? folder : Path.Combine(folder, subPath.Replace('/', Path.DirectorySeparatorChar)), "package.json"));

    private static string NotAPackageMessage(ProjectEngine engine, UpmGitUrl parsed, bool triedDefaultBranch)
    {
        var where = parsed.Path is null ? "package.json" : $"package.json at “{parsed.Path}”";
        var at = parsed.Ref is null ? "its default branch"
            : triedDefaultBranch ? $"{parsed.Ref} or its default branch"
            : parsed.Ref;
        return $"{parsed.Slug} has no {where} at {at}, so {engine.Name} can't load it as a package.";
    }

    public async Task<MountResult> UnmountAsync(BasisInstall install, string packageId, bool restoreManifest, string? folder = null, string? restoreLine = null, CancellationToken ct = default)
    {
        var record = FindMount(install, packageId);
        var dest = folder ?? record?.FolderPath ?? Path.Combine(install.Layout.Packages, packageId);
        if (Directory.Exists(dest) && !IsWorkingClone(dest))
            return MountResult.Fail($"{dest} isn't a mounted git clone, so it was left untouched.");
        if (await Task.Run(() => DeleteBlocker(install.ProjectPath, dest, install.Engine), ct).ConfigureAwait(false) is { } blocker)
            return MountResult.Fail($"Couldn't delete {dest}: {blocker}");

        if (restoreManifest)
        {
            // Prefer the exact original line; otherwise reconstruct from the clone's origin.
            var restore = string.IsNullOrEmpty(restoreLine) ? record?.OriginalManifestValue : restoreLine;
            if (string.IsNullOrEmpty(restore) && Directory.Exists(dest))
            {
                var origin = await _git.GetRemoteUrlAsync(dest, "origin", ct).ConfigureAwait(false);
                restore = UpmGitUrl.Parse(origin)?.CloneUrl;
            }
            if (string.IsNullOrEmpty(restore))
                return MountResult.Fail("Couldn't determine the original git URL to restore.");

            var info = await _projects.LoadAsync(install.Engine, install.ProjectPath, ct).ConfigureAwait(false);
            info.Manifest.Dependencies[packageId] = restore;
            await ApplySelectionAsync(install, info.Manifest, ct).ConfigureAwait(false);
            install.Manifest = info.Manifest;
        }

        try { if (Directory.Exists(dest)) ForceDeleteDirectory(dest); }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Deleting mounted package directory {dest}", ex);
            var reason = OperatingSystem.IsWindows() && install.IsEditorOpen() ? $"{ex.Message} Close {install.Engine.Name}, then try again." : ex.Message;
            return MountResult.Fail(restoreManifest ? $"Restored the manifest, but couldn't delete {dest}: {reason}" : $"Couldn't delete {dest}: {reason}");
        }

        Forget(install, packageId, dest);
        return MountResult.Success(dest);
    }

    public async Task<MountResult> RemoveAsync(BasisInstall install, string packageId, CancellationToken ct = default)
    {
        var project = install.ProjectPath;
        var folder = FindMount(install, packageId)?.FolderPath;
        if (folder is null && IsWorkingClone(BasisDevStore.CloneFolder(install.Layout, packageId))) folder = BasisDevStore.CloneFolder(install.Layout, packageId);
        if (folder is not null && Directory.Exists(folder) && !IsWorkingClone(folder))
            return MountResult.Fail($"{folder} isn't a mounted git clone, so it was left untouched.");
        var info = await _projects.LoadAsync(install.Engine, project, ct).ConfigureAwait(false);
        var previous = info.Manifest;
        var selection = new PackageManifest
        {
            Dependencies = new Dictionary<string, string>(info.Manifest.Dependencies, StringComparer.OrdinalIgnoreCase),
            ScopedRegistries = info.Manifest.ScopedRegistries,
            Extra = info.Manifest.Extra
        };
        var key = selection.Dependencies.Keys.FirstOrDefault(k => string.Equals(k, packageId, StringComparison.OrdinalIgnoreCase));
        if (key is not null)
        {
            selection.Dependencies.Remove(key);
            try { await ApplySelectionAsync(install, selection, ct).ConfigureAwait(false); }
            catch (Exception ex) { return MountResult.Fail($"Couldn't remove {packageId}: {ex.Message}"); }
        }

        if (folder is not null && Directory.Exists(folder))
        {
            if (await Task.Run(() => DeleteBlocker(project, folder, install.Engine), ct).ConfigureAwait(false) is { } blocker)
            {
                if (key is not null) await ApplySelectionAsync(install, previous, ct).ConfigureAwait(false);
                return MountResult.Fail($"Couldn't delete {folder}: {blocker}");
            }
            try { ForceDeleteDirectory(folder); }
            catch (Exception ex)
            {
                if (key is not null) await ApplySelectionAsync(install, previous, ct).ConfigureAwait(false);
                var reason = OperatingSystem.IsWindows() && install.IsEditorOpen() ? $"{ex.Message} Close {install.Engine.Name}, then try again." : ex.Message;
                return MountResult.Fail($"Couldn't delete {folder}: {reason}");
            }
        }
        install.Manifest = selection;
        Forget(install, packageId, folder);
        install.Engine.PackageMap(project).ForgetLocked(packageId);
        return MountResult.Success(folder ?? BasisDevStore.CloneFolder(install.Layout, packageId));
    }

    private async Task ApplySelectionAsync(BasisInstall install, PackageManifest selection, CancellationToken ct)
    {
        var settings = BpmStore.ReadManifest(install.Layout).Settings;
        var result = await _projects.ApplySelectionAsync(install.Engine, install.Layout, selection, settings, ct).ConfigureAwait(false);
        if (!result.Ok) throw new InvalidOperationException(string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
    }

    public void Forget(BasisInstall install, string packageId, string? folder)
    {
        _registry.Remove(install.ProjectPath, packageId);
        try { BasisDevStore.Delete(install.Layout, packageId); }
        catch (Exception ex) { DiagnosticLog.Write($"Deleting the {BasisDevStore.FolderName} sidecar for {packageId}", ex); }
        try { BasisPackagesStore.Remove(install.Layout, packageId); }
        catch (Exception ex) { DiagnosticLog.Write($"Removing {packageId} from {BasisPackagesStore.FileName}", ex); }
        if (folder is not null) GitExclude.Remove(install.RepoRoot, folder, _git.GetCommonGitDir);
    }

    public static string? DeleteBlocker(string projectPath, string folder, ProjectEngine? engine = null)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder)) return null;
        var files = Directory.EnumerateFiles(folder).Concat(Directory.EnumerateDirectories(folder).Where(d => !IsGitDir(d)).SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)));
        if (files.FirstOrDefault(IsInUse) is not { } busy) return null;
        return FileInUse(engine ?? ProjectService.Default.Resolve(projectPath), projectPath, busy);
    }

    private static string FileInUse(ProjectEngine engine, string projectPath, string file)
    {
        var name = Path.GetFileName(file);
        return engine.IsEditorOpen(projectPath)
            ? $"{engine.Name} is using {name}. Close {engine.Name}, then try again."
            : $"{name} is in use by another program, usually {engine.Name}. Close it, then try again.";
    }

    public static string? WriteBlocker(string projectPath, string folder, IEnumerable<string> relativePaths, ProjectEngine? engine = null)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder)) return null;
        foreach (var relative in relativePaths)
        {
            var path = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path) || !IsInUse(path)) continue;
            return FileInUse(engine ?? ProjectService.Default.Resolve(projectPath), projectPath, path);
        }
        return null;
    }

    private static bool IsInUse(string file)
    {
        try { using var probe = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static bool IsGitDir(string path) => string.Equals(Path.GetFileName(path), ".git", StringComparison.OrdinalIgnoreCase);

    private static void TryForceDelete(string path)
    {
        try { if (Directory.Exists(path)) ForceDeleteDirectory(path); }
        catch (Exception ex) { DiagnosticLog.Write($"Cleaning up mount directory {path}", ex); }
    }

    // git stores read-only objects under .git; clear attributes before deleting.
    private static void ForceDeleteDirectory(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); }
            catch (Exception ex) { DiagnosticLog.Write($"Clearing file attributes for {file}", ex); }
        }
        FileRetry.Run(() =>
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path).Where(e => !IsGitDir(e)).ToList())
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
        });
        FileRetry.Run(() => { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); });
    }
}
