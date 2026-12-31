using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed partial class BpmService
{
    public Task<BpmResult> RestoreAsync(string projectPath, Action<string>? progress = null, CancellationToken ct = default) =>
        RestoreAsync(_projects.Resolve(projectPath), projectPath, progress, ct);

    private async Task<BpmResult> RestoreAsync(ProjectEngine engine, string projectPath, Action<string>? progress, CancellationToken ct)
    {
        var layout = engine.Layout(projectPath);
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        BpmManifest manifest;
        BpmLock locked;
        try { (manifest, locked) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout)); }
        catch (InvalidDataException ex) { return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, BpmStore.ManifestFileName, ex.Message) }, done); }

        foreach (var name in (locked.Checkouts?.Keys ?? Enumerable.Empty<string>()).Where(n => manifest.Checkouts?.ContainsKey(n) != true))
            issues.Add(new(BpmIssueLevel.Warning, name, $"{BpmStore.LockFileName} lists checkout {name}, but {BpmStore.ManifestFileName} doesn't. Lock again."));
        var sharedBranch = SharedBranchIssues(manifest);
        issues.AddRange(sharedBranch);
        var blocked = sharedBranch.Select(i => i.Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, checkout) in manifest.Checkouts ?? new Dictionary<string, BpmCheckout>())
        {
            ct.ThrowIfCancellationRequested();
            if (blocked.Contains(name)) continue;
            var entry = locked.Checkouts?.GetValueOrDefault(name)
                ?? (checkout.Kind == BpmHeld.Pinned ? null : new BpmLockCheckout { Url = Blank(checkout.Url), Branch = Blank(checkout.Branch), Held = checkout.Kind == BpmHeld.WorkingTree ? "working-tree" : "inline", Path = Blank(checkout.Path) });
            if (entry is null)
            {
                issues.Add(new(BpmIssueLevel.Error, name, $"Checkout {name} isn't in {BpmStore.LockFileName} yet. Lock first."));
                continue;
            }
            var folder = layout.Checkout(name, checkout);
            switch (checkout.Kind)
            {
                case BpmHeld.Pinned:
                    progress?.Invoke($"Restoring {name} at {Short(entry.Commit)}…");
                    var pinned = await RestorePinnedAsync(engine, layout, name, checkout, entry, engine.Checkouts.PinnedPaths(manifest, locked, name, checkout), name == DefaultCheckout(manifest), progress, ct).ConfigureAwait(false);
                    if (pinned.Ok) done.Add(pinned.Output);
                    else issues.Add(new(BpmIssueLevel.Error, name, pinned.Output));
                    break;
                case BpmHeld.WorkingTree:
                    var tree = await RestoreWorkingTreeAsync(engine, layout, name, checkout, entry, manifest, progress, ct).ConfigureAwait(false);
                    if (tree.Problem is not null) issues.Add(tree.Problem);
                    if (tree.Done is not null) done.Add(tree.Done);
                    break;
                default:
                    if (!Directory.Exists(folder)) issues.Add(new(BpmIssueLevel.Error, name, $"Checkout {name} should be at {folder}, which doesn't exist. BPM doesn't create folders outside {layout.WorkspaceName}."));
                    break;
            }
        }
        foreach (var (id, package) in locked.Packages)
        {
            if (BpmVersion.Parse(package.Version) is not { Kind: BpmVersionKind.File } file) continue;
            if (!File.Exists(Path.Combine(projectPath, file.Value, "package.json"))) issues.Add(new(BpmIssueLevel.Error, id, $"{id} should be in {file.Value}, which has no package.json."));
        }
        var overridden = BpmStore.ReadLocal(layout).Overrides ?? new Dictionary<string, string>();
        var clones = locked.Packages.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Where(p => !overridden.ContainsKey(p.Key))
            .Select(p => (Id: p.Key, Git: BpmVersion.Parse(p.Value.Version)))
            .Where(p => p.Git is { Kind: BpmVersionKind.Git })
            .ToList();
        using var slots = new SemaphoreSlim(PackageBatchInstaller.DefaultConcurrency);
        async Task<(BpmIssue? Problem, string? Done)> CloneOneAsync((string Id, BpmVersion? Git) item)
        {
            await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await RestoreCloneAsync(engine, layout, item.Id, item.Git!, progress, ct).ConfigureAwait(false);
            }
            finally
            {
                slots.Release();
            }
        }
        foreach (var cloned in await Task.WhenAll(clones.Select(CloneOneAsync)).ConfigureAwait(false))
        {
            if (cloned.Problem is not null) issues.Add(cloned.Problem);
            if (cloned.Done is not null) done.Add(cloned.Done);
        }
        return new BpmResult(!issues.Any(i => i.Level == BpmIssueLevel.Error), issues, done);
    }

    private async Task<(BpmIssue? Problem, string? Done)> RestoreCloneAsync(ProjectEngine engine, ProjectLayout layout, string id, BpmVersion git, Action<string>? progress, CancellationToken ct)
    {
        var folder = layout.Clone(id);
        if (MountService.IsWorkingClone(folder))
        {
            return await MoveCloneAsync(folder, id, git, progress, ct).ConfigureAwait(false);
        }
        if (!BasisDevStore.IsValidId(id) || git.Url is null || !GitUrlPolicy.IsSafeRef(git.Ref) || !GitUrlPolicy.IsSafeSubPath(git.SubPath) || !_git.CanFetch(git.Url))
        {
            return (new(BpmIssueLevel.Error, id, $"{git.Value} isn't a git source BPM will fetch."), null);
        }
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            return (new(BpmIssueLevel.Error, id, $"{folder} already exists and isn't a git clone, so {id} wasn't cloned into it."), null);
        }
        progress?.Invoke($"Cloning {id}…");
        Directory.CreateDirectory(layout.Workspace);
        var atCommit = git.Ref is { } locked && System.Text.RegularExpressions.Regex.IsMatch(locked, "^[0-9a-fA-F]{40,64}$");
        var clone = await engine.Checkouts.ClonePackageAsync(_git, git.Url, folder,
            atCommit ? git.Ref : null, git.SubPath, progress, ct).ConfigureAwait(false);
        if (clone.Ok && !atCommit && git.Ref is { } wanted)
        {
            var moved = await _git.CheckoutDetachedAsync(folder, wanted, ct).ConfigureAwait(false);
            if (!moved.Ok)
            {
                clone = new GitResult(false, moved.Code, $"Cloned, but couldn't check out {Short(wanted)}: {moved.Output}");
            }
        }
        if (!clone.Ok)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    await BasisInstallService.DeleteFolderAsync(folder).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Cleaning up the failed clone {folder}", ex);
            }
            return (new(BpmIssueLevel.Error, id, $"Couldn't clone {id} from {git.Url}: {clone.Output}"), null);
        }
        if (BasisDevStore.PackageRoot(folder, git.SubPath) is not { } root || !File.Exists(Path.Combine(root, "package.json")))
        {
            return (new(BpmIssueLevel.Error, id, $"Cloned {id}, but {git.SubPath ?? "its root"} has no package.json."), null);
        }
        return (null, $"Cloned {id} at {Short(git.Ref)}.");
    }

    /// <summary>Brings a clone that is already here forward to its locked commit. Only ever moves forward: a clone that already has the
    /// locked commit, is on a branch of its own or has diverged stays where it is, and git refuses to overwrite edited files.</summary>
    private async Task<(BpmIssue? Problem, string? Done)> MoveCloneAsync(string folder, string id, BpmVersion git, Action<string>? progress, CancellationToken ct)
    {
        if (!BpmVersion.IsCommitHash(git.Ref) || await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false) is not { } head
            || string.Equals(head, git.Ref, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }
        var target = git.Ref!;
        (BpmIssue?, string?) Stays(string why) => (new(BpmIssueLevel.Warning, id, $"{id} stays at {Short(head)} instead of the locked {Short(target)}: {why}"), null);
        if (await _git.ResolveCommitAsync(folder, target, ct).ConfigureAwait(false) is null)
        {
            progress?.Invoke($"Fetching {id}…");
            var fetched = await _git.FetchRemoteAsync(folder, "origin", progress, ct).ConfigureAwait(false);
            if (await _git.ResolveCommitAsync(folder, target, ct).ConfigureAwait(false) is null)
            {
                return Stays(fetched.Ok ? "its origin doesn't have that commit." : fetched.Output);
            }
        }
        if (await _git.IsAncestorAsync(folder, target, head, ct).ConfigureAwait(false))
        {
            return (null, null);
        }
        if (!await _git.IsAncestorAsync(folder, head, target, ct).ConfigureAwait(false))
        {
            return Stays("it has commits of its own.");
        }
        var branch = await _git.GetCurrentBranchAsync(folder, ct).ConfigureAwait(false);
        if (branch is not (null or "main" or "master"))
        {
            return Stays($"it is on branch {branch}.");
        }
        progress?.Invoke($"Updating {id}…");
        var moved = branch is null
            ? await _git.CheckoutDetachedAsync(folder, target, ct).ConfigureAwait(false)
            : await _git.MergeAsync(folder, target, "", fastForwardOnly: true, progress, ct).ConfigureAwait(false);
        return moved.Ok ? (null, $"Updated {id} from {Short(head)} to {Short(target)}.") : Stays(moved.Output);
    }

    public static IReadOnlyList<BpmIssue> SharedBranchIssues(BpmManifest manifest)
    {
        var issues = new List<BpmIssue>();
        var trees = (manifest.Checkouts ?? new Dictionary<string, BpmCheckout>()).Where(c => c.Value.Kind == BpmHeld.WorkingTree && !string.IsNullOrWhiteSpace(c.Value.Repository) && !string.IsNullOrWhiteSpace(c.Value.Branch));
        foreach (var group in trees.GroupBy(c => (Repository: c.Value.Repository!.Trim().ToLowerInvariant(), Branch: c.Value.Branch!.Trim())).Where(g => g.Count() > 1))
        {
            var names = group.Select(c => c.Key).Order(StringComparer.Ordinal).ToList();
            foreach (var name in names.Skip(1))
                issues.Add(new(BpmIssueLevel.Error, name, $"{name} and {names[0]} both want branch {group.Key.Branch} of {group.Key.Repository}.git. Git won't check out one branch in two worktrees, so give each its own branch."));
        }
        return issues;
    }

    private async Task<GitResult> RestorePinnedAsync(ProjectEngine engine, ProjectLayout layout, string name, BpmCheckout checkout, BpmLockCheckout entry, IReadOnlyList<string> sparse, bool primary, Action<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entry.Url) || !BpmVersion.IsCommitHash(entry.Commit)) return new GitResult(false, -1, $"{BpmStore.LockFileName} has no commit for {name}. Lock first.");
        var bare = layout.BareRepository(name, checkout);
        var folder = layout.Checkout(name, checkout);
        var ensured = await EnsureBareAsync(bare, entry.Url, progress, ct).ConfigureAwait(false);
        if (!ensured.Ok) return ensured;
        var commit = await FindCommitAsync(bare, entry.Commit!, progress, ct).ConfigureAwait(false);
        if (commit is null) return new GitResult(false, -1, $"Commit {entry.Commit} of {name} isn't in {entry.Url} any more, so it can't be restored. It was probably rewritten away; move the pin.");

        var created = false;
        if (!Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            await _git.PruneWorktreesAsync(bare, ct).ConfigureAwait(false);
            var add = await _git.AddWorktreeAsync(bare, folder, commit, null, null, ct).ConfigureAwait(false);
            if (!add.Ok) return new GitResult(false, add.Code, $"Couldn't create {folder}: {add.Output}");
            created = true;
        }
        else if (!_git.IsGitRepo(folder)) return new GitResult(false, -1, $"{folder} exists but isn't a git checkout, so it was left alone.");
        await _git.SetWorktreeConfigAsync(folder, "core.bare", "false", ct).ConfigureAwait(false);

        var head = created ? null : await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false);
        var selection = engine.Checkouts.Selection(checkout, sparse, primary);
        var sparseChanged = created || !selection.Matches(await _git.GetSparseCheckoutAsync(folder, ct).ConfigureAwait(false));
        if (!created && head == commit && !sparseChanged) return new GitResult(true, 0, $"{name} is already at {Short(commit)}.");
        var (changes, incoming, blocked) = await InspectPinMoveAsync(engine, layout, name, folder, head, commit, created, ct).ConfigureAwait(false);
        if (blocked is not null) return new GitResult(false, -1, blocked);
        var edits = changes.Edits;
        var restored = await changes.RestoreGeneratedAsync(_git, name, folder, progress, ct).ConfigureAwait(false);
        if (!restored.Ok) return restored;
        var set = await _git.ApplySparseCheckoutAsync(folder, selection, ct).ConfigureAwait(false);
        if (!set.Ok) return new GitResult(false, set.Code, $"Couldn't choose the folders of {name}: {set.Output}");
        changes.BeforeReset(folder, incoming);
        var reset = await _git.HardResetAsync(folder, commit, progress, ct, entry.Url, keepEdits: edits.Count > 0).ConfigureAwait(false);
        if (!reset.Ok) return new GitResult(false, reset.Code, $"Couldn't check out {name} at {Short(commit)}: {reset.Output}");
        changes.AfterReset(folder);
        return new GitResult(true, 0, created ? $"Checked out {name} at {Short(commit)} ({sparse.Count} folder(s))." : head == commit ? $"Updated which folders {name} holds." : $"Moved {name} from {Short(head)} to {Short(commit)}." + (edits.Count > 0 ? $" Kept {edits.Count} edited file(s)." : ""));
    }

    private async Task<(PinnedChanges Changes, IReadOnlyList<string> Incoming, string? Conflict)> InspectPinMoveAsync(
        ProjectEngine engine, ProjectLayout layout, string name, string folder, string? head, string commit, bool created, CancellationToken ct)
    {
        var entries = created ? Array.Empty<GitWorkingEntry>() : await _git.GetWorkingEntriesAsync(folder, ct).ConfigureAwait(false);
        var changes = await engine.Checkouts.InspectPinnedAsync(_git, layout, folder, entries, ct).ConfigureAwait(false);
        if (changes.Edits.Count == 0 || head is null || head == commit) return (changes, [], null);
        var incoming = await _git.GetChangedPathsAsync(folder, head, commit, ct).ConfigureAwait(false);
        return (changes, incoming, EditsInTheWay(name, changes.Edits, incoming));
    }

    // Edits to files the new commit leaves alone stay where they are. Only the ones it changes too stop a move.
    private static string? EditsInTheWay(string name, IReadOnlyList<string> edits, IReadOnlyList<string> incoming)
    {
        var changed = incoming.ToHashSet(StringComparer.Ordinal);
        var both = edits.Where(changed.Contains).ToList();
        if (both.Count == 0) return null;
        var shown = string.Join(", ", both.Take(3)) + (both.Count > 3 ? $" and {both.Count - 3} more" : "");
        return $"{name} has {both.Count} edited file(s) that the new commit changes too, so it wasn't moved: {shown}. Move those edits into a working tree or undo them, then try again.";
    }

    private async Task<(BpmIssue? Problem, string? Done)> RestoreWorkingTreeAsync(ProjectEngine engine, ProjectLayout layout, string name, BpmCheckout checkout, BpmLockCheckout entry, BpmManifest manifest, Action<string>? progress, CancellationToken ct)
    {
        var folder = layout.Checkout(name, checkout);
        if (Directory.Exists(folder))
        {
            if (!_git.IsGitRepo(folder)) return (null, $"{name} is at {folder} (not a git repository).");
            var branch = await _git.GetCurrentBranchAsync(folder, ct).ConfigureAwait(false);
            var head = await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false);
            var changes = (await _git.GetChangesAsync(folder, ct).ConfigureAwait(false)).Count;
            var where = $"{name} is on {branch ?? "a detached HEAD"} at {Short(head)}" + (changes > 0 ? $" with {changes} uncommitted change(s)" : "") + ". Left as it is.";
            if (entry.Commit is { } lockedAt && head != lockedAt && await _git.ResolveCommitAsync(folder, lockedAt, ct).ConfigureAwait(false) is null)
                return (new(BpmIssueLevel.Warning, name, where + $" The lock names {Short(lockedAt)}, which this clone doesn't have; fetch it."), null);
            return (null, where);
        }
        if (!string.IsNullOrWhiteSpace(checkout.Path)) return (new(BpmIssueLevel.Error, name, $"Working tree {name} should be at {folder}, which doesn't exist. BPM doesn't create folders outside {layout.WorkspaceName}."), null);
        var url = Blank(entry.Url) ?? Blank(checkout.Url);
        var wantedBranch = Blank(entry.Branch) ?? Blank(checkout.Branch);
        if (url is null || wantedBranch is null || !GitUrlPolicy.IsSafeRef(wantedBranch)) return (new(BpmIssueLevel.Error, name, $"Working tree {name} needs a url and a branch to be created."), null);

        progress?.Invoke($"Creating working tree {name} on {wantedBranch}…");
        var selection = engine.Checkouts.Selection(checkout, checkout.Sparse ?? [], name == DefaultCheckout(manifest));
        var shared = !string.IsNullOrWhiteSpace(checkout.Repository);
        if (shared)
        {
            var bare = layout.BareRepository(name, checkout);
            if (!Directory.Exists(bare)) return (new(BpmIssueLevel.Error, name, $"{name} shares {Path.GetFileName(bare)}, which doesn't exist yet. Restore the checkout that owns it first."), null);
            var remote = RemoteName(name);
            var setRemote = await _git.SetRemoteAsync(bare, remote, url, ct).ConfigureAwait(false);
            if (!setRemote.Ok) return (new(BpmIssueLevel.Error, name, setRemote.Output), null);
            var fetch = await _git.FetchBranchAsync(bare, url, wantedBranch, $"refs/remotes/{remote}/{wantedBranch}", progress, ct).ConfigureAwait(false);
            var exists = await _git.ResolveCommitAsync(bare, "refs/heads/" + wantedBranch, ct).ConfigureAwait(false) is not null;
            if (!fetch.Ok && !exists)
            {
                return (new(BpmIssueLevel.Error, name, $"Couldn't fetch {wantedBranch} from {url}: {fetch.Output}"), null);
            }
            await _git.PruneWorktreesAsync(bare, ct).ConfigureAwait(false);
            var add = exists
                ? await _git.AddWorktreeAsync(bare, folder, null, wantedBranch, null, ct).ConfigureAwait(false)
                : await _git.AddWorktreeAsync(bare, folder, null, wantedBranch, $"refs/remotes/{remote}/{wantedBranch}", ct).ConfigureAwait(false);
            if (!add.Ok) return (new(BpmIssueLevel.Error, name, $"Couldn't create {folder}: {add.Output}"), null);
            await _git.SetWorktreeConfigAsync(folder, "core.bare", "false", ct).ConfigureAwait(false);
        }
        else
        {
            Directory.CreateDirectory(layout.Workspace);
            var clone = await _git.CloneAsync(url, folder, wantedBranch, progress, ct).ConfigureAwait(false);
            if (!clone.Ok) return (new(BpmIssueLevel.Error, name, $"Couldn't clone {url} ({wantedBranch}): {clone.Output}"), null);
        }
        if (selection.Enabled)
        {
            var set = await _git.ApplySparseCheckoutAsync(folder, selection, ct).ConfigureAwait(false);
            if (!set.Ok) return (new(BpmIssueLevel.Error, name, set.Output), null);
        }
        var now = await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false);
        if (shared)
        {
            var reset = await _git.HardResetAsync(folder, now!, progress, ct).ConfigureAwait(false);
            if (!reset.Ok) return (new(BpmIssueLevel.Error, name, reset.Output), null);
        }
        var note = entry.Commit is { } lockedCommit && lockedCommit != now ? $" The lock was written at {Short(lockedCommit)}; the branch is at {Short(now)} now." : "";
        return (null, $"Created working tree {name} on {wantedBranch} at {Short(now)}.{note}");
    }
}
