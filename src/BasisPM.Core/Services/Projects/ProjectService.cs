using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>Shared project discovery, loading and embedded package enumeration.</summary>
public sealed class ProjectService
{
    public sealed record CloneOutcome(bool CheckoutCompleted, ProjectEngine? Engine, GitResult Result,
        string? BuildError = null, bool BuildCancelled = false)
    {
        public bool BuildIncomplete => BuildCancelled || BuildError is not null;
        public CloneCheckout? Checkout { get; init; }
    }

    public sealed record CloneCheckout(string? Origin, string? Branch, string? Commit)
    {
        internal static async Task<CloneCheckout> ReadAsync(GitService git, string root) =>
            new(await git.GetRemoteUrlAsync(root).ConfigureAwait(false),
                await git.GetCurrentBranchAsync(root).ConfigureAwait(false),
                await git.ResolveCommitAsync(root, "HEAD").ConfigureAwait(false));

        public async Task VerifyAsync(GitService git, BasisInstall install)
        {
            if (Origin is null || Commit is null || !git.IsGitRepo(install.RepoRoot) ||
                !install.Engine.IsRoot(install.ProjectPath) || this != await ReadAsync(git, install.RepoRoot).ConfigureAwait(false))
                throw new InvalidOperationException("The cloned checkout has changed. Restore the original checkout or open the current project separately.");
        }
    }

    // Register engines here in detection order. The first is also the default for
    // new projects and for path-only operations on incomplete or legacy projects.
    public static ProjectService Default { get; } = new(new UnityProjectEngine());

    private readonly ProjectEngine[] _engines;

    public ProjectService(ProjectEngine first, params ProjectEngine[] others) => _engines = [first, .. others];

    public ProjectEngine DefaultEngine => _engines[0];
    public IReadOnlyList<ProjectEngine> Engines => Array.AsReadOnly(_engines);

    public ProjectEngine? Find(string name) =>
        _engines.FirstOrDefault(engine => string.Equals(engine.Name, name, StringComparison.OrdinalIgnoreCase));

    // Legacy distributions have no marker. Only the primary Basis checkout
    // identifies a project. Additional sources may contain just a few packages.
    internal async Task<BpmIssue?> CheckRevisionAsync(GitService git, ProjectEngine expected, string repo, string commit, CancellationToken ct)
    {
        if (_engines.All(e => e.Basis.DetectionMarker is null)) return null;
        var files = await git.ListTreeBlobsAsync(repo, commit, ct).ConfigureAwait(false);
        if (files is null) return new(BpmIssueLevel.Error, expected.Name, $"Cannot inspect Basis at {BpmService.Short(commit)}.");
        if (expected.Basis.DetectionMarker is { } expectedMarker && files.ContainsKey(expectedMarker)) return null;
        var found = _engines.FirstOrDefault(e => e.Basis.DetectionMarker is { } marker && files.ContainsKey(marker))
            ?? _engines.FirstOrDefault(e => e.Basis.DetectionMarker is null);
        if (found == expected) return null;
        var reason = found is null ? "This revision has no recognized project marker." : $"This revision of Basis targets {found.Name}.";
        return new(BpmIssueLevel.Error, expected.Name, $"{reason} Choose a {expected.Name} version of Basis.");
    }

    public ProjectEngine? Identify(string path) => _engines.FirstOrDefault(engine => engine.IsRoot(path));

    public ProjectEngine Resolve(string path) => Identify(path) ?? DefaultEngine;

    public ProjectEngine ForRepository(string root) =>
        Identify(root) ?? _engines.FirstOrDefault(engine => engine.Basis.ProjectFolder is { Length: > 0 } folder
            && engine.IsRoot(Path.Combine(root, folder))) ?? DefaultEngine;

    public string ResolveProjectFolder(string path)
    {
        if (File.Exists(Path.Combine(path, BpmStore.ManifestFileName)) ||
            _engines.Any(engine => engine.IsRoot(path) || engine.IsLegacyPartialRoot(path))) return path;
        foreach (var engine in _engines)
            if (engine.Basis.ProjectFolder is { Length: > 0 } folder && engine.IsRoot(Path.Combine(path, folder)))
                return Path.Combine(path, folder);
        return path;
    }

    public async Task<GitResult> CloneBasisAsync(GitService git, string destination, string url, string? revision,
        IEnumerable<BasisPart> leaveOut, Action<string>? progress = null, CancellationToken ct = default, ProjectEngine? selected = null)
    {
        var outcome = await CloneBasisWithBuildAsync(git, destination, url, revision, leaveOut, progress, ct, selected).ConfigureAwait(false);
        return !outcome.BuildIncomplete ? outcome.Result
            : new GitResult(false, 1, outcome.BuildCancelled ? "Checkout completed, but the client build was cancelled." : outcome.BuildError!);
    }

    public async Task<CloneOutcome> CloneBasisWithBuildAsync(GitService git, string destination, string url, string? revision,
        IEnumerable<BasisPart> leaveOut, Action<string>? progress = null, CancellationToken ct = default, ProjectEngine? selected = null)
    {
        var branch = (selected ?? DefaultEngine).Basis.RevisionFor(url, revision);
        var detected = await DetectBasisEngineAsync(git, url, branch, ct).ConfigureAwait(false);
        if (selected != null && detected != null && selected != detected)
            return new CloneOutcome(false, null, new GitResult(false, 1, $"Expected {selected.Name}, but the repository contains {detected.Name}."));
        var engine = selected ?? detected ?? DefaultEngine;
        var result = await git.CloneAsync(url, destination, branch, progress, ct,
            BasisPartsService.ClonePatterns(leaveOut, engine)).ConfigureAwait(false);
        if (!result.Ok) return new CloneOutcome(false, engine, result);
        var project = Path.Combine(destination, engine.Basis.ProjectFolder);
        // Bind recovery to what Git checked out before a potentially long build.
        // Cancellation after checkout must still return a completed checkout.
        var outcome = new CloneOutcome(true, engine, result)
        {
            Checkout = await CloneCheckout.ReadAsync(git, destination).ConfigureAwait(false)
        };
        try { await engine.BuildClientAsync(project, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return outcome with { BuildCancelled = true }; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return outcome with { BuildError = ex.Message }; }
        return outcome;
    }

    public async Task<ProjectEngine?> DetectBasisEngineAsync(GitService git, string url, string? revision = null, CancellationToken ct = default)
    {
        if (_engines.Length < 2) return _engines[0];
        var target = string.IsNullOrWhiteSpace(revision) ? await git.GetRemoteDefaultBranchAsync(url, ct).ConfigureAwait(false) : revision.Trim();
        if (target is null) return null;
        var paths = await git.ListRemoteTreeNamesAsync(url, target, ct).ConfigureAwait(false);
        if (paths is null) return null;
        var matches = _engines.Where(engine => engine.Basis.DetectionMarker is { } marker && paths.Contains(marker, StringComparer.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    public async Task<(ProjectEngine? Engine, GitService.RemoteTreeStage? Source)> DetectBasisEngineWithSourceAsync(
        GitService git, string url, string? revision, string stagedRepository, CancellationToken ct = default)
    {
        if (_engines.Length < 2) return (_engines[0], null);
        var target = string.IsNullOrWhiteSpace(revision) ? await git.GetRemoteDefaultBranchAsync(url, ct).ConfigureAwait(false) : revision.Trim();
        if (target is null) return (null, null);
        var branch = string.IsNullOrWhiteSpace(revision) || await git.IsRemoteBranchAsync(url, target, ct).ConfigureAwait(false) ? target : null;
        var source = await git.StageRemoteTreeAsync(url, target, stagedRepository, branch, ct).ConfigureAwait(false);
        if (source is null) return (null, null);
        var paths = await git.ListTreeBlobsAsync(source.Repository, source.Commit, ct).ConfigureAwait(false);
        var matches = paths is null ? [] : _engines.Where(engine => engine.Basis.DetectionMarker is { } marker && paths.ContainsKey(marker)).ToList();
        if (matches is { Count: 1 }) return (matches[0], source);
        FileRetry.DeleteDirectory(source.Repository);
        return (null, null);
    }

    public ProjectLayout Layout(string project) => Resolve(project).Layout(project);

    public bool IsProject(string path) => Identify(path) is not null;

    public bool IsEditorOpen(string path) => Resolve(path).IsEditorOpen(path);

    public string ReadVersion(string path) => Resolve(path).ReadVersion(path);

    public DetectionResult Detect(string path) => Detect(path, out _);

    public DetectionResult Detect(string path, out ProjectEngine? engine)
    {
        engine = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return DetectionResult.Fail("No path provided.");
        }

        if (!Directory.Exists(path))
        {
            return DetectionResult.Fail("Folder does not exist.");
        }

        if (Identify(path) is { } atPath)
        {
            engine = atPath;
            return DetectionResult.Ok(path);
        }

        var cursor = new DirectoryInfo(path).Parent;
        while (cursor is not null)
        {
            if (Identify(cursor.FullName) is { } atParent)
            {
                engine = atParent;
                return DetectionResult.Ok(cursor.FullName, $"Resolved upward to {cursor.FullName}.");
            }
            cursor = cursor.Parent;
        }

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(path))
            {
                if (Identify(sub) is { } inSubfolder)
                {
                    engine = inSubfolder;
                    return DetectionResult.Ok(sub, $"Resolved into subfolder {Path.GetFileName(sub)}.");
                }
            }
        }
        catch (Exception ex) { DiagnosticLog.Write($"Detecting project at {path}", ex); }

        return DetectionResult.Fail(DefaultEngine.ExplainMissingRoot(path));
    }

    public Task<ProjectInfo> LoadAsync(string path, CancellationToken ct = default) =>
        LoadAsync(Identify(path) ?? throw new InvalidOperationException($"Not a {DefaultEngine.Name} project: {path}"), path, ct);

    public async Task<ProjectInfo> LoadAsync(ProjectEngine engine, string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return new ProjectInfo
        {
            Path = path,
            Name = new DirectoryInfo(path).Name,
            Engine = engine,
            EditorVersion = engine.ReadVersion(path),
            Manifest = await engine.Manifest.ReadAsync(path, ct).ConfigureAwait(false),
        };
    }

    public Task SaveManifestAsync(string project, PackageManifest manifest, CancellationToken ct = default) =>
        Resolve(project).Manifest.SaveAsync(project, manifest, ct);

    public Task SaveManifestAsync(ProjectEngine engine, string project, PackageManifest manifest, CancellationToken ct = default) =>
        engine.Manifest.SaveAsync(project, manifest, ct);

    /// <summary>Apply a changed editor package selection through the selected engine's mount integration.</summary>
    public async Task<BpmResult> ApplySelectionAsync(ProjectEngine engine, ProjectLayout layout, PackageManifest selection,
        BpmSettings? settings, CancellationToken ct = default)
    {
        var previous = await engine.Manifest.ReadAsync(layout.Root, ct).ConfigureAwait(false);
        return await engine.Mounts.ApplySelectionAsync(layout, previous, selection, settings, ct).ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    public IReadOnlyList<LocalPackage> ListEmbeddedPackages(string project) => ListEmbeddedPackages(Layout(project));

    public IReadOnlyList<LocalPackage> ListEmbeddedPackages(ProjectLayout layout)
    {
        var result = new List<LocalPackage>();
        var packagesDir = layout.Packages;
        if (!Directory.Exists(packagesDir))
        {
            return result;
        }

        foreach (var dir in Directory.EnumerateDirectories(packagesDir))
        {
            var packageJson = Path.Combine(dir, "package.json");
            if (!File.Exists(packageJson)) continue;

            UpmPackageJson? meta = null;
            try { meta = JsonSerializer.Deserialize<UpmPackageJson>(File.ReadAllText(packageJson), ReadOpts); }
            catch (Exception ex) { DiagnosticLog.Write($"Reading embedded package metadata from {packageJson}", ex); }

            var folder = Path.GetFileName(dir);
            var id = string.IsNullOrWhiteSpace(meta?.Name) ? folder : meta!.Name;
            result.Add(new LocalPackage(
                Id: id,
                DisplayName: string.IsNullOrWhiteSpace(meta?.DisplayName) ? id : meta!.DisplayName,
                Version: meta?.Version ?? "",
                Description: meta?.Description ?? "",
                FolderName: folder,
                FolderPath: dir,
                PackageJsonPath: packageJson,
                IsGitRepo: Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"))));
        }

        result.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        return result;
    }
}
