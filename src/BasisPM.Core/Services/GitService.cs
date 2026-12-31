using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed partial class GitService
{
    public sealed record RemoteTreeStage(string Repository, string Revision, string Commit, string? Branch);

    public async Task<RemoteTreeStage?> StageRemoteTreeAsync(string url, string revision, string repository, string? branch, CancellationToken ct = default)
    {
        var git = FindGit();
        if (git is null || !IsFetchableUrl(url) || !GitUrlPolicy.IsSafeRef(revision) || Directory.Exists(repository)) return null;
        var keepStage = false;
        try
        {
            var init = await RunAsync(git, new[] { "init", "--bare", repository }, null, null, ct).ConfigureAwait(false);
            if (init.Code != 0) return null;
            var remote = await RunAsync(git, new[] { "remote", "add", "origin", url }, repository, null, ct).ConfigureAwait(false);
            if (remote.Code != 0) return null;
            foreach (var (key, value) in new[]
            {
                ("extensions.worktreeConfig", "true"),
                ("remote.origin.fetch", "+refs/heads/*:refs/heads/*"),
            })
                if (!(await SetConfigAsync(repository, key, value, ct).ConfigureAwait(false)).Ok) return null;
            var fetch = await RunAsync(git, new[] { "fetch", "--no-tags", "--depth=1", "--filter=blob:none", "--", "origin", revision }, repository, null, ct).ConfigureAwait(false);
            if (fetch.Code != 0) return null;
            var commit = await ResolveCommitAsync(repository, "FETCH_HEAD", ct).ConfigureAwait(false);
            if (commit is null) return null;
            if (branch is not null)
            {
                var update = await RunAsync(git, new[] { "update-ref", "refs/heads/" + branch, commit }, repository, null, ct).ConfigureAwait(false);
                if (update.Code != 0) return null;
            }
            var tree = await ListTreeNamesAsync(repository, commit, ct).ConfigureAwait(false);
            if (tree is null) return null;
            keepStage = true;
            return new RemoteTreeStage(repository, revision, commit, branch);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Staging the tree at {revision} in {url}", ex);
            return null;
        }
        finally
        {
            if (!keepStage && Directory.Exists(repository)) FileRetry.DeleteDirectory(repository);
        }
    }

    private static readonly string[] WindowsGitPaths =
    {
        @"C:\Program Files\Git\cmd\git.exe",
        @"C:\Program Files\Git\bin\git.exe",
        @"C:\Program Files (x86)\Git\cmd\git.exe",
    };

    private static readonly IReadOnlyDictionary<string, string> NoOptionalLocks = new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" };

    private string? _cachedGit;
    private readonly bool _allowLocalRemotes;
    private readonly GitRetryPolicy _retry;

    public GitService(bool allowLocalRemotes = false, GitRetryPolicy? retry = null)
    {
        _allowLocalRemotes = allowLocalRemotes;
        _retry = retry ?? GitRetryPolicy.Default;
    }

    private string AllowedProtocols => _allowLocalRemotes ? GitUrlPolicy.AllowedGitProtocols + ":file" : GitUrlPolicy.AllowedGitProtocols;

    private bool IsFetchableUrl(string url) => GitUrlPolicy.IsSafeUrl(url) || (_allowLocalRemotes && Directory.Exists(url));

    public string? FindGit()
    {
        if (_cachedGit is not null && File.Exists(_cachedGit)) return _cachedGit;

        var onPath = ExecutableFinder.SelectFromPath("git", Environment.GetEnvironmentVariable("PATH"), ExecutableFinder.Extensions(Platform.Current),
            path => ExecutableFinder.IsRunnableFile(path) && (!IsAppleGitStub(Platform.Current, path) || AppleDeveloperToolsInstalled()));
        if (onPath is not null) return _cachedGit = onPath;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var found = WindowsGitPaths.FirstOrDefault(File.Exists);
            if (found is not null) return _cachedGit = found;
        }
        return null;
    }

    public bool IsAvailable => FindGit() is not null;

    public static string InstallPage(OSPlatform os) => "https://git-scm.com/install/" + (os == OSPlatform.Windows ? "windows" : os == OSPlatform.OSX ? "mac" : "linux");

    public static bool IsAppleGitStub(OSPlatform os, string path) => os == OSPlatform.OSX && path == "/usr/bin/git";

    public static bool IsDeveloperDirectoryWithGit(int exitCode, string output, Func<string, bool> fileExists) =>
        exitCode == 0 && output.Trim() is { Length: > 0 } folder && fileExists(folder.TrimEnd('/') + "/usr/bin/git");

    private static bool? _appleToolsInstalled;
    private static DateTime _appleToolsChecked;

    private static bool AppleDeveloperToolsInstalled()
    {
        if (_appleToolsInstalled == true || _appleToolsInstalled == false && DateTime.UtcNow - _appleToolsChecked < TimeSpan.FromSeconds(30)) return _appleToolsInstalled.Value;
        var installed = false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/xcode-select", "-p") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true });
            if (process is not null)
            {
                var output = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
                if (process.WaitForExit(5000)) installed = IsDeveloperDirectoryWithGit(process.ExitCode, output.Result, File.Exists);
                else process.Kill();
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { DiagnosticLog.Write("Checking for the Xcode command line tools", ex); }
        _appleToolsChecked = DateTime.UtcNow;
        return (_appleToolsInstalled = installed).Value;
    }

    public GitCloneCache? CloneCache { get; set; }

    public bool CanFetch(string? url) => !string.IsNullOrWhiteSpace(url) && IsFetchableUrl(url.Trim());

    public Task<GitResult> CloneAsync(string url, string destPath, string? branch, Action<string>? onProgress = null, CancellationToken ct = default, IReadOnlyCollection<string>? sparsePatterns = null) =>
        CloneCoreAsync(url, destPath, branch, null, onProgress, ct, sparsePatterns);

    private async Task<GitResult> CloneCoreAsync(string url, string destPath, string? branch, string? checkoutRef, Action<string>? onProgress, CancellationToken ct, IReadOnlyCollection<string>? sparsePatterns = null)
    {
        var git = FindGit() ?? throw new InvalidOperationException("Git was not found. Install Git and make sure it is on your PATH.");
        if (!IsFetchableUrl(url))
            return new GitResult(false, -1, "Refused to clone: the URL uses an unsupported or unsafe git transport.");
        if (!GitUrlPolicy.IsSafeRef(branch))
            return new GitResult(false, -1, "Refused to clone: the branch name is not valid.");
        var sparse = sparsePatterns is { Count: > 0 };
        if (sparse && !IsSparsePatternList(sparsePatterns!))
            return new GitResult(false, -1, "Refused to clone: a folder to leave out is not valid.");

        var options = new List<string> { "--progress" };
        if (sparse || checkoutRef is not null) options.Add("--no-checkout");
        if (!string.IsNullOrWhiteSpace(branch))
        {
            options.Add("--branch");
            options.Add(branch.Trim());
        }

        var cached = CloneCache is { IsEnabled: true } cache ? await CloneThroughCacheAsync(cache, git, url, destPath, options, checkoutRef ?? branch, onProgress, ct).ConfigureAwait(false) : null;
        var (code, _, err) = cached ?? await RunAsync(git, CloneArgs(options, url, destPath), null, onProgress, ct).ConfigureAwait(false);
        if (code == 0 && checkoutRef is not null)
        {
            var (refCode, refOut, refErr) = await RunGitAsync(destPath, new[] { "checkout", checkoutRef, "--" }, onProgress, ct).ConfigureAwait(false);
            return refCode == 0 ? new GitResult(true, 0, err.Trim()) : new GitResult(false, refCode, $"Cloned, but couldn't check out '{checkoutRef}': {Combine(refOut, refErr)}");
        }
        if (code != 0 || !sparse) return new GitResult(code == 0, code, err.Trim());
        var set = await SetSparseCheckoutAsync(destPath, sparsePatterns!, ct).ConfigureAwait(false);
        if (!set.Ok) return new GitResult(false, set.Code, $"Cloned, but couldn't leave out the chosen folders: {set.Output}");
        var checkout = await GetCurrentBranchAsync(destPath, ct).ConfigureAwait(false) ?? "HEAD";
        var (checkoutCode, checkoutOut, checkoutErr) = await RunGitAsync(destPath, new[] { "checkout", "--progress", checkout, "--" }, onProgress, ct).ConfigureAwait(false);
        return checkoutCode == 0 ? new GitResult(true, 0, err.Trim()) : new GitResult(false, checkoutCode, $"Cloned, but couldn't check out its files: {Combine(checkoutOut, checkoutErr)}");
    }

    private static List<string> CloneArgs(IEnumerable<string> options, string url, string destPath)
    {
        var args = new List<string> { "clone" };
        args.AddRange(options);
        args.Add("--");            // no option may follow — url/dest are positional even if they start with '-'
        args.Add(url);
        args.Add(destPath);
        return args;
    }

    private async Task<(int Code, string Stdout, string Stderr)?> CloneThroughCacheAsync(GitCloneCache cache, string git, string url, string destPath, List<string> options, string? wantedRef, Action<string>? onProgress, CancellationToken ct)
    {
        string mirror;
        try { mirror = cache.MirrorPathFor(url); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            DiagnosticLog.Write($"Finding the clone cache entry for {url}", ex);
            return null;
        }
        using var lease = await cache.AcquireAsync(mirror, cache.LockWait, ct).ConfigureAwait(false);
        if (lease is null) return null;
        if (!await MirrorHoldsAsync(git, mirror, wantedRef, ct).ConfigureAwait(false) && !await RefreshMirrorAsync(git, url, mirror, onProgress, ct).ConfigureAwait(false)) return null;
        var target = Path.GetFullPath(destPath);
        var existed = Directory.Exists(target);
        if (existed && Directory.EnumerateFileSystemEntries(target).Any()) return null;
        var cachedOptions = options.Concat(new[] { "--no-hardlinks" });
        var result = await RunAsync(git, CloneArgs(cachedOptions, mirror, destPath), null, onProgress, ct, environment: LocalMirror).ConfigureAwait(false);
        if (result.Code == 0)
        {
            var origin = await RunAsync(git, new[] { "-C", target, "remote", "set-url", "origin", url }, null, null, ct).ConfigureAwait(false);
            if (origin.Code == 0)
            {
                return result;
            }
            result = origin;
        }
        DiagnosticLog.Write($"Cloning {url} through the clone cache", new InvalidOperationException(result.Stderr.Trim()));
        return TryClearCloneTarget(target, existed) ? null : result;
    }

    public async Task<bool> WarmCacheAsync(string url, string? wantedRef, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (CloneCache is not { IsEnabled: true } cache || FindGit() is not { } git || !IsFetchableUrl(url) || !GitUrlPolicy.IsSafeRef(wantedRef))
        {
            return false;
        }
        string mirror;
        try { mirror = cache.MirrorPathFor(url); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            DiagnosticLog.Write($"Finding the clone cache entry for {url}", ex);
            return false;
        }
        using var lease = await cache.AcquireAsync(mirror, cache.LockWait, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return false;
        }
        return await MirrorHoldsAsync(git, mirror, wantedRef, ct).ConfigureAwait(false) || await RefreshMirrorAsync(git, url, mirror, onProgress, ct).ConfigureAwait(false);
    }

    private static readonly IReadOnlyDictionary<string, string> LocalMirror = new Dictionary<string, string> { ["GIT_ALLOW_PROTOCOL"] = "file" };

    private static readonly TimeSpan RecentRefresh = TimeSpan.FromMinutes(1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _refreshedMirrors = new(StringComparer.OrdinalIgnoreCase);

    private async Task<bool> MirrorHoldsAsync(string git, string mirror, string? wantedRef, CancellationToken ct)
    {
        if (!GitCloneCache.IsMirror(mirror))
        {
            return false;
        }
        var recent = _refreshedMirrors.TryGetValue(mirror, out var refreshed) && DateTime.UtcNow - refreshed < RecentRefresh;
        if (string.IsNullOrWhiteSpace(wantedRef))
        {
            return recent;
        }
        var gitDir = "--git-dir=" + mirror;
        var name = wantedRef.Trim();
        async Task<bool> Has(string rev) => (await RunAsync(git, new[] { gitDir, "rev-parse", "--verify", "--quiet", rev + "^{commit}" }, Path.GetDirectoryName(mirror), null, ct).ConfigureAwait(false)).Code == 0;
        if (await Has("refs/tags/" + name).ConfigureAwait(false))
        {
            return true;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(name, "^[0-9a-fA-F]{7,64}$") && await Has(name).ConfigureAwait(false))
        {
            return true;
        }
        return recent && await Has("refs/heads/" + name).ConfigureAwait(false);
    }

    private async Task<bool> RefreshMirrorAsync(string git, string url, string mirror, Action<string>? onProgress, CancellationToken ct)
    {
        var cacheFolder = Path.GetDirectoryName(mirror);
        if (GitCloneCache.IsMirror(mirror))
        {
            var gitDir = "--git-dir=" + mirror;
            var fetch = await RunAsync(git, new[] { gitDir, "fetch", "--prune", "--progress", "--", url, "+refs/heads/*:refs/heads/*", "+refs/tags/*:refs/tags/*" }, cacheFolder, onProgress, ct).ConfigureAwait(false);
            if (fetch.Code == 0)
            {
                _refreshedMirrors[mirror] = DateTime.UtcNow;
                return true;
            }
            var bare = await RunAsync(git, new[] { gitDir, "rev-parse", "--is-bare-repository" }, cacheFolder, null, ct).ConfigureAwait(false);
            if (bare.Code == 0 && bare.Stdout.Trim() == "true")
            {
                DiagnosticLog.Write($"Refreshing the cached copy of {url}", new InvalidOperationException(fetch.Stderr.Trim()));
                return true;
            }
        }
        if (Directory.Exists(mirror) && !TryClearCloneTarget(mirror, keepFolder: false)) return false;
        var clone = await RunAsync(git, CloneArgs(new[] { "--bare", "--progress" }, url, mirror), null, onProgress, ct).ConfigureAwait(false);
        if (clone.Code == 0)
        {
            _refreshedMirrors[mirror] = DateTime.UtcNow;
            return true;
        }
        DiagnosticLog.Write($"Caching a copy of {url}", new InvalidOperationException(clone.Stderr.Trim()));
        if (Directory.Exists(mirror)) TryClearCloneTarget(mirror, keepFolder: false);
        return false;
    }

    /// <summary>Clones, then checks out a specific ref — works for a branch, tag, OR commit (unlike clone --branch).</summary>
    public async Task<GitResult> CloneAtAsync(string url, string destPath, string? gitRef, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (!GitUrlPolicy.IsSafeRef(gitRef))
            return new GitResult(false, -1, $"Refused to check out '{gitRef}': the ref is not valid.");
        return await CloneCoreAsync(url, destPath, null, string.IsNullOrWhiteSpace(gitRef) ? null : gitRef.Trim(), onProgress, ct).ConfigureAwait(false);
    }

    public async Task<GitResult> PullAsync(string repoRoot, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "pull", "--ff-only", "--progress" }, onProgress, ct).ConfigureAwait(false);
        var combined = string.Join('\n', new[] { outText.Trim(), err.Trim() }.Where(s => s.Length > 0));
        return new GitResult(code == 0, code, combined);
    }

    public async Task<GitResult> FetchAsync(string repoRoot, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var fetched = await FetchRemotesAsync(repoRoot, onProgress, ct).ConfigureAwait(false);
        if (fetched.Failed.Count == 0)
        {
            return new GitResult(fetched.Ok, fetched.Code, fetched.Output);
        }
        return new GitResult(false, fetched.Code, string.Join('\n', fetched.Failed.Select(f => $"Couldn't fetch remote \"{f.Remote}\"{(f.Url is null ? "" : $" ({f.Url})")}: {f.Reason}")));
    }

    // Fetches every remote and names each one that failed, with its URL and git's reason. git's own summary is only
    // "could not fetch <name>", with the reason printed earlier and, when several remotes fail, not tied to any of them.
    // These are remotes the project's owner set up, so one on a folder (a local clone used as a fork) is fetched too.
    public async Task<GitFetchResult> FetchRemotesAsync(string repoRoot, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var (code, _, err) = await RunGitAsync(repoRoot, new[] { "fetch", "--all", "--prune", "--progress" }, onProgress, ct, environment: OwnRemotes).ConfigureAwait(false);
        if (code == 0)
        {
            return new GitFetchResult(true, code, err.Trim(), Array.Empty<GitRemoteFailure>());
        }
        var names = err.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith(CouldNotFetch, StringComparison.Ordinal))
            .Select(l => l[CouldNotFetch.Length..].Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            // With a single remote git fetches it directly and prints no "could not fetch" line.
            var (listed, remotes, _) = await RunGitAsync(repoRoot, new[] { "remote" }, null, ct).ConfigureAwait(false);
            var all = listed == 0 ? remotes.Split('\n',StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
            if (all.Length == 1)
            {
                names.Add(all[0]);
            }
        }
        var failed = new List<GitRemoteFailure>();
        foreach (var name in names)
        {
            var reason = FetchReason(err);
            if (names.Count > 1)
            {
                var (_, _, alone) = await RunGitAsync(repoRoot, new[] { "fetch", "--prune", name }, null, ct, environment: OwnRemotes).ConfigureAwait(false);
                reason = FetchReason(alone);
            }
            failed.Add(new GitRemoteFailure(name, await GetRemoteUrlAsync(repoRoot, name, ct).ConfigureAwait(false), reason));
        }
        return new GitFetchResult(false, code, err.Trim(), failed);
    }

    private const string CouldNotFetch = "error: could not fetch ";

    private static readonly IReadOnlyDictionary<string, string> OwnRemotes = new Dictionary<string, string> { ["GIT_ALLOW_PROTOCOL"] = GitUrlPolicy.AllowedGitProtocols + ":file" };

    private static string FetchReason(string err)
    {
        var lines = err.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var fatal = lines.FirstOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal))
            ?? lines.FirstOrDefault(l => l.StartsWith("error:", StringComparison.Ordinal) && !l.StartsWith(CouldNotFetch, StringComparison.Ordinal));
        if (fatal is not null)
        {
            return fatal[(fatal.IndexOf(':') + 1)..].Trim();
        }
        return lines.LastOrDefault(l => !l.StartsWith(CouldNotFetch, StringComparison.Ordinal)) ?? "";
    }

    public async Task<string> GetBranchAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--abbrev-ref", "HEAD" }, null, ct).ConfigureAwait(false);
        return code == 0 ? outText.Trim() : "unknown";
    }

    public async Task<string> GetShortCommitAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--short", "HEAD" }, null, ct).ConfigureAwait(false);
        return code == 0 ? outText.Trim() : "";
    }

    public async Task<AheadBehind> GetAheadBehindAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-list", "--left-right", "--count", "HEAD...@{u}" }, null, ct).ConfigureAwait(false);
        if (code != 0) return AheadBehind.None;
        var parts = outText.Trim().Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var ahead) && int.TryParse(parts[1], out var behind))
            return new AheadBehind(true, ahead, behind, await GetUpstreamNameAsync(repoRoot, ct).ConfigureAwait(false));
        return AheadBehind.None;
    }

    public async Task<string?> GetUpstreamNameAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}" }, null, ct).ConfigureAwait(false);
        var name = outText.Trim();
        return code == 0 && name.Length > 0 ? name : null;
    }

    public async Task<GitStatus> GetStatusAsync(string repoRoot, CancellationToken ct = default)
    {
        var branchTask = GetBranchAsync(repoRoot, ct);
        var commitTask = GetShortCommitAsync(repoRoot, ct);
        var upstreamTask = GetAheadBehindAsync(repoRoot, ct);
        var changes = await GetChangesAsync(repoRoot, ct).ConfigureAwait(false);
        return new GitStatus(await branchTask, await commitTask, changes, await upstreamTask);
    }

    /// <summary>Working-tree changes only (one <c>git status</c> call) — no branch/commit/upstream lookups.</summary>
    public async Task<IReadOnlyList<GitFileChange>> GetChangesAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "status", "--porcelain=v1", "--untracked-files=all" }, null, ct, null, NoOptionalLocks).ConfigureAwait(false);
        var changes = new List<GitFileChange>();
        if (code == 0)
        {
            foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length < 4) continue;
                var xy = line[..2];
                var rest = line[3..].Trim();
                if (rest.Contains(" -> ", StringComparison.Ordinal))
                    rest = rest[(rest.IndexOf(" -> ", StringComparison.Ordinal) + 4)..];
                rest = rest.Trim('"');
                var staged = xy[0] is not ' ' and not '?';
                changes.Add(new GitFileChange(xy, rest, DetermineKind(xy), staged));
            }
            changes.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
        }
        return changes;
    }

    public async Task<string> GetDiffAsync(string repoRoot, GitFileChange change, CancellationToken ct = default)
    {
        if (change.Kind == GitChangeKind.Untracked)
        {
            var (_, outUntracked, _) = await RunGitAsync(repoRoot,
                new[] { "diff", "--no-index", "--", NullDevice, change.Path }, null, ct).ConfigureAwait(false);
            return outUntracked.Length > 0 ? outUntracked : "(new file — no textual preview)";
        }

        var args = change.Staged
            ? new[] { "diff", "HEAD", "--", change.Path }
            : new[] { "diff", "--", change.Path };
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        if (outText.Trim().Length > 0) return outText;
        return code == 0 ? "(no textual changes)" : err.Trim();
    }

    public async Task<IReadOnlyList<string>> ListRemoteBranchesAsync(string url, CancellationToken ct = default)
    {
        var git = FindGit();
        if (git is null || !GitUrlPolicy.IsSafeUrl(url)) return Array.Empty<string>();
        var (code, outText, _) = await RunAsync(git, new[] { "ls-remote", "--heads", url }, null, null, ct).ConfigureAwait(false);
        if (code != 0) return Array.Empty<string>();
        var branches = new List<string>();
        foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = line.IndexOf("refs/heads/", StringComparison.Ordinal);
            if (idx >= 0) branches.Add(line[(idx + "refs/heads/".Length)..].Trim());
        }
        return branches;
    }

    /// <summary>Remote tag names (annotated-tag peels dropped/deduped). Works for any host, no token needed.</summary>
    public async Task<IReadOnlyList<string>> ListRemoteTagsAsync(string url, CancellationToken ct = default)
    {
        var git = FindGit();
        if (git is null || !GitUrlPolicy.IsSafeUrl(url)) return Array.Empty<string>();
        var (code, outText, _) = await RunAsync(git, new[] { "ls-remote", "--tags", url }, null, null, ct).ConfigureAwait(false);
        if (code != 0) return Array.Empty<string>();
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = line.IndexOf("refs/tags/", StringComparison.Ordinal);
            if (idx < 0) continue;
            var tag = line[(idx + "refs/tags/".Length)..].Trim();
            if (tag.EndsWith("^{}", StringComparison.Ordinal)) tag = tag[..^3]; // annotated-tag peel
            if (tag.Length > 0 && seen.Add(tag)) tags.Add(tag);
        }
        return tags;
    }

    public bool IsGitRepo(string path)
    {
        try { return Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")); }
        catch (Exception ex) { DiagnosticLog.Write($"Checking whether {path} is a Git repository", ex); return false; }
    }

    /// <summary>
    /// The repository's <b>common</b> git directory (absolute) via <c>git rev-parse --git-common-dir</c>.
    /// That's where shared state such as <c>info/exclude</c> lives, and — unlike the <c>.git</c> pointer
    /// inside a linked worktree, which names the per-worktree dir — it resolves to the shared dir. Null
    /// when git isn't available, <paramref name="repoRoot"/> isn't a repo, or the command fails.
    /// Runs synchronously: its one caller (best-effort <see cref="GitExclude"/>) is itself synchronous,
    /// and the output is a single short line so draining the pipes inline can't deadlock.
    /// </summary>
    public string? GetCommonGitDir(string repoRoot)
    {
        var git = FindGit();
        if (git is null || string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = git,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = repoRoot,
            };
            psi.ArgumentList.Add("rev-parse");
            psi.ArgumentList.Add("--git-common-dir");
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

            using var p = Process.Start(psi);
            if (p is null) return null;
            var outText = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) return null;

            var printed = outText.Trim();
            if (printed.Length == 0) return null;
            // git prints ".git" (or another relative path) for the main worktree and an absolute path
            // for a linked one; resolve against repoRoot so both become a concrete directory.
            var full = Path.IsPathRooted(printed) ? printed : Path.GetFullPath(Path.Combine(repoRoot, printed));
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) { DiagnosticLog.Write($"Resolving the common Git directory for {repoRoot}", ex); return null; }
    }

    // ---- write-side operations (publish wizard): init / add / commit / remote / push / tag ----

    public async Task<GitResult> InitAsync(string repoRoot, string defaultBranch = "main", CancellationToken ct = default)
    {
        Directory.CreateDirectory(repoRoot);
        var (code, _, err) = await RunGitAsync(repoRoot, new[] { "init", "-b", defaultBranch }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, err.Trim());
    }

    public async Task<GitResult> AddAllAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, _, err) = await RunGitAsync(repoRoot, new[] { "add", "-A" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, err.Trim());
    }

    /// <summary>Commits staged changes. Passes identity via -c so a fresh install with no global git config still works.</summary>
    public async Task<GitResult> CommitAsync(string repoRoot, string message, string? authorName = null, string? authorEmail = null, CancellationToken ct = default)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(authorName)) { args.Add("-c"); args.Add($"user.name={authorName.Trim()}"); }
        if (!string.IsNullOrWhiteSpace(authorEmail)) { args.Add("-c"); args.Add($"user.email={authorEmail.Trim()}"); }
        args.Add("commit");
        args.Add("-m");
        args.Add(message);
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    /// <summary>Creates and switches to a new branch (for the PR flow).</summary>
    public async Task<GitResult> CheckoutNewBranchAsync(string repoRoot, string branch, CancellationToken ct = default)
    {
        if (!GitUrlPolicy.IsSafeRef(branch))
            return new GitResult(false, -1, $"Refused to create branch '{branch}': the name is not valid.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "checkout", "-b", branch }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    /// <summary>Switches to an existing branch (a local branch, or a remote one git can check out and track).</summary>
    public async Task<GitResult> CheckoutAsync(string repoRoot, string branch, CancellationToken ct = default)
    {
        if (!GitUrlPolicy.IsSafeRef(branch))
            return new GitResult(false, -1, $"Refused to switch to '{branch}': the name is not valid.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "checkout", branch }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> CheckoutDetachedAsync(string repoRoot, string rev, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rev) || !GitUrlPolicy.IsSafeRef(rev))
            return new GitResult(false, -1, $"Refused to check out '{rev}': the ref is not valid.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "-c", "advice.detachedHead=false", "checkout", "--detach", rev.Trim(), "--" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    /// <summary>
    /// Branches this repo can switch to: local heads plus remote-tracking branches (remote prefix
    /// stripped, deduped against locals). Fetch first if you want branches added on the remote since clone.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListBranchesAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot,
            new[] { "for-each-ref", "--format=%(refname)", "refs/heads", "refs/remotes" }, null, ct).ConfigureAwait(false);
        if (code != 0) return Array.Empty<string>();

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var refName = line.Trim();
            string? branch = null;
            if (refName.StartsWith("refs/heads/", StringComparison.Ordinal))
                branch = refName["refs/heads/".Length..];
            else if (refName.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                var rest = refName["refs/remotes/".Length..];        // "<remote>/<branch...>"
                var slash = rest.IndexOf('/');
                if (slash < 0) continue;
                branch = rest[(slash + 1)..];
                if (branch is "HEAD") continue;                       // the remote's symbolic default ref
            }
            if (!string.IsNullOrEmpty(branch) && seen.Add(branch)) names.Add(branch);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    public async Task<string?> GetRemoteUrlAsync(string repoRoot, string remote = "origin", CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "remote", "get-url", remote }, null, ct).ConfigureAwait(false);
        return code == 0 ? outText.Trim() : null;
    }

    /// <summary>Sets a local git config value (e.g. core.autocrlf) on a repo.</summary>
    public async Task<GitResult> SetConfigAsync(string repoRoot, string key, string value, CancellationToken ct = default)
    {
        var (code, _, err) = await RunGitAsync(repoRoot, new[] { "config", key, value }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, err.Trim());
    }

    /// <summary>Adds the remote, or updates its URL when it already exists.</summary>
    public async Task<GitResult> SetRemoteAsync(string repoRoot, string remote, string url, CancellationToken ct = default)
    {
        var existing = await GetRemoteUrlAsync(repoRoot, remote, ct).ConfigureAwait(false);
        var args = existing is null ? new[] { "remote", "add", remote, url } : new[] { "remote", "set-url", remote, url };
        var (code, _, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, err.Trim());
    }

    /// <summary><paramref name="remoteOrUrl"/> may be a token-embedded URL, so credentials never persist in .git/config.</summary>
    public async Task<GitResult> PushAsync(string repoRoot, string remoteOrUrl, string branch, bool setUpstream = false, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var args = new List<string> { "push", "--progress" };
        if (setUpstream) args.Add("-u");
        args.Add(remoteOrUrl);
        args.Add(branch);
        var (code, outText, err) = await RunGitAsync(repoRoot, args, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> TagAsync(string repoRoot, string tag, string? message = null, CancellationToken ct = default)
    {
        var args = string.IsNullOrWhiteSpace(message)
            ? new[] { "tag", tag }
            : new[] { "tag", "-a", tag, "-m", message };
        var (code, _, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, err.Trim());
    }

    public async Task<GitResult> TagAnnotatedAsync(string repoRoot, string tag, string message, string name, string email, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tag) || !GitUrlPolicy.IsSafeRef(tag))
            return new GitResult(false, -1, $"Refused to create tag '{tag}': the name is not valid.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "-c", $"user.name={name.Trim()}", "-c", $"user.email={email.Trim()}", "tag", "-a", tag.Trim(), "-m", message }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> DeleteTagAsync(string repoRoot, string tag, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tag) || !GitUrlPolicy.IsSafeRef(tag)) return new GitResult(false, -1, $"Refused to delete tag '{tag}'.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "tag", "-d", tag.Trim() }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<IReadOnlyList<string>> ListTagsAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "tag", "--list" }, null, ct).ConfigureAwait(false);
        return code == 0 ? outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
    }

    public async Task<string?> GetLastTagAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "describe", "--tags", "--abbrev=0", "HEAD" }, null, ct).ConfigureAwait(false);
        var tag = outText.Trim();
        return code == 0 && tag.Length > 0 ? tag : null;
    }

    public async Task<DateTimeOffset?> GetCommitDateAsync(string repoRoot, string rev, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rev) || !GitUrlPolicy.IsSafeRef(rev)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "show", "-s", "--format=%cI", rev.Trim(), "--" }, null, ct).ConfigureAwait(false);
        return code == 0 && DateTimeOffset.TryParse(outText.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date) ? date : null;
    }

    public async Task<GitResult> PushRefsAsync(string repoRoot, string remoteOrUrl, IReadOnlyList<string> refspecs, bool atomic, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (refspecs.Count == 0 || refspecs.Any(r => string.IsNullOrWhiteSpace(r) || r.TrimStart().StartsWith('-')))
            return new GitResult(false, -1, "Refused to push: a ref name is not valid.");
        var args = new List<string> { "push", "--progress" };
        if (atomic) args.Add("--atomic");
        args.Add(remoteOrUrl);
        args.AddRange(refspecs);
        var (code, outText, err) = await RunGitAsync(repoRoot, args, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> ResetSoftAsync(string repoRoot, string rev, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rev) || !GitUrlPolicy.IsSafeRef(rev)) return new GitResult(false, -1, $"Refused to reset to '{rev}'.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "reset", "-q", "--soft", rev.Trim() }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    // ---- update / merge operations (Update Basis) ----

    public async Task<Version?> GetVersionAsync(CancellationToken ct = default)
    {
        var git = FindGit();
        if (git is null) return null;
        var (code, outText, _) = await RunAsync(git, new[] { "--version" }, null, null, ct).ConfigureAwait(false);
        return code == 0 ? ParseVersion(outText) : null;
    }

    public static Version? ParseVersion(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!match.Success) return null;
        var patch = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
        return new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), patch);
    }

    public async Task<IReadOnlyDictionary<string, string>> ListRemoteHeadsAsync(string url, CancellationToken ct = default)
    {
        var heads = new Dictionary<string, string>(StringComparer.Ordinal);
        var git = FindGit();
        if (git is null || !IsFetchableUrl(url)) return heads;
        var (code, outText, _) = await RunAsync(git, new[] { "ls-remote", "--heads", "--", url }, null, null, ct).ConfigureAwait(false);
        if (code != 0) return heads;
        foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('\t');
            if (parts.Length == 2 && parts[1].StartsWith("refs/heads/", StringComparison.Ordinal))
                heads[parts[1]["refs/heads/".Length..]] = parts[0];
        }
        return heads;
    }

    public async Task<GitResult> FetchBranchAsync(string repoRoot, string url, string branch, string localRef, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (!IsFetchableUrl(url)) return new GitResult(false, -1, "Refused to fetch: the URL uses an unsupported or unsafe git transport.");
        if (string.IsNullOrWhiteSpace(branch) || !GitUrlPolicy.IsSafeRef(branch) || !localRef.StartsWith("refs/", StringComparison.Ordinal))
            return new GitResult(false, -1, $"Refused to fetch '{branch}': the branch name is not valid.");
        var args = new[] { "fetch", "--no-tags", "--progress", "--", url, $"+refs/heads/{branch.Trim()}:{localRef}" };
        var (code, outText, err) = await RunGitAsync(repoRoot, args, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<string?> ResolveCommitAsync(string repoRoot, string rev, CancellationToken ct = default)
    {
        if (!GitUrlPolicy.IsSafeRef(rev)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--verify", "--quiet", $"{rev}^{{commit}}" }, null, ct).ConfigureAwait(false);
        var sha = outText.Trim();
        return code == 0 && sha.Length > 0 ? sha : null;
    }

    public async Task<string?> GetCurrentBranchAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "symbolic-ref", "--quiet", "--short", "HEAD" }, null, ct).ConfigureAwait(false);
        var name = outText.Trim();
        return code == 0 && name.Length > 0 ? name : null;
    }

    public async Task<bool> IsAncestorAsync(string repoRoot, string ancestor, string descendant, CancellationToken ct = default)
    {
        var (code, _, _) = await RunGitAsync(repoRoot, new[] { "merge-base", "--is-ancestor", ancestor, descendant }, null, ct).ConfigureAwait(false);
        return code == 0;
    }

    public Task<string?> GetMergeBaseAsync(string repoRoot, string a, string b, CancellationToken ct = default) =>
        GetMergeBaseAsync(repoRoot, a, new[] { b }, ct);

    public async Task<string?> GetMergeBaseAsync(string repoRoot, string a, IReadOnlyCollection<string> others, CancellationToken ct = default)
    {
        if (others.Count == 0) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "merge-base", a }.Concat(others), null, ct).ConfigureAwait(false);
        var sha = outText.Trim();
        return code == 0 && sha.Length > 0 ? sha : null;
    }

    public async Task<IReadOnlyList<string>> ListRefsAsync(string repoRoot, IEnumerable<string> patterns, int max, CancellationToken ct = default)
    {
        var args = new List<string> { "for-each-ref", "--sort=-committerdate", $"--count={max}", "--format=%(refname)" };
        args.AddRange(patterns);
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return code == 0 ? outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
    }

    public async Task<string?> ShowFileAsync(string repoRoot, string rev, string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rev) || !GitUrlPolicy.IsSafeRef(rev)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "show", $"{rev.Trim()}:{path}" }, null, ct).ConfigureAwait(false);
        return code == 0 ? outText : null;
    }

    public Task<int> CountCommitsAsync(string repoRoot, string range, CancellationToken ct = default) => CountCommitsAsync(repoRoot, range, null, ct);

    public async Task<int> CountCommitsAsync(string repoRoot, string range, string? path, CancellationToken ct = default)
    {
        var args = new List<string> { "rev-list", "--count", range, "--" };
        if (!string.IsNullOrEmpty(path)) args.Add(Literal(path));
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return code == 0 && int.TryParse(outText.Trim(), out var count) ? count : 0;
    }

    public Task<IReadOnlyList<GitCommitInfo>> GetLogAsync(string repoRoot, string range, int max, CancellationToken ct = default) => GetLogAsync(repoRoot, range, max, null, ct);

    public async Task<IReadOnlyList<GitCommitInfo>> GetLogAsync(string repoRoot, string range, int max, string? path, CancellationToken ct = default)
    {
        var args = new List<string> { "log", "--no-color", $"--max-count={max}", "--format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1e", range, "--" };
        if (!string.IsNullOrEmpty(path)) args.Add(Literal(path));
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        var commits = new List<GitCommitInfo>();
        if (code != 0) return commits;
        foreach (var record in outText.Split('\x1e'))
        {
            var fields = record.Trim('\r', '\n').Split('\x1f');
            if (fields.Length < 5 || fields[0].Length == 0) continue;
            var when = long.TryParse(fields[3], out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : DateTimeOffset.MinValue;
            commits.Add(new GitCommitInfo(fields[0], fields[1], fields[2], when, fields[4]));
        }
        return commits;
    }

    public Task<IReadOnlyList<string>> GetFirstParentHistoryAsync(string repoRoot, string rev, CancellationToken ct = default) => GetFirstParentHistoryAsync(repoRoot, rev, null, ct);

    public async Task<IReadOnlyList<string>> GetFirstParentHistoryAsync(string repoRoot, string rev, string? exclude, CancellationToken ct = default)
    {
        var args = new List<string> { "rev-list", "--first-parent", rev };
        if (!string.IsNullOrEmpty(exclude)) args.Add("^" + exclude);
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        if (code != 0) return Array.Empty<string>();
        return outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task<IReadOnlyList<string>> GetChangedPathsAsync(string repoRoot, string from, string to, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "diff", "--name-only", "--no-renames", "--no-ext-diff", "-z", from, to, "--" }, null, ct).ConfigureAwait(false);
        return code == 0 ? SplitNul(outText) : Array.Empty<string>();
    }

    public async Task<TreeDiffStats?> GetTreeDiffStatsAsync(string repoRoot, string from, string to, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "diff-tree", "-r", "--no-renames", "--name-status", "-z", from, to }, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        int added = 0, deleted = 0, modified = 0;
        var fields = SplitNul(outText);
        for (var i = 0; i + 1 < fields.Count; i += 2)
        {
            switch (fields[i][0])
            {
                case 'A': added++; break;
                case 'D': deleted++; break;
                default: modified++; break;
            }
        }
        return new TreeDiffStats(added, deleted, modified);
    }

    public async Task<int> CountTreeFilesAsync(string repoRoot, string treeish, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-tree", "-r", "--name-only", "-z", treeish }, null, ct).ConfigureAwait(false);
        return code == 0 ? SplitNul(outText).Count : 0;
    }

    public async Task<string?> ResolveObjectAsync(string repoRoot, string spec, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(spec) || spec.StartsWith('-') || spec.Any(char.IsControl)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--verify", "--quiet", spec }, null, ct).ConfigureAwait(false);
        var sha = outText.Trim();
        return code == 0 && sha.Length > 0 ? sha : null;
    }

    public async Task<IReadOnlyList<string>?> ListTreeNamesAsync(string repoRoot, string treeish, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(treeish) || treeish.StartsWith('-') || treeish.Any(char.IsControl)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-tree", "-z", "--name-only", treeish }, null, ct).ConfigureAwait(false);
        return code == 0 ? SplitNul(outText) : null;
    }

    public async Task<IReadOnlyDictionary<string, string>?> ListTreeBlobsAsync(string repoRoot, string tree, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tree) || tree.StartsWith('-') || tree.Any(char.IsControl)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-tree", "-r", "-z", tree }, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        var blobs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in SplitNul(outText))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0) continue;
            var meta = entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (meta.Length == 3) blobs[entry[(tab + 1)..]] = meta[0] + " " + meta[2];
        }
        return blobs;
    }

    public async Task<string?> FindCommitWithTreeAsync(string repoRoot, string path, string tree, int maxCommits, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tree) || path.StartsWith('-') || path.Any(char.IsControl)) return null;
        var args = new List<string> { "rev-list", "--all", $"--max-count={maxCommits}" };
        if (path.Length > 0) { args.Add("--"); args.Add(path); }
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        var commits = outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (commits.Length == 0) return null;
        var stdin = string.Join('\n', commits.Select(c => path.Length == 0 ? c + "^{tree}" : c + ":" + path)) + "\n";
        var (catCode, catOut, _) = await RunGitAsync(repoRoot, new[] { "cat-file", "--batch-check=%(objectname)" }, null, ct, stdin).ConfigureAwait(false);
        if (catCode != 0) return null;
        var lines = catOut.Split('\n', StringSplitOptions.TrimEntries);
        for (var i = 0; i < commits.Length && i < lines.Length; i++)
            if (string.Equals(lines[i], tree, StringComparison.OrdinalIgnoreCase)) return commits[i];
        return null;
    }

    public async Task<bool> IsPartialCloneAsync(string repoRoot, CancellationToken ct = default)
    {
        if (await GetConfigValueAsync(repoRoot, "extensions.partialclone", ct).ConfigureAwait(false) is not null) return true;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "config", "--get-regexp", @"^remote\..*\.promisor$" }, null, ct).ConfigureAwait(false);
        return code == 0 && outText.Split('\n').Any(line => line.TrimEnd().EndsWith(" true", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<DateTimeOffset?> GetLastCommitTimeAsync(string repoRoot, string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('-') || path.Any(char.IsControl)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "log", "-1", "--format=%ct", "HEAD", "--", path }, null, ct).ConfigureAwait(false);
        return code == 0 && long.TryParse(outText.Trim(), out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
    }

    public async Task<IReadOnlySet<string>> ListTrackedFilesAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-files", "-z" }, null, ct).ConfigureAwait(false);
        return code == 0 ? new HashSet<string>(SplitNul(outText), StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>The ignore rule hiding each of the given paths, as (path, ignore file, pattern); paths nothing hides are left out.</summary>
    public async Task<IReadOnlyList<(string Path, string Source, string Pattern)>> ListIgnoreRulesAsync(string repoRoot, IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0) return Array.Empty<(string, string, string)>();
        var stdin = string.Concat(paths.Select(p => p + "\0"));
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "check-ignore", "-v", "-z", "--no-index", "--stdin" }, null, ct, stdin).ConfigureAwait(false);
        if (code > 1) return Array.Empty<(string, string, string)>();
        var fields = SplitNul(outText);
        var rules = new List<(string, string, string)>();
        for (var i = 0; i + 3 < fields.Count; i += 4)
            if (!fields[i + 2].StartsWith('!')) rules.Add((fields[i + 3], fields[i], fields[i + 2]));
        return rules;
    }

    /// <summary>Untracked, unignored files; a folder that's a git repository of its own is listed once, with a trailing '/'.</summary>
    public async Task<IReadOnlyList<string>?> ListUntrackedAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-files", "--others", "--exclude-standard", "-z" }, null, ct).ConfigureAwait(false);
        return code == 0 ? SplitNul(outText) : null;
    }

    public async Task<IReadOnlyDictionary<string, HashSet<string>>?> ListHistoricalBlobsAsync(string repoRoot, IReadOnlyCollection<string> pathspecs, IReadOnlySet<string> wanted, CancellationToken ct = default)
    {
        var blobs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (pathspecs.Count == 0 || wanted.Count == 0)
        {
            return blobs;
        }
        var args = new List<string> { "log", "--branches", "--tags", "--remotes", "--glob=refs/basispm/upstream/*", "HEAD", "--format=", "--raw", "--no-renames", "--no-abbrev", "-z", "--" };
        args.AddRange(pathspecs.Select(Literal));
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct, null, NoOptionalLocks).ConfigureAwait(false);
        if (code != 0) return null;
        var fields = outText.Split('\0');
        for (var i = 0; i + 1 < fields.Length; i++)
        {
            var record = fields[i].TrimStart('\r', '\n');
            if (!record.StartsWith(':'))
            {
                continue;
            }
            var path = fields[++i];
            if (!wanted.Contains(path))
            {
                continue;
            }
            var parts = record[1..].Split(' ');
            if (parts.Length < 4)
            {
                continue;
            }
            foreach (var sha in new[] { parts[2], parts[3] })
            {
                if (IsObjectName(sha) && sha.Any(c => c != '0'))
                {
                    if (!blobs.TryGetValue(path, out var set))
                    {
                        blobs[path] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }
                    set.Add(sha);
                }
            }
        }
        return blobs;
    }

    public async Task<IReadOnlyList<string>?> HashFilesAsync(string repoRoot, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0)
        {
            return Array.Empty<string>();
        }
        if (paths.Any(p => p.Contains('\n') || p.Contains('\r')))
        {
            return null;
        }
        var stdin = string.Concat(paths.Select(p => p + "\n"));
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "hash-object", "--stdin-paths" }, null, ct, stdin).ConfigureAwait(false);
        if (code != 0) return null;
        var hashes = outText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
        return hashes.Count == paths.Count ? hashes : null;
    }

    public async Task<IReadOnlyList<GitWorkingEntry>> GetWorkingEntriesAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "status", "--porcelain=v1", "-z", "--untracked-files=all" }, null, ct, null, NoOptionalLocks).ConfigureAwait(false);
        return code == 0 ? ParseWorkingEntries(outText) : new List<GitWorkingEntry>();
    }

    public async Task<IReadOnlyList<GitWorkingEntry>?> GetWorkingEntriesAsync(string repoRoot, string folder, bool includeIgnored, CancellationToken ct = default)
    {
        if (!IsTreePath(folder)) return null;
        var args = new List<string> { "status", "--porcelain=v1", "-z", "--untracked-files=all" };
        if (includeIgnored) args.Add("--ignored");
        args.Add("--");
        args.Add(Literal(folder));
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct, null, NoOptionalLocks).ConfigureAwait(false);
        return code == 0 ? ParseWorkingEntries(outText) : null;
    }

    private static List<GitWorkingEntry> ParseWorkingEntries(string outText)
    {
        var entries = new List<GitWorkingEntry>();
        var fields = SplitNul(outText);
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (field.Length < 4) continue;
            var xy = field[..2];
            string? original = null;
            if ((xy[0] is 'R' or 'C') && i + 1 < fields.Count) original = fields[++i];
            entries.Add(new GitWorkingEntry(xy, field[3..], original));
        }
        return entries;
    }

    public Task<IReadOnlyList<string>?> PredictConflictsAsync(string repoRoot, string ours, string theirs, CancellationToken ct = default) =>
        PredictConflictsAsync(repoRoot, ours, theirs, null, ct);

    public async Task<IReadOnlyList<string>?> PredictConflictsAsync(string repoRoot, string ours, string theirs, string? mergeBase, CancellationToken ct = default)
    {
        var args = new List<string> { "merge-tree", "--write-tree", "--name-only", "--no-messages" };
        if (mergeBase is not null) args.Add("--merge-base=" + mergeBase);
        args.Add(ours);
        args.Add(theirs);
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        if (code is not (0 or 1)) return null;
        return outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Skip(1).Distinct(StringComparer.Ordinal).ToList();
    }

    public async Task<GitResult> MergeAsync(string repoRoot, string rev, string message, bool fastForwardOnly, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var args = await IdentityArgsAsync(repoRoot, ct).ConfigureAwait(false);
        args.AddRange(new[] { "merge", "--no-edit", "--no-overwrite-ignore", "--progress" });
        if (fastForwardOnly) args.Add("--ff-only");
        else { args.Add("--no-ff"); args.Add("-m"); args.Add(message); }
        args.Add(rev);
        var (code, outText, err) = await RunGitAsync(repoRoot, args, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> AbortMergeAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "merge", "--abort" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> ConcludeMergeAsync(string repoRoot, CancellationToken ct = default)
    {
        var args = await IdentityArgsAsync(repoRoot, ct).ConfigureAwait(false);
        args.AddRange(new[] { "commit", "--no-edit" });
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<IReadOnlyList<GitConflict>> GetConflictsAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-files", "-u", "-z" }, null, ct).ConfigureAwait(false);
        var stages = new Dictionary<string, (bool Base, bool Ours, bool Theirs)>(StringComparer.Ordinal);
        if (code != 0) return Array.Empty<GitConflict>();
        foreach (var record in SplitNul(outText))
        {
            var tab = record.IndexOf('\t');
            if (tab < 0) continue;
            var meta = record[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (meta.Length < 3) continue;
            var path = record[(tab + 1)..];
            stages.TryGetValue(path, out var s);
            stages[path] = meta[2] switch
            {
                "1" => s with { Base = true },
                "2" => s with { Ours = true },
                "3" => s with { Theirs = true },
                _ => s,
            };
        }
        return stages.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new GitConflict(kv.Key, kv.Value.Base, kv.Value.Ours, kv.Value.Theirs)).ToList();
    }

    public async Task<GitResult> TakeConflictSideAsync(string repoRoot, string path, bool ours, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "checkout", ours ? "--ours" : "--theirs", "--", Literal(path) }, null, ct).ConfigureAwait(false);
        if (code != 0) return new GitResult(false, code, Combine(outText, err));
        return await StagePathsAsync(repoRoot, new[] { path }, ct).ConfigureAwait(false);
    }

    public Task<GitResult> StagePathsAsync(string repoRoot, IReadOnlyCollection<string> paths, CancellationToken ct = default) =>
        RunWithPathsAsync(repoRoot, new[] { "add", "-A" }, paths, ct);

    public Task<GitResult> RemovePathsAsync(string repoRoot, IReadOnlyCollection<string> paths, CancellationToken ct = default) =>
        RunWithPathsAsync(repoRoot, new[] { "rm", "-q", "-f", "--ignore-unmatch" }, paths, ct);

    public Task<GitResult> UnstagePathsAsync(string repoRoot, IReadOnlyCollection<string> paths, CancellationToken ct = default) =>
        RunWithPathsAsync(repoRoot, new[] { "reset", "-q" }, paths, ct);

    public Task<GitResult> RestorePathsFromHeadAsync(string repoRoot, IReadOnlyCollection<string> paths, CancellationToken ct = default) =>
        RunWithPathsAsync(repoRoot, new[] { "checkout", "HEAD" }, paths, ct);

    /// <summary>
    /// Stashes the working-tree state of the given paths and takes those edits out of the checkout: tracked paths go back to
    /// HEAD in the index and the working tree, untracked files are deleted. Built from plumbing that reads paths on stdin,
    /// because <c>git stash push -- paths</c> hands every path to the git processes it starts as arguments, which fails with
    /// "Filename too long" on Windows once a few hundred paths are involved. A failed attempt leaves no stash behind.
    /// </summary>
    public async Task<(GitResult Result, string? StashSha)> SetAsidePathsAsync(string repoRoot, IReadOnlyCollection<string> tracked,
        IReadOnlyCollection<string> untracked, string message, CancellationToken ct = default)
    {
        var head = await ResolveCommitAsync(repoRoot, "HEAD", ct).ConfigureAwait(false);
        var headTree = head is null ? null : await ResolveTreeAsync(repoRoot, head, "", ct).ConfigureAwait(false);
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        if (head is null || headTree is null || gitDir is null) return (new GitResult(false, -1, "There's no commit to set edits aside from."), null);
        if (tracked.Concat(untracked).Any(p => p.Length == 0 || !GitUrlPolicy.IsSafeSubPath(p))) return (new GitResult(false, -1, "A path to set aside points outside the project."), null);

        var index = Path.Combine(gitDir, $"basispm-setaside-{Guid.NewGuid():N}.index");
        var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        string tree;
        try
        {
            var (readCode, readOut, readErr) = await RunGitAsync(repoRoot, new[] { "read-tree", head }, null, ct, null, environment).ConfigureAwait(false);
            if (readCode != 0) return (new GitResult(false, readCode, Combine(readOut, readErr)), null);
            var stdin = string.Concat(tracked.Concat(untracked).Select(p => p + "\0"));
            var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "update-index", "--add", "--remove", "-z", "--stdin" }, null, ct, stdin, environment).ConfigureAwait(false);
            if (code != 0) return (new GitResult(false, code, Combine(outText, err)), null);
            var (treeCode, treeOut, treeErr) = await RunGitAsync(repoRoot, new[] { "write-tree" }, null, ct, null, environment).ConfigureAwait(false);
            tree = treeOut.Trim();
            if (treeCode != 0 || !IsObjectName(tree)) return (new GitResult(false, treeCode, Combine(treeOut, treeErr)), null);
        }
        finally { DeleteIndexFile(index); }

        // Shaped like an entry git stash makes (the working tree on top of HEAD, plus an index commit), so stash apply and
        // drop, and the user's own git tools, all treat it as one.
        var branch = await GetCurrentBranchAsync(repoRoot, ct).ConfigureAwait(false) ?? "(no branch)";
        var title = $"On {branch}: {message}";
        var indexCommit = await CommitTreeAsync(repoRoot, headTree, new[] { head }, $"index on {branch}: {head[..9]}", ct, unsigned: true).ConfigureAwait(false);
        var stash = indexCommit is null ? null : await CommitTreeAsync(repoRoot, tree, new[] { head, indexCommit }, title, ct, unsigned: true).ConfigureAwait(false);
        if (stash is null) return (new GitResult(false, -1, "Couldn't record the edits in a stash."), null);
        var (storeCode, storeOut, storeErr) = await RunGitAsync(repoRoot, new[] { "stash", "store", "-q", "-m", title, stash }, null, ct).ConfigureAwait(false);
        if (storeCode != 0) return (new GitResult(false, storeCode, Combine(storeOut, storeErr)), null);

        var removed = await RunWithPathsAsync(repoRoot, new[] { "restore", "--source=HEAD", "--staged", "--worktree" }, tracked, ct).ConfigureAwait(false);
        var stuck = removed.Ok ? untracked.Where(p => !TryDeleteWorkingFile(repoRoot, p)).ToList() : new List<string>();
        if (removed.Ok && stuck.Count == 0) return (removed, stash);

        // Bring back whatever already left the checkout, then drop the stash; it stays only if putting back fails too.
        var putBack = await RunWithPathsAsync(repoRoot, new[] { "restore", $"--source={stash}", "--worktree" }, tracked.Concat(untracked).ToList(), ct).ConfigureAwait(false);
        if (putBack.Ok) await DropStashAsync(repoRoot, stash, ct).ConfigureAwait(false);
        return (removed.Ok ? new GitResult(false, -1, $"Couldn't remove {string.Join(", ", stuck.Take(3))} to set it aside.") : removed, null);
    }

    public async Task<GitResult> UnstageAllAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "reset", "-q" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    /// <summary>Index entries that differ from HEAD (a staged deletion has mode 000000), for <see cref="RestageAsync"/> to put back.</summary>
    public async Task<IReadOnlyList<(string Mode, string Sha, string Path)>?> ListStagedEntriesAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "diff-index", "--cached", "--no-renames", "-z", "HEAD" }, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        var entries = new List<(string, string, string)>();
        var fields = SplitNul(outText);
        for (var i = 0; i + 1 < fields.Count; i += 2)
        {
            var meta = fields[i].Split(' ');
            if (meta.Length != 5 || !meta[0].StartsWith(':')) return null;
            entries.Add((meta[1], meta[3], fields[i + 1]));
        }
        return entries;
    }

    public async Task<GitResult> RestageAsync(string repoRoot, IReadOnlyCollection<(string Mode, string Sha, string Path)> entries, CancellationToken ct = default)
    {
        if (entries.Count == 0) return new GitResult(true, 0, "");
        if (entries.Any(e => !IsObjectName(e.Sha) || !(IsFileMode(e.Mode) || e.Mode is "000000" or "160000") || !IsTreePath(e.Path)))
            return new GitResult(false, -1, "A staged edit to put back isn't valid.");
        var stdin = string.Concat(entries.Select(e => $"{e.Mode} {e.Sha}\t{e.Path}\0"));
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "update-index", "-z", "--index-info" }, null, ct, stdin).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    private static bool TryDeleteWorkingFile(string repoRoot, string path)
    {
        try
        {
            var full = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
            {
                File.SetAttributes(full, FileAttributes.Normal);
                File.Delete(full);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Deleting {path} to set it aside", ex);
            return false;
        }
    }

    public async Task<GitResult> ApplyStashAsync(string repoRoot, string stashSha, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "stash", "apply", stashSha }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> DropStashAsync(string repoRoot, string stashSha, CancellationToken ct = default)
    {
        var stashes = await ListStashesAsync(repoRoot, ct).ConfigureAwait(false);
        var index = stashes.Select(s => s.Sha).ToList().IndexOf(stashSha);
        if (index < 0) return new GitResult(true, 0, "");
        var (dropCode, dropOut, dropErr) = await RunGitAsync(repoRoot, new[] { "stash", "drop", "-q", $"stash@{{{index}}}" }, null, ct).ConfigureAwait(false);
        return new GitResult(dropCode == 0, dropCode, Combine(dropOut, dropErr));
    }

    public async Task<GitResult> UpdateRefAsync(string repoRoot, string refName, string newSha, string? expectedOldSha, string message, CancellationToken ct = default)
    {
        var args = new List<string> { "update-ref", "-m", message, refName, newSha };
        if (expectedOldSha is not null) args.Add(expectedOldSha);
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> DeleteRefAsync(string repoRoot, string refName, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "update-ref", "-d", refName }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<string?> CommitTreeAsync(string repoRoot, string tree, IReadOnlyList<string> parents, string message, CancellationToken ct = default, bool unsigned = false)
    {
        var args = await IdentityArgsAsync(repoRoot, ct).ConfigureAwait(false);
        args.Add("commit-tree");
        if (unsigned) args.Add("--no-gpg-sign");
        args.Add(tree);
        foreach (var parent in parents) { args.Add("-p"); args.Add(parent); }
        args.Add("-m");
        args.Add(message);
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        var sha = outText.Trim();
        return code == 0 && sha.Length > 0 ? sha : null;
    }

    public async Task<GitResult> ResetKeepAsync(string repoRoot, string commit, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "reset", "-q", "--keep", commit }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> CommitAllAsync(string repoRoot, string message, CancellationToken ct = default)
    {
        var add = await AddAllAsync(repoRoot, ct).ConfigureAwait(false);
        if (!add.Ok) return add;
        var args = await IdentityArgsAsync(repoRoot, ct).ConfigureAwait(false);
        args.AddRange(new[] { "commit", "-q", "-m", message });
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<string?> GetTopLevelAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || FindGit() is null) return null;
        var (code, outText, _) = await RunGitAsync(path, new[] { "rev-parse", "--show-toplevel" }, null, ct).ConfigureAwait(false);
        var top = outText.Trim();
        return code == 0 && top.Length > 0 ? Path.GetFullPath(top) : null;
    }

    public async Task<bool> IsTrackedInHeadAsync(string repoRoot, string relativePath, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-tree", "--name-only", "HEAD", "--", relativePath }, null, ct).ConfigureAwait(false);
        return code == 0 && outText.Trim().Length > 0;
    }

    public async Task<string?> GetGitDirAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--absolute-git-dir" }, null, ct).ConfigureAwait(false);
        var dir = outText.Trim();
        return code == 0 && dir.Length > 0 ? Path.GetFullPath(dir) : null;
    }

    public async Task<string?> GetOperationInProgressAsync(string repoRoot, CancellationToken ct = default)
    {
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        if (gitDir is null) return null;
        foreach (var (marker, operation) in OperationMarkers)
        {
            var path = Path.Combine(gitDir, marker);
            if (File.Exists(path) || Directory.Exists(path)) return operation;
        }
        return null;
    }

    public async Task<bool> IsMergeInProgressAsync(string repoRoot, CancellationToken ct = default)
    {
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        return gitDir is not null && File.Exists(Path.Combine(gitDir, "MERGE_HEAD"));
    }

    public async Task<bool> IsShallowAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--is-shallow-repository" }, null, ct).ConfigureAwait(false);
        return code == 0 && outText.Trim() == "true";
    }

    public async Task<string?> GetConfigValueAsync(string repoRoot, string key, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "config", "--get", key }, null, ct).ConfigureAwait(false);
        var value = outText.Trim();
        return code == 0 && value.Length > 0 ? value : null;
    }

    public async Task<IReadOnlyList<string>> ListRemoteUrlsAsync(string repoRoot, CancellationToken ct = default) =>
        (await ListRemotesAsync(repoRoot, ct).ConfigureAwait(false)).Select(remote => remote.Url).ToList();

    public async Task<IReadOnlyList<(string Name, string Url)>> ListRemotesAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "config", "--get-regexp", @"^remote\..*\.url$" }, null, ct).ConfigureAwait(false);
        if (code != 0) return Array.Empty<(string, string)>();
        return outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2))
            .Where(parts => parts.Length == 2 && parts[0].Length > "remote..url".Length)
            .Select(parts => (parts[0]["remote.".Length..^".url".Length], parts[1].Trim()))
            .ToList();
    }

    public async Task<bool> IsIgnoredAsync(string repoRoot, string relativePath, CancellationToken ct = default)
    {
        var (code, _, _) = await RunGitAsync(repoRoot, new[] { "check-ignore", "-q", "--no-index", "--", relativePath }, null, ct).ConfigureAwait(false);
        return code == 0;
    }

    public async Task<GitResult> UnsetConfigAsync(string repoRoot, string key, CancellationToken ct = default)
    {
        var (code, _, err) = await RunGitAsync(repoRoot, new[] { "config", "--unset", key }, null, ct).ConfigureAwait(false);
        return new GitResult(code is 0 or 5, code, err.Trim());
    }

    public async Task<GitResult> FetchBranchesAsync(string repoRoot, string url, IReadOnlyCollection<string> branches, string refPrefix, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (!IsFetchableUrl(url)) return new GitResult(false, -1, "Refused to fetch: the URL uses an unsupported or unsafe git transport.");
        if (branches.Count == 0 || !refPrefix.StartsWith("refs/", StringComparison.Ordinal) || branches.Any(b => string.IsNullOrWhiteSpace(b) || !GitUrlPolicy.IsSafeRef(b)))
            return new GitResult(false, -1, "Refused to fetch: a branch name is not valid.");
        var args = new List<string> { "fetch", "--no-tags", "--progress", "--", url };
        args.AddRange(branches.Select(b => $"+refs/heads/{b.Trim()}:{refPrefix}{b.Trim()}"));
        var (code, outText, err) = await RunGitAsync(repoRoot, args, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<IReadOnlyList<(string Name, string Sha)>> ListRefTargetsAsync(string repoRoot, IEnumerable<string> patterns, CancellationToken ct = default)
    {
        var args = new List<string> { "for-each-ref", "--format=%(refname)%09%(objectname)" };
        args.AddRange(patterns);
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        if (code != 0) return Array.Empty<(string, string)>();
        return outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t', 2))
            .Where(parts => parts.Length == 2)
            .Select(parts => (parts[0], parts[1]))
            .ToList();
    }

    public async Task<IReadOnlyList<string>> IndependentCommitsAsync(string repoRoot, IReadOnlyCollection<string> commits, CancellationToken ct = default)
    {
        if (commits.Count <= 1) return commits.ToList();
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "merge-base", "--independent" }.Concat(commits), null, ct).ConfigureAwait(false);
        return code == 0 ? outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
    }

    public async Task<(string Sha, string Message)?> FindLatestCommitMessageAsync(string repoRoot, string rev, string pattern, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "log", "-1", "--no-color", "--format=%H%x1f%B", "--grep=" + pattern, rev, "--" }, null, ct).ConfigureAwait(false);
        var parts = outText.Split('\x1f', 2);
        return code == 0 && parts.Length == 2 && IsObjectName(parts[0].Trim()) ? (parts[0].Trim(), parts[1]) : null;
    }

    public async Task<GitResult> CherryPickNoCommitAsync(string repoRoot, string commit, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (!IsObjectName(commit)) return new GitResult(false, -1, "Refused to apply: not a commit id.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "cherry-pick", "--no-commit", commit }, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<string?> WriteTreeAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "write-tree" }, null, ct).ConfigureAwait(false);
        var sha = outText.Trim();
        return code == 0 && IsObjectName(sha) ? sha : null;
    }

    public async Task<string?> ResolveTreeAsync(string repoRoot, string commit, string folder, CancellationToken ct = default)
    {
        if (!IsObjectName(commit) || folder.StartsWith('-') || folder.Any(char.IsControl)) return null;
        var args = folder.Length == 0 ? new[] { "rev-parse", "--verify", "--quiet", commit + "^{tree}" } : new[] { "ls-tree", "-d", "-z", commit, "--", folder };
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        if (folder.Length == 0) return IsObjectName(outText.Trim()) ? outText.Trim() : null;
        foreach (var entry in SplitNul(outText))
        {
            var tab = entry.IndexOf('\t');
            var meta = tab < 0 ? Array.Empty<string>() : entry[..tab].Split(' ');
            if (meta.Length == 3 && meta[1] == "tree" && entry[(tab + 1)..] == folder) return meta[2];
        }
        return null;
    }

    public async Task<string?> MakeTreeAsync(string repoRoot, IReadOnlyList<(string Mode, string Type, string Sha, string Name)> entries, CancellationToken ct = default)
    {
        if (entries.Any(e => !IsObjectName(e.Sha) || e.Name.Length == 0 || e.Name.Contains('/') || e.Name.Any(char.IsControl))) return null;
        var stdin = string.Concat(entries.Select(e => $"{e.Mode} {e.Type} {e.Sha}\t{e.Name}\0"));
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "mktree", "-z" }, null, ct, stdin).ConfigureAwait(false);
        var sha = outText.Trim();
        return code == 0 && IsObjectName(sha) ? sha : null;
    }

    public async Task<GitResult> ResetMergeAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "reset", "-q", "--merge" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> ResetIndexToHeadAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "read-tree", "--reset", "-u", "HEAD" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task SetMergeMessageAsync(string repoRoot, string message, CancellationToken ct = default)
    {
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        if (gitDir is null) return;
        try { await File.WriteAllTextAsync(Path.Combine(gitDir, "MERGE_MSG"), message.TrimEnd() + "\n", new UTF8Encoding(false), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Writing the merge message in {repoRoot}", ex); }
    }

    public async Task ClearMergeMessageAsync(string repoRoot, CancellationToken ct = default)
    {
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        if (gitDir is not null)
        {
            try { File.Delete(Path.Combine(gitDir, "MERGE_MSG")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Removing the merge message in {repoRoot}", ex); }
        }
        await RunGitAsync(repoRoot, new[] { "update-ref", "-d", "AUTO_MERGE" }, null, ct).ConfigureAwait(false);
    }

    public async Task<GitResult> SwitchBranchAsync(string repoRoot, string branch, string? trackRef = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(branch) || !GitUrlPolicy.IsSafeRef(branch) || !GitUrlPolicy.IsSafeRef(trackRef))
            return new GitResult(false, -1, $"Refused to switch to '{branch}': the name is not valid.");
        var args = new List<string> { "checkout", "-q", "--no-overwrite-ignore" };
        if (string.IsNullOrWhiteSpace(trackRef)) args.Add(branch.Trim());
        else args.AddRange(new[] { "-b", branch.Trim(), "--track", trackRef.Trim() });
        args.Add("--");
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<(string? Tree, string Error)> SnapshotWorkingTreeAsync(string repoRoot, string? folder = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(folder) && !IsTreePath(folder)) return (null, $"'{folder}' isn't a folder of this repository.");
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        if (gitDir is null) return (null, $"{repoRoot} isn't a git repository.");
        var index = Path.Combine(gitDir, $"basispm-snapshot-{Guid.NewGuid():N}.index");
        var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            var current = Path.Combine(gitDir, "index");
            if (File.Exists(current)) File.Copy(current, index);
            else if (await ResolveCommitAsync(repoRoot, "HEAD", ct).ConfigureAwait(false) is not null)
            {
                var (readCode, readOut, readErr) = await RunGitAsync(repoRoot, new[] { "read-tree", "HEAD" }, null, ct, null, environment).ConfigureAwait(false);
                if (readCode != 0) return (null, Combine(readOut, readErr));
            }
            var args = new List<string> { "add", "-A" };
            if (!string.IsNullOrEmpty(folder)) args.AddRange(new[] { "--", Literal(folder) });
            var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct, null, environment).ConfigureAwait(false);
            if (code != 0) return (null, Combine(outText, err));
            var (treeCode, tree, treeErr) = await RunGitAsync(repoRoot, new[] { "write-tree" }, null, ct, null, environment).ConfigureAwait(false);
            var sha = tree.Trim();
            return treeCode == 0 && IsObjectName(sha) ? (sha, "") : (null, treeErr.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading the working tree of {repoRoot}", ex);
            return (null, ex.Message);
        }
        finally { DeleteIndexFile(index); }
    }

    public async Task<GitResult> ExportTreeAsync(string repoRoot, string commit, string? subPath, string destination, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commit) || !GitUrlPolicy.IsSafeRef(commit)) return new GitResult(false, -1, "Refused to export: the commit is not valid.");
        if (!GitUrlPolicy.IsSafeSubPath(subPath)) return new GitResult(false, -1, "Refused to export: the folder escapes the repository.");
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        if (gitDir is null) return new GitResult(false, -1, $"{repoRoot} isn't a git repository.");
        var index = Path.Combine(gitDir, $"basispm-export-{Guid.NewGuid():N}.index");
        var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index, ["GIT_LFS_SKIP_SMUDGE"] = "1" };
        try
        {
            Directory.CreateDirectory(destination);
            var treeish = string.IsNullOrEmpty(subPath) ? commit.Trim() + "^{tree}" : $"{commit.Trim()}:{subPath.Replace('\\', '/').Trim('/')}";
            var (readCode, readOut, readErr) = await RunGitAsync(repoRoot, new[] { "read-tree", treeish }, null, ct, null, environment).ConfigureAwait(false);
            if (readCode != 0) return new GitResult(false, readCode, Combine(readOut, readErr));
            var prefix = Path.GetFullPath(destination).Replace('\\', '/').TrimEnd('/') + "/";
            var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "checkout-index", "-a", "-f", "--prefix=" + prefix }, null, ct, null, environment).ConfigureAwait(false);
            return new GitResult(code == 0, code, Combine(outText, err));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Exporting {commit} of {repoRoot}", ex);
            return new GitResult(false, -1, ex.Message);
        }
        finally { DeleteIndexFile(index); }
    }

    internal async Task ExportFilesAsync(string repository, string commit, string destination,
        IReadOnlyCollection<string> selectedFiles, CancellationToken ct)
    {
        var tree = await ListTreeBlobsAsync(repository, commit, ct).ConfigureAwait(false);
        if (tree is null) throw new IOException($"Cannot inspect the Basis game template at {commit}.");
        var files = selectedFiles.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var name in files)
            if (!tree.TryGetValue(name, out var blob) || !IsTreePath(name) || blob.Split(' ')[0] is not ("100644" or "100755"))
                throw new IOException($"Expected a regular file in the Basis game template at {name}.");

        Directory.CreateDirectory(destination);
        var index = Path.Combine(Path.GetFullPath(repository), $"basispm-game-{Guid.NewGuid():N}.index");
        var environment = new Dictionary<string, string>
        {
            ["GIT_DIR"] = Path.GetFullPath(repository),
            ["GIT_WORK_TREE"] = Path.GetFullPath(destination),
            ["GIT_INDEX_FILE"] = index,
            ["GIT_LFS_SKIP_SMUDGE"] = "0",
        };
        try
        {
            var read = await RunGitAsync(destination, ["read-tree", commit], null, ct, null, environment).ConfigureAwait(false);
            if (read.Code != 0) throw new IOException(Combine(read.Stdout, read.Stderr));
            var export = await RunGitAsync(destination, ["checkout-index", "-z", "--stdin"], null, ct,
                string.Join('\0', files) + "\0", environment).ConfigureAwait(false);
            if (export.Code != 0) throw new IOException(Combine(export.Stdout, export.Stderr));
            foreach (var name in files)
            {
                var file = new FileInfo(Path.Combine(destination, name));
                if (file.Length <= 1024 && File.ReadAllText(file.FullName).StartsWith("version https://git-lfs.github.com/spec/v1", StringComparison.Ordinal))
                    throw new IOException($"Cannot download {name}. Check Git LFS installation and access to the Basis LFS objects.");
            }
        }
        finally { DeleteIndexFile(index); }
    }

    public async Task<IReadOnlyList<GitTreeChange>?> DiffTreesAsync(string repoRoot, string from, string to, CancellationToken ct = default)
    {
        if (!IsObjectName(from) || !IsObjectName(to)) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "diff-tree", "-r", "-z", "--raw", "--no-renames", from, to }, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        var changes = new List<GitTreeChange>();
        var fields = SplitNul(outText);
        for (var i = 0; i + 1 < fields.Count; i += 2)
        {
            var meta = fields[i].Split(' ');
            if (meta.Length != 5 || !meta[0].StartsWith(':') || meta[4].Length == 0) return null;
            changes.Add(new GitTreeChange(meta[0][1..], meta[1], meta[2], meta[3], meta[4][0], fields[i + 1]));
        }
        return changes;
    }

    public async Task<string?> BuildTreeAsync(string repoRoot, string baseCommit, IReadOnlyCollection<(string Mode, string Sha, string Path)> files, IReadOnlyCollection<string> deletions, CancellationToken ct = default)
    {
        if (!IsObjectName(baseCommit) || files.Any(f => !IsObjectName(f.Sha) || !IsFileMode(f.Mode) || !IsTreePath(f.Path)) || deletions.Any(p => !IsTreePath(p))) return null;
        var gitDir = await GetGitDirAsync(repoRoot, ct).ConfigureAwait(false);
        if (gitDir is null) return null;
        var index = Path.Combine(gitDir, $"basispm-tree-{Guid.NewGuid():N}.index");
        var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            var (readCode, _, _) = await RunGitAsync(repoRoot, new[] { "read-tree", baseCommit }, null, ct, null, environment).ConfigureAwait(false);
            if (readCode != 0) return null;
            var zero = new string('0', baseCommit.Length);
            var stdin = string.Concat(deletions.Select(path => $"0 {zero}\t{path}\0").Concat(files.Select(f => $"{f.Mode} {f.Sha}\t{f.Path}\0")));
            var (code, _, _) = await RunGitAsync(repoRoot, new[] { "update-index", "-z", "--index-info" }, null, ct, stdin, environment).ConfigureAwait(false);
            if (code != 0) return null;
            var (treeCode, tree, _) = await RunGitAsync(repoRoot, new[] { "write-tree" }, null, ct, null, environment).ConfigureAwait(false);
            var sha = tree.Trim();
            return treeCode == 0 && IsObjectName(sha) ? sha : null;
        }
        finally { DeleteIndexFile(index); }
    }

    public async Task<string?> CommitTreeAsAsync(string repoRoot, string tree, string parent, string message, string name, string email, CancellationToken ct = default)
    {
        if (!IsObjectName(tree) || !IsObjectName(parent) || string.IsNullOrWhiteSpace(message)
            || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email) || (name + email).Any(char.IsControl)) return null;
        var environment = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = name.Trim(),
            ["GIT_AUTHOR_EMAIL"] = email.Trim(),
            ["GIT_COMMITTER_NAME"] = name.Trim(),
            ["GIT_COMMITTER_EMAIL"] = email.Trim(),
        };
        var args = new[] { "commit-tree", "--no-gpg-sign", tree, "-p", parent, "-F", "-" };
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct, message.Trim() + "\n", environment).ConfigureAwait(false);
        var sha = outText.Trim();
        return code == 0 && IsObjectName(sha) ? sha : null;
    }

    public async Task<bool> IsValidBranchNameAsync(string repoRoot, string branch, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(branch) || !GitUrlPolicy.IsSafeRef(branch)) return false;
        var (code, _, _) = await RunGitAsync(repoRoot, new[] { "check-ref-format", "--branch", branch.Trim() }, null, ct).ConfigureAwait(false);
        return code == 0;
    }

    public async Task<IReadOnlyDictionary<string, string>?> ListRemoteRefsAsync(string repoRoot, string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || url.TrimStart().StartsWith('-')) return null;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "ls-remote", "--heads", "--", url.Trim() }, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('\t');
            if (parts.Length == 2 && IsObjectName(parts[0])) refs[parts[1]] = parts[0];
        }
        return refs;
    }

    public async Task<GitPushEstimate?> EstimatePushAsync(string repoRoot, string commit, IEnumerable<string> remoteCommits, CancellationToken ct = default)
    {
        if (!IsObjectName(commit)) return null;
        var stdin = commit + "\n" + string.Concat(remoteCommits.Where(IsObjectName).Distinct(StringComparer.OrdinalIgnoreCase).Select(sha => "^" + sha + "\n"));
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-list", "--count", "--ignore-missing", "--stdin" }, null, ct, stdin).ConfigureAwait(false);
        if (code != 0 || !int.TryParse(outText.Trim(), out var commits)) return null;
        long? bytes = null;
        if (await GetVersionAsync(ct).ConfigureAwait(false) is { } version && version >= DiskUsageGitVersion)
        {
            var (sizeCode, sizeText, _) = await RunGitAsync(repoRoot, new[] { "rev-list", "--objects", "--disk-usage", "--ignore-missing", "--stdin" }, null, ct, stdin).ConfigureAwait(false);
            if (sizeCode == 0 && long.TryParse(sizeText.Trim(), out var size)) bytes = size;
        }
        return new GitPushEstimate(commits, bytes);
    }

    public async Task<GitResult> PushCommitAsync(string repoRoot, string url, string commit, string branch, string? expectedRemoteSha, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        if (!IsObjectName(commit) || string.IsNullOrWhiteSpace(branch) || !GitUrlPolicy.IsSafeRef(branch) || string.IsNullOrWhiteSpace(url) || url.TrimStart().StartsWith('-')
            || (expectedRemoteSha is not null && !IsObjectName(expectedRemoteSha)))
            return new GitResult(false, -1, "Refused to push: the branch or commit is not valid.");
        var target = "refs/heads/" + branch.Trim();
        var args = new List<string> { "push", "--progress" };
        if (expectedRemoteSha is not null) args.Add($"--force-with-lease={target}:{expectedRemoteSha}");
        args.Add(url.Trim());
        args.Add($"{commit}:{target}");
        var (code, outText, err) = await RunGitAsync(repoRoot, args, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<string?> DiffPathAsync(string repoRoot, string fromTree, string toTree, string path, CancellationToken ct = default)
    {
        if (!IsObjectName(fromTree) || !IsObjectName(toTree) || !IsTreePath(path)) return null;
        var args = new[] { "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames", "-U3", fromTree, toTree, "--", Literal(path) };
        var (code, outText, _) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return code == 0 ? outText : null;
    }

    public async Task<bool> HasUnpublishedWorkAsync(string repoRoot, CancellationToken ct = default)
    {
        var (stash, _, _) = await RunGitAsync(repoRoot, new[] { "rev-parse", "--verify", "--quiet", "refs/stash" }, null, ct).ConfigureAwait(false);
        if (stash == 0) return true;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-list", "--count", "HEAD", "--branches", "--not", "--remotes", "--tags" }, null, ct).ConfigureAwait(false);
        return code != 0 || !int.TryParse(outText.Trim(), out var count) || count > 0;
    }

    public async Task<GitResult> FetchWithTagsAsync(string repoRoot, string remoteOrUrl, IReadOnlyCollection<string>? refspecs = null, Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var source = remoteOrUrl.Trim();
        if (source.Length == 0 || source.StartsWith('-') || (source.Contains(':') && !IsFetchableUrl(source)))
            return new GitResult(false, -1, "Refused to fetch: the URL uses an unsupported or unsafe git transport.");
        var args = new List<string> { "fetch", "--tags", "--force", "--progress", "--", source };
        foreach (var spec in refspecs ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(spec) || spec.StartsWith('-') || spec.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                return new GitResult(false, -1, $"Refused to fetch '{spec}': the ref is not valid.");
            args.Add(spec.Trim());
        }
        var (code, outText, err) = await RunGitAsync(repoRoot, args, onProgress, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<int> CountLocalCommitsAsync(string repoRoot, string rev, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rev) || !GitUrlPolicy.IsSafeRef(rev)) return -1;
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "rev-list", "--count", rev.Trim(), "--not", "--remotes", "--tags" }, null, ct).ConfigureAwait(false);
        return code == 0 && int.TryParse(outText.Trim(), out var count) ? count : -1;
    }

    public async Task<(GitResult Result, string? StashSha)> StashEverythingAsync(string repoRoot, string message, CancellationToken ct = default)
    {
        var before = await ResolveCommitAsync(repoRoot, "refs/stash", ct).ConfigureAwait(false);
        var args = await IdentityArgsAsync(repoRoot, ct).ConfigureAwait(false);
        args.AddRange(new[] { "stash", "push", "--include-untracked", "-m", message });
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        if (code != 0) return (new GitResult(false, code, Combine(outText, err)), null);
        var after = await ResolveCommitAsync(repoRoot, "refs/stash", ct).ConfigureAwait(false);
        return (new GitResult(true, 0, Combine(outText, err)), after is not null && !string.Equals(after, before, StringComparison.OrdinalIgnoreCase) ? after : null);
    }

    public async Task<GitResult> ForceCheckoutAsync(string repoRoot, string target, bool detach, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(target) || !GitUrlPolicy.IsSafeRef(target))
            return new GitResult(false, -1, $"Refused to check out '{target}': the ref is not valid.");
        var args = new List<string> { "-c", "advice.detachedHead=false", "checkout", "-f" };
        if (detach) args.Add("--detach");
        args.Add(target.Trim());
        args.Add("--");
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> ResetHardAsync(string repoRoot, string commit, CancellationToken ct = default)
    {
        if (!IsObjectName(commit)) return new GitResult(false, -1, $"Refused to reset to '{commit}': it isn't a commit id.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "reset", "-q", "--hard", commit }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> CleanUntrackedAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "clean", "-f", "-d", "-q" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<string?> GetRemoteDefaultBranchAsync(string url, CancellationToken ct = default)
    {
        var git = FindGit();
        if (git is null || string.IsNullOrWhiteSpace(url) || !IsFetchableUrl(url.Trim())) return null;
        var (code, outText, _) = await RunAsync(git, new[] { "ls-remote", "--symref", url.Trim(), "HEAD" }, null, null, ct).ConfigureAwait(false);
        if (code != 0) return null;
        foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.StartsWith("ref: refs/heads/", StringComparison.Ordinal) && line.EndsWith("HEAD", StringComparison.Ordinal))
                return line["ref: refs/heads/".Length..line.LastIndexOf('\t')].Trim();
        return null;
    }

    public async Task<bool> IsRemoteBranchAsync(string url, string branch, CancellationToken ct = default)
    {
        var git = FindGit();
        if (git is null || !IsFetchableUrl(url) || !GitUrlPolicy.IsSafeRef(branch)) return false;
        var (code, output, _) = await RunAsync(git, new[] { "ls-remote", "--heads", url.Trim(), "refs/heads/" + branch }, null, null, ct).ConfigureAwait(false);
        return code == 0 && output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length > 0;
    }

    /// <summary>Lists repository paths at a remote ref or commit without fetching its blob contents or history.</summary>
    public async Task<IReadOnlyList<string>?> ListRemoteTreeNamesAsync(string url, string revision, CancellationToken ct = default)
    {
        var git = FindGit();
        if (git is null || !IsFetchableUrl(url) || !GitUrlPolicy.IsSafeRef(revision)) return null;
        var probe = Path.Combine(Path.GetTempPath(), "basispm-tree-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var init = await RunAsync(git, new[] { "init", "--bare", probe }, null, null, ct).ConfigureAwait(false);
            if (init.Code != 0) return null;
            var fetch = await RunAsync(git, new[] { "fetch", "--no-tags", "--depth=1", "--filter=blob:none", "--", url, revision }, probe, null, ct).ConfigureAwait(false);
            if (fetch.Code != 0) return null;
            var tree = await RunAsync(git, new[] { "ls-tree", "-r", "-z", "--name-only", "FETCH_HEAD" }, probe, null, ct).ConfigureAwait(false);
            return tree.Code == 0 ? SplitNul(tree.Stdout) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Inspecting the tree at {revision} in {url}", ex);
            return null;
        }
        finally
        {
            FileRetry.DeleteDirectory(probe);
        }
    }

    public async Task<GitResult> RemoveRemoteAsync(string repoRoot, string remote, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remote) || remote.StartsWith('-')) return new GitResult(false, -1, $"Refused to remove remote '{remote}'.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "remote", "remove", remote.Trim() }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<IReadOnlyList<string>> ListAllTagsAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "tag", "--list" }, null, ct).ConfigureAwait(false);
        return code == 0 ? outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
    }

    public async Task<GitSparseCheckout> GetSparseCheckoutAsync(string repoRoot, CancellationToken ct = default)
    {
        if (!await GetConfigFlagAsync(repoRoot, "core.sparseCheckout", ct).ConfigureAwait(false)) return GitSparseCheckout.Off;
        var cone = await GetConfigFlagAsync(repoRoot, "core.sparseCheckoutCone", ct).ConfigureAwait(false);
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "sparse-checkout", "list" }, null, ct).ConfigureAwait(false);
        var patterns = code == 0 ? outText.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Trim().Length > 0).ToList() : new List<string>();
        return new GitSparseCheckout(true, cone, patterns);
    }

    public async Task<GitResult> SetSparseCheckoutAsync(string repoRoot, IReadOnlyCollection<string> patterns, CancellationToken ct = default)
    {
        if (patterns.Count == 0 || !IsSparsePatternList(patterns)) return new GitResult(false, -1, "Refused to change which folders are checked out: a pattern is not valid.");
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "sparse-checkout", "set", "--no-cone", "--stdin" }, null, ct, string.Join('\n', patterns) + "\n").ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<GitResult> DisableSparseCheckoutAsync(string repoRoot, CancellationToken ct = default)
    {
        var (code, outText, err) = await RunGitAsync(repoRoot, new[] { "sparse-checkout", "disable" }, null, ct).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    public async Task<bool> GetConfigFlagAsync(string repoRoot, string key, CancellationToken ct = default)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "config", "--type=bool", "--get", key }, null, ct).ConfigureAwait(false);
        return code == 0 && outText.Trim() == "true";
    }

    private static bool IsSparsePatternList(IReadOnlyCollection<string> patterns) => patterns.All(p => p.Trim().Length > 0 && !p.Any(char.IsControl));

    private static readonly Version DiskUsageGitVersion = new(2, 31, 0);

    private static bool IsFileMode(string mode) => mode is "100644" or "100755" or "120000";

    private static bool IsTreePath(string path) =>
        path.Length > 0 && !path.Any(char.IsControl) && path.Split('/').All(part => part.Length > 0 && part is not ("." or "..") && !part.Equals(".git", StringComparison.OrdinalIgnoreCase));

    private static void DeleteIndexFile(string index)
    {
        foreach (var file in new[] { index, index + ".lock" })
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Removing the temporary index {file}", ex); }
        }
    }

    private static bool IsObjectName(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    private static readonly (string Marker, string Operation)[] OperationMarkers =
    {
        ("MERGE_HEAD", "merge"),
        ("rebase-merge", "rebase"),
        ("rebase-apply", "rebase"),
        ("CHERRY_PICK_HEAD", "cherry-pick"),
        ("REVERT_HEAD", "revert"),
        ("BISECT_LOG", "bisect"),
    };

    private async Task<IReadOnlyList<(string Sha, string Subject)>> ListStashesAsync(string repoRoot, CancellationToken ct)
    {
        var (code, outText, _) = await RunGitAsync(repoRoot, new[] { "reflog", "show", "--format=%H%x1f%gs", "refs/stash", "--" }, null, ct).ConfigureAwait(false);
        if (code != 0) return Array.Empty<(string, string)>();
        return outText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\x1f', 2))
            .Where(parts => parts.Length == 2)
            .Select(parts => (parts[0], parts[1]))
            .ToList();
    }

    private async Task<GitResult> RunWithPathsAsync(string repoRoot, IEnumerable<string> command, IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return new GitResult(true, 0, "");
        var args = command.Concat(new[] { "--pathspec-from-file=-", "--pathspec-file-nul" });
        var stdin = string.Join('\0', paths.Select(Literal)) + "\0";
        var (code, outText, err) = await RunGitAsync(repoRoot, args, null, ct, stdin).ConfigureAwait(false);
        return new GitResult(code == 0, code, Combine(outText, err));
    }

    private async Task<List<string>> IdentityArgsAsync(string repoRoot, CancellationToken ct)
    {
        var args = new List<string>();
        if (await GetConfigValueAsync(repoRoot, "user.name", ct).ConfigureAwait(false) is null)
        {
            args.Add("-c");
            args.Add("user.name=Basis Package Manager");
        }
        if (await GetConfigValueAsync(repoRoot, "user.email", ct).ConfigureAwait(false) is null)
        {
            args.Add("-c");
            args.Add("user.email=basispm@localhost");
        }
        return args;
    }

    private static string Literal(string path) => ":(literal)" + path;

    private static List<string> SplitNul(string text) =>
        text.Split('\0').Select(s => s.Trim('\r', '\n')).Where(s => s.Length > 0).ToList();

    private static string Combine(string a, string b) =>
        string.Join('\n', new[] { a.Trim(), b.Trim() }.Where(s => s.Length > 0));

    private static string NullDevice => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "NUL" : "/dev/null";

    private static GitChangeKind DetermineKind(string xy)
    {
        if (xy == "??") return GitChangeKind.Untracked;
        if (xy.Contains('U') || xy is "AA" or "DD") return GitChangeKind.Conflicted;
        if (xy.Contains('R')) return GitChangeKind.Renamed;
        if (xy.Contains('D')) return GitChangeKind.Deleted;
        if (xy.Contains('A')) return GitChangeKind.Added;
        if (xy.Contains('M')) return GitChangeKind.Modified;
        return GitChangeKind.Other;
    }

    private Task<(int Code, string Stdout, string Stderr)> RunGitAsync(string repoRoot, IEnumerable<string> args, Action<string>? onProgress, CancellationToken ct, string? stdin = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var git = FindGit() ?? throw new InvalidOperationException("Git was not found. Install Git and make sure it is on your PATH.");
        return RunAsync(git, args, repoRoot, onProgress, ct, stdin, environment);
    }

    private async Task<(int Code, string Stdout, string Stderr)> RunAsync(string exe, IEnumerable<string> args, string? workingDir, Action<string>? onProgress, CancellationToken ct, string? stdin = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var argList = args.ToList();
        var cloneTarget = CloneTarget(argList, workingDir);
        var cloneTargetExisted = cloneTarget is not null && Directory.Exists(cloneTarget);
        var cloneTargetHadContent = cloneTargetExisted && Directory.EnumerateFileSystemEntries(cloneTarget!).Any();
        for (var attempt = 1; ; attempt++)
        {
            var result = await RunOnceAsync(exe, argList, workingDir, onProgress, ct, stdin, environment).ConfigureAwait(false);
            if (result.Code == 0 || ct.IsCancellationRequested) return result;
            var reason = GitRetry.Classify(argList, result.Stderr);
            var delays = _retry.DelaysFor(reason);
            if (attempt > delays.Count || cloneTargetHadContent) return result;
            if (cloneTarget is not null && !TryClearCloneTarget(cloneTarget, cloneTargetExisted)) return result;
            onProgress?.Invoke(GitRetry.Describe(reason, attempt + 1, delays.Count + 1));
            await Task.Delay(delays[attempt - 1], ct).ConfigureAwait(false);
        }
    }

    private static string? CloneTarget(List<string> args, string? workingDir)
    {
        if (GitRetry.CommandOf(args) != "clone") return null;
        var separator = args.IndexOf("--");
        if (separator < 0 || separator != args.Count - 3) return null;
        return Path.GetFullPath(args[^1], workingDir ?? Environment.CurrentDirectory);
    }

    private static bool TryClearCloneTarget(string target, bool keepFolder)
    {
        try
        {
            FileRetry.DeleteDirectory(target, keepFolder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Clearing {target} before cloning it again", ex);
            return false;
        }
    }

    private async Task<(int Code, string Stdout, string Stderr)> RunOnceAsync(string exe, IReadOnlyList<string> args, string? workingDir, Action<string>? onProgress, CancellationToken ct, string? stdin, IReadOnlyDictionary<string, string>? environment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (stdin is not null) psi.StandardInputEncoding = new UTF8Encoding(false);
        if (!string.IsNullOrEmpty(workingDir)) psi.WorkingDirectory = workingDir;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("core.longpaths=true");
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_MERGE_AUTOEDIT"] = "no";
        // Defence in depth: even if a hostile URL reaches git, only real fetch protocols are permitted.
        // This disables ext:: (arbitrary command execution) and file: at the git layer for every call.
        psi.Environment["GIT_ALLOW_PROTOCOL"] = AllowedProtocols;
        if (environment is not null)
            foreach (var (name, value) in environment) psi.Environment[name] = value;

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            stderr.AppendLine(e.Data);
            onProgress?.Invoke(e.Data);
        };

        if (!p.Start()) throw new InvalidOperationException($"Failed to start {exe}");
        using var stop = IsNetworkCommand(args) ? ct.Register(() => Kill(p)) : default;
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (stdin is not null)
        {
            await p.StandardInput.WriteAsync(stdin.AsMemory(), ct).ConfigureAwait(false);
            p.StandardInput.Close();
        }
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static bool IsNetworkCommand(IEnumerable<string> args) => GitRetry.CommandOf(args) is "clone" or "fetch" or "ls-remote" or "push";

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { DiagnosticLog.Write("Stopping a cancelled git command", ex); }
    }
}
