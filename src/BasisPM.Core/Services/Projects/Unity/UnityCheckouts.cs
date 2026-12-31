using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

internal sealed class UnityCheckouts(IProjectTemplates templates) : ProjectCheckouts
{
    // UPM ignores unmounted packages, so keep disabled packages available for later.
    protected override IEnumerable<string> AdditionalFolders(BpmManifest manifest, BpmLock locked, string name, BpmCheckout checkout)
    {
        foreach (var (id, package) in manifest.Packages)
        {
            if (!package.IsEnabled && BpmVersion.Parse(package.Version) is { Kind: BpmVersionKind.Checkout } off && off.Value == name && BasisDevStore.IsValidId(id))
            {
                yield return ProjectLayout.Join(checkout.PackagesFolder, id);
            }
        }
        if (string.Equals(manifest.Settings?.Template, name, StringComparison.Ordinal))
            foreach (var part in templates.Folders(checkout)) yield return part;
    }

    public override bool CanReplaceIgnored(string path) => UnityPinnedChanges.IsMeta(path);

    public override Task<PinnedChanges> InspectPinnedAsync(GitService git, ProjectLayout layout, string folder,
        IReadOnlyList<GitWorkingEntry> changes, CancellationToken ct) => Task.FromResult<PinnedChanges>(new UnityPinnedChanges(changes));
}

internal sealed class UnityPinnedChanges : PinnedChanges
{
    private readonly IReadOnlyList<GitWorkingEntry> _changes;

    public UnityPinnedChanges(IReadOnlyList<GitWorkingEntry> changes) : base(changes, IsMeta) => _changes = changes;

    // Unity writes .meta files into every loaded package. Only other changes count as edits.
    internal static bool IsMeta(string path) => path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

    public override async Task<GitResult> RestoreGeneratedAsync(GitService git, string name, string folder, Action<string>? progress, CancellationToken ct)
    {
        var touchedMetas = _changes.Where(c => !c.IsUntracked && c.Code[0] != 'A' && IsMeta(c.Path)).Select(c => c.Path).ToList();
        if (touchedMetas.Count > 0)
        {
            progress?.Invoke($"Putting back {touchedMetas.Count} .meta file(s) Unity changed in {name}…");
            var putBack = await git.RestorePathsFromHeadAsync(folder, touchedMetas, ct).ConfigureAwait(false);
            if (!putBack.Ok) return new GitResult(false, putBack.Code, $"Couldn't put back the .meta files Unity changed in {name}: {putBack.Output}");
        }
        return new GitResult(true, 0, "");
    }

    public override void BeforeReset(string folder, IReadOnlyList<string> incoming)
    {
        if (Edits.Count > 0) RemoveReplacedMetas(folder, _changes, incoming);
    }

    public override void AfterReset(string folder) => RemoveOrphanMetas(folder, _changes.Where(c => c.IsUntracked).Select(c => c.Path));

    // Git won't write over an untracked file while it keeps edits, so a .meta Unity made goes first when the new commit ships that .meta.
    private static void RemoveReplacedMetas(string root, IReadOnlyList<GitWorkingEntry> changes, IReadOnlyList<string> incoming)
    {
        var shipped = incoming.ToHashSet(StringComparer.Ordinal);
        foreach (var path in changes.Where(c => c.IsUntracked && IsMeta(c.Path) && shipped.Contains(c.Path) && GitUrlPolicy.IsSafeSubPath(c.Path)).Select(c => c.Path))
        {
            var meta = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                File.Delete(meta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Removing {meta}", ex);
            }
        }
    }

    // A .meta Unity made for a file the new commit no longer has would only make Unity warn. One whose file is still there keeps its GUID.
    private static void RemoveOrphanMetas(string root, IEnumerable<string> untracked)
    {
        foreach (var path in untracked.Where(p => IsMeta(p) && GitUrlPolicy.IsSafeSubPath(p)).OrderByDescending(p => p.Count(c => c == '/')))
        {
            var meta = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            var target = meta[..^5];
            try
            {
                if (File.Exists(target) || Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) continue;
                if (Directory.Exists(target)) Directory.Delete(target);
                File.Delete(meta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Removing {meta}", ex);
            }
        }
    }
}
