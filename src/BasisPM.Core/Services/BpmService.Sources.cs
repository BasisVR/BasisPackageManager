using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed partial class BpmService
{
    public static bool IsCheckoutName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !name.StartsWith('.') && !name.EndsWith(".git", StringComparison.OrdinalIgnoreCase);

    private BpmResult? ValidateNewCheckout(ProjectLayout layout, string name, IReadOnlyCollection<string> packages,
        out BpmManifest manifest, out List<string> ids)
    {
        BpmResult Fail(string subject, string message) => new(false, [new(BpmIssueLevel.Error, subject, message)], []);
        manifest = new();
        ids = [];
        if (!BpmStore.Exists(layout))
        {
            return Fail(BpmStore.ManifestFileName, $"{layout.Root} has no {BpmStore.ManifestFileName} yet. Set the project up first.");
        }
        if (!IsCheckoutName(name))
        {
            return Fail(name, $"\"{name}\" can't be a checkout name. Use letters, digits, '-', '_' or '.'.");
        }
        manifest = BpmStore.ReadManifest(layout);
        if (manifest.Checkouts?.ContainsKey(name) == true)
        {
            return Fail(name, $"{BpmStore.ManifestFileName} already has a checkout called {name}.");
        }
        ids = packages.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0)
        {
            return Fail(name, $"Name at least one package to take from {name}.");
        }
        if (ids.FirstOrDefault(i => !BasisDevStore.IsValidId(i)) is { } badId)
        {
            return Fail(badId, $"\"{badId}\" isn't a valid package name.");
        }
        return null;
    }

    /// <summary>Add a package-only checkout without moving the main Basis pin or cloning over embedded packages.</summary>
    public async Task<BpmResult> AddPinnedSourceAsync(string projectPath, string name, string url, string? revision,
        IReadOnlyCollection<string> packages, Action<string>? progress = null, CancellationToken ct = default)
    {
        var engine = _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        name = name.Trim();
        if (ValidateNewCheckout(layout, name, packages, out var manifest, out var ids) is { } problem) return problem;
        BpmResult Fail(string message) => new(false, [new(BpmIssueLevel.Error, name, message)], []);
        if (manifest.Checkouts?.Keys.Contains(name, StringComparer.OrdinalIgnoreCase) == true ||
            Directory.Exists(layout.Clone(name)) || File.Exists(layout.Clone(name)))
            return Fail($"The checkout name {name} is already in use.");

        var embedded = PackageIndex(engine).EmbeddedIds(layout);
        foreach (var id in ids)
        {
            if (embedded.Contains(id)) return Fail($"{id} already exists in {layout.PackagesRelative}.");
            if (manifest.Packages.Keys.Contains(id, StringComparer.OrdinalIgnoreCase))
                return Fail($"{id} is already listed in {BpmStore.ManifestFileName}.");
        }

        var previousLock = BpmStore.ReadLock(layout);
        var (seed, errors) = await PrepareSourceAsync(engine, layout, name, url.Trim(), revision, ids,
            primary: false, ProjectTemplateMode.None, progress, ct).ConfigureAwait(false);
        if (seed is null) return new(false, errors, []);
        var previousManifest = manifest;
        BpmResult result;
        try
        {
            BpmStore.Update(layout, (current, _) =>
            {
                (current.Checkouts ??= new()).Add(name, seed.Checkout);
                foreach (var id in ids) current.Packages.Add(seed.Packages[id].Id, new() { Version = "checkout:" + name });
            });
            result = await RelockAndMountAsync(engine, projectPath, [$"Pinned {name} at {Short(seed.Commit)}."], false, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { await RestoreSourceAdditionAsync(engine, layout, previousManifest, previousLock, name, seed).ConfigureAwait(false); }
            catch (Exception rollback) { throw new AggregateException($"Adding {name} failed and the previous project state could not be fully restored.", ex, rollback); }
            throw;
        }
        if (result.Ok) return result;
        try { await RestoreSourceAdditionAsync(engine, layout, previousManifest, previousLock, name, seed).ConfigureAwait(false); }
        catch (Exception ex)
        {
            var issue = new BpmIssue(BpmIssueLevel.Error, name, $"The source addition failed and the previous project state could not be fully restored: {ex.Message}");
            return new(false, result.Issues.Append(issue).ToList(), []);
        }
        return new(false, result.Issues, []);
    }

    private async Task RestoreSourceAdditionAsync(ProjectEngine engine, ProjectLayout layout, BpmManifest manifest, BpmLock locked, string name, ProjectSeed seed)
    {
        BpmStore.Save(layout, manifest, locked);
        var clone = layout.Clone(name);
        if (Directory.Exists(clone)) FileRetry.DeleteDirectory(clone);
        if (seed.CreatedRepository && Directory.Exists(seed.Repository)) FileRetry.DeleteDirectory(seed.Repository);
        var restored = await RestoreAsync(engine, layout.Root, null, CancellationToken.None).ConfigureAwait(false);
        if (!restored.Ok) throw new IOException(string.Join(Environment.NewLine, restored.Issues.Select(issue => issue.Message)));
        if (engine.Mounts.CanMount(layout))
        {
            var mounted = await MountAsync(engine, layout.Root, CancellationToken.None).ConfigureAwait(false);
            if (!mounted.Ok) throw new IOException(string.Join(Environment.NewLine, mounted.Issues.Select(issue => issue.Message)));
        }
    }

    // A failed first attempt must not leave a bare repository under the permanent
    // name. Otherwise a retry with a corrected URL could silently use the old source.
    private async Task<(ProjectSeed? Seed, IReadOnlyList<BpmIssue> Issues)> PrepareSourceAsync(
        ProjectEngine engine, ProjectLayout layout, string name, string url, string? revision,
        IReadOnlyCollection<string>? packages, bool primary, ProjectTemplateMode template, Action<string>? progress, CancellationToken ct)
        => await PrepareSourceAsync(engine, layout, name, url, revision, packages, primary, template, progress, ct, null).ConfigureAwait(false);

    private async Task<(ProjectSeed? Seed, IReadOnlyList<BpmIssue> Issues)> PrepareSourceAsync(
        ProjectEngine engine, ProjectLayout layout, string name, string url, string? revision,
        IReadOnlyCollection<string>? packages, bool primary, ProjectTemplateMode template, Action<string>? progress, CancellationToken ct,
        GitService.RemoteTreeStage? stagedSource)
    {
        (ProjectSeed?, IReadOnlyList<BpmIssue>) Fail(string subject, string message)
        {
            if (stagedSource is not null && Directory.Exists(stagedSource.Repository)) FileRetry.DeleteDirectory(stagedSource.Repository);
            return (null, [new(BpmIssueLevel.Error, subject, message)]);
        }

        if (!_git.CanFetch(url)) return Fail(name, "Refused to clone: the URL uses an unsupported or unsafe git transport.");
        if (!GitUrlPolicy.IsSafeRef(revision)) return Fail(name, "Invalid branch, tag or commit.");
        var basis = engine.Basis;
        var checkout = new BpmCheckout { Url = url, Packages = basis.Packages };
        var bare = layout.BareRepository(name, checkout);
        var fresh = !Directory.Exists(bare);
        var repo = fresh ? stagedSource?.Repository ?? bare + "." + Guid.NewGuid().ToString("N") : bare;
        var workspace = layout.Workspace;
        var metadata = layout.Metadata;
        var existingWorkspace = Directory.Exists(workspace);
        var existingMetadata = Directory.Exists(metadata);
        try
        {
            if (!fresh && await _git.GetRemoteUrlAsync(repo, ct: ct).ConfigureAwait(false) != url)
                return Fail(name, $"The cache at {bare} belongs to another repository. Choose a different checkout name.");
            var ensured = await EnsureBareAsync(repo, url, progress, ct).ConfigureAwait(false);
            if (!ensured.Ok) return Fail(url, ensured.Output);
            var wanted = (primary ? basis.RevisionFor(url, revision) : Blank(revision));
            if (wanted is null && primary)
                wanted = await _git.GetRemoteDefaultBranchAsync(url, ct).ConfigureAwait(false);
            wanted ??= "HEAD";
            var commit = fresh ? stagedSource?.Commit ?? await _git.ResolveCommitAsync(repo, wanted, ct).ConfigureAwait(false) : null;
            commit ??= await FindCommitAsync(repo, wanted, progress, ct).ConfigureAwait(false);
            if (commit is null) return Fail(wanted, $"{wanted} isn't in {url}.");
            if (primary && await _projects.CheckRevisionAsync(_git, engine, repo, commit, ct).ConfigureAwait(false) is { } mismatch)
                return (null, [mismatch]);

            checkout.Commit = commit;
            checkout.Branch = stagedSource?.Branch is { } stagedBranch && string.Equals(stagedBranch, wanted, StringComparison.Ordinal)
                ? stagedBranch
                : !BpmVersion.IsCommitHash(wanted) &&
                await _git.ResolveCommitAsync(repo, "refs/heads/" + wanted, ct).ConfigureAwait(false) == commit ? wanted : null;
            var index = await new BpmPackageIndex(engine.PackageRules).FromGitAsync(_git, repo, commit, checkout.PackagesFolder, ct).ConfigureAwait(false);
            var missing = (packages ?? []).Where(id => !index.ContainsKey(id)).Select(id =>
                new BpmIssue(BpmIssueLevel.Error, id, $"{name} at {Short(commit)} has no package called {id}.")).ToList();
            if (missing.Count > 0) return (null, missing);

            if (fresh)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(bare)!);
                Directory.Move(repo, bare);
            }
            return (new(_git, layout, bare, commit, checkout, index, template) { CreatedRepository = fresh }, []);
        }
        finally
        {
            if (fresh && Directory.Exists(repo)) FileRetry.DeleteDirectory(repo);
            if (stagedSource is not null && Directory.Exists(stagedSource.Repository)) FileRetry.DeleteDirectory(stagedSource.Repository);
            if (!existingMetadata) RemoveIfEmpty(metadata);
            if (!existingWorkspace && workspace != metadata) RemoveIfEmpty(workspace);
        }
    }

    private static void RemoveIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Cleaning up {directory} after project setup", ex);
        }
    }
}
