using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed class BasisLeftoverService
{
    public const string BackupFolderName = "leftovers";
    public const string ListFileName = "moved.txt";
    public const int MaxPathspecs = 400;
    private readonly GitService _git;
    private readonly ProjectService _projects;

    public BasisLeftoverService(GitService git, ProjectService? projects = null)
    {
        _git = git;
        _projects = projects ?? ProjectService.Default;
    }

    public static string BackupRoot(string repoRoot) => Path.Combine(repoRoot, BasisDevStore.FolderName, BackupFolderName);

    public async Task<BasisLeftovers> FindAsync(string repoRoot, CancellationToken ct = default)
    {
        var root = await _git.GetTopLevelAsync(repoRoot, ct).ConfigureAwait(false);
        if (root is null)
        {
            return BasisLeftovers.None(repoRoot);
        }
        var scopes = _projects.ForRepository(root).Basis.LeftoverScopes;
        if (scopes.Count == 0) return BasisLeftovers.None(root);
        var untracked = await _git.ListUntrackedAsync(root, ct).ConfigureAwait(false);
        if (untracked is null)
        {
            return BasisLeftovers.None(root);
        }
        var inScope = new List<string>();
        var specs = new HashSet<string>(StringComparer.Ordinal);
        var scopeRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in untracked)
        {
            if (path.EndsWith('/') || ScopeLength(path, scopes) is not { } length)
            {
                continue;
            }
            inScope.Add(path);
            var rest = path.IndexOf('/', length + 1);
            specs.Add(rest < 0 ? path : path[..rest]);
            scopeRoots.Add(path[..length]);
        }
        if (inScope.Count == 0)
        {
            return BasisLeftovers.None(root);
        }
        var wanted = new HashSet<string>(inScope, StringComparer.Ordinal);
        var history = await _git.ListHistoricalBlobsAsync(root, specs.Count <= MaxPathspecs ? specs : scopeRoots, wanted, ct).ConfigureAwait(false);
        if (history is null || history.Count == 0)
        {
            return BasisLeftovers.None(root);
        }
        var candidates = inScope.Where(p => history.ContainsKey(p) && File.Exists(Full(root, p))).ToList();
        var hashes = await _git.HashFilesAsync(root, candidates, ct).ConfigureAwait(false);
        if (hashes is null)
        {
            return BasisLeftovers.None(root);
        }
        var matched = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (history[candidates[i]].Contains(hashes[i]))
            {
                matched.Add(candidates[i]);
            }
        }
        return Plan(root, matched, wanted, scopes);
    }

    public async Task<BasisLeftoverCleanup> CleanAsync(string repoRoot, Action<string>? progress = null, CancellationToken ct = default)
    {
        var found = await FindAsync(repoRoot, ct).ConfigureAwait(false);
        return found.IsEmpty ? BasisLeftoverCleanup.None : Move(found, progress, ct);
    }

    public async Task<BasisLeftoverCleanup> TryCleanAsync(string repoRoot, Action<string>? progress = null, CancellationToken ct = default)
    {
        try
        {
            return await CleanAsync(repoRoot, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            DiagnosticLog.Write($"Cleaning files Basis no longer ships out of {repoRoot}", ex);
            return BasisLeftoverCleanup.None;
        }
    }

    public static BasisLeftoverCleanup Move(BasisLeftovers found, Action<string>? progress = null, CancellationToken ct = default)
    {
        var root = found.RepoRoot;
        var backupRoot = BackupRoot(root);
        var backup = Path.Combine(backupRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        for (var n = 2; Directory.Exists(backup); n++)
        {
            backup = Path.Combine(backupRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}-{n}");
        }
        GitExclude.Add(root, Path.Combine(root, BasisDevStore.FolderName));
        progress?.Invoke($"Moving {found.Files.Count} file(s) Basis no longer ships to {backup}…");
        var moved = new List<string>();
        var failed = new List<string>();
        foreach (var group in found.Files.GroupBy(AssetOf, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var done = new List<string>();
            try
            {
                foreach (var path in group)
                {
                    var target = Full(backup, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(Full(root, path), target);
                    done.Add(path);
                }
                moved.AddRange(done);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Moving {group.Key} out of {root}", ex);
                failed.AddRange(group);
                foreach (var path in done)
                {
                    try
                    {
                        File.Move(Full(backup, path), Full(root, path));
                    }
                    catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                    {
                        DiagnosticLog.Write($"Putting {path} back in {root}", back);
                        moved.Add(path);
                        failed.Remove(path);
                    }
                }
            }
        }
        foreach (var folder in found.Folders.OrderByDescending(f => f.Length))
        {
            var full = Full(root, folder);
            try
            {
                if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any())
                {
                    Directory.Delete(full);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Removing the emptied folder {full}", ex);
            }
        }
        if (moved.Count > 0)
        {
            try
            {
                File.WriteAllText(Path.Combine(backup, ListFileName), string.Join('\n', moved) + '\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Listing the files moved to {backup}", ex);
            }
        }
        return new BasisLeftoverCleanup(moved, moved.Count > 0 ? backup : null, failed);
    }

    private static BasisLeftovers Plan(string root, IReadOnlySet<string> matched, IReadOnlySet<string> untracked, IReadOnlyList<string> scopes)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var folderMetas = new List<string>();
        foreach (var path in matched)
        {
            if (path.EndsWith(".meta", StringComparison.Ordinal))
            {
                var asset = path[..^5];
                if (Directory.Exists(Full(root, asset)))
                {
                    folderMetas.Add(path);
                }
                else if (!File.Exists(Full(root, asset)) || matched.Contains(asset))
                {
                    files.Add(path);
                }
            }
            else if (!File.Exists(Full(root, path + ".meta")) || matched.Contains(path + ".meta"))
            {
                files.Add(path);
            }
        }
        var emptied = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Empties(string folder)
        {
            if (emptied.TryGetValue(folder, out var known))
            {
                return known;
            }
            emptied[folder] = false;
            var result = true;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(Full(root, folder)))
                {
                    var rel = folder + "/" + Path.GetFileName(entry);
                    if (Directory.Exists(entry))
                    {
                        result = Empties(rel);
                    }
                    else if (!files.Contains(rel))
                    {
                        result = rel.EndsWith(".meta", StringComparison.Ordinal) && untracked.Contains(rel) && Directory.Exists(Full(root, rel[..^5]))
                            && (matched.Contains(rel) || IsFolderMeta(Full(root, rel))) && Empties(rel[..^5]);
                    }
                    if (!result)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Looking through {folder} for files Basis no longer ships", ex);
                result = false;
            }
            emptied[folder] = result;
            return result;
        }
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.ToList())
        {
            for (var parent = ParentOf(file); parent is not null && ScopeLength(parent + "/", scopes) is { } length && parent.Length > length; parent = ParentOf(parent))
            {
                if (!Empties(parent))
                {
                    break;
                }
                folders.Add(parent);
            }
        }
        foreach (var meta in folderMetas)
        {
            if (Empties(meta[..^5]))
            {
                folders.Add(meta[..^5]);
            }
        }
        foreach (var folder in folders.ToList())
        {
            foreach (var sub in Directory.EnumerateDirectories(Full(root, folder), "*", SearchOption.AllDirectories))
            {
                folders.Add(Path.GetRelativePath(root, sub).Replace('\\', '/'));
            }
        }
        foreach (var folder in folders)
        {
            var meta = folder + ".meta";
            if (untracked.Contains(meta) && File.Exists(Full(root, meta)) && (matched.Contains(meta) || IsFolderMeta(Full(root, meta))))
            {
                files.Add(meta);
            }
            foreach (var entry in Directory.EnumerateFiles(Full(root, folder), "*", SearchOption.AllDirectories))
            {
                files.Add(Path.GetRelativePath(root, entry).Replace('\\', '/'));
            }
        }
        return new BasisLeftovers(root, files.OrderBy(f => f, StringComparer.Ordinal).ToList(), folders.OrderBy(f => f, StringComparer.Ordinal).ToList());
    }

    private static int? ScopeLength(string path, IReadOnlyList<string> scopes)
    {
        var segments = path.Split('/');
        var length = 0;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].StartsWith('.'))
            {
                return null;
            }
            length += segments[i].Length;
            if (scopes.Contains(segments[i], StringComparer.Ordinal))
            {
                return length;
            }
            length++;
        }
        return null;
    }

    private static string AssetOf(string path) => path.EndsWith(".meta", StringComparison.Ordinal) ? path[..^5] : path;

    private static string? ParentOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : null;
    }

    private static bool IsFolderMeta(string file)
    {
        try
        {
            return new FileInfo(file).Length < 4096 && File.ReadLines(file).Any(l => l.Trim() == "folderAsset: yes");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading {file}", ex);
            return false;
        }
    }

    private static string Full(string root, string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
}
