using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed class UnityProjectTemplates : IProjectTemplates
{
    private static readonly string[] Parts = ["Assets", "ProjectSettings"];

    public IReadOnlyList<string> Folders(BpmCheckout checkout) =>
        Parts.Select(part => ProjectLayout.Join(checkout.ProjectFolder, part)).ToList();

    public BpmResult Copy(string projectPath, string checkoutProject)
    {
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        foreach (var part in Parts)
        {
            var from = Path.Combine(checkoutProject, part);
            var to = Path.Combine(projectPath, part);
            if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any())
            {
                issues.Add(new(BpmIssueLevel.Warning, part, $"{part} isn't empty, so the Basis template wasn't copied into it."));
                continue;
            }
            if (!Directory.Exists(from)) continue;
            ProjectFiles.CopyFolder(from, to, transform: (path, bytes) => TemplateBytes(part + "/" + path, bytes));
            done.Add($"Copied the Basis {part}.");
        }
        return new BpmResult(true, issues, done);
    }

    public async Task<BpmTemplatePlan> PlanAsync(GitService git, ProjectLayout layout, string checkoutName, string toCommit, CancellationToken ct)
    {
        var projectPath = layout.Root;
        var manifest = BpmStore.ReadManifest(layout);
        var locked = BpmStore.ReadLock(layout);
        if (!string.Equals(manifest.Settings?.Template, checkoutName, StringComparison.Ordinal)) return BpmTemplatePlan.None;
        if (manifest.Checkouts?.GetValueOrDefault(checkoutName) is not { } checkout || locked.Checkouts?.GetValueOrDefault(checkoutName)?.Commit is not { } from) return BpmTemplatePlan.None;
        if (from == toCommit) return BpmTemplatePlan.None;
        var bare = layout.BareRepository(checkoutName, checkout);
        var folder = layout.Checkout(checkoutName, checkout);
        var changes = await git.DiffTreesAsync(bare, from, toCommit, ct).ConfigureAwait(false) ?? Array.Empty<GitTreeChange>();
        var prefixes = Folders(checkout).Select(f => f + "/").ToList();
        var projectFolder = checkout.ProjectFolder;
        var plan = new List<BpmTemplateChange>();
        var config = BasisConfigService.TryRead(projectPath);
        foreach (var change in changes)
        {
            if (!prefixes.Any(p => change.Path.StartsWith(p, StringComparison.Ordinal))) continue;
            var relative = projectFolder.Length == 0 ? change.Path : change.Path[(projectFolder.Length + 1)..];
            var local = Path.Combine(projectPath, relative.Replace('/', Path.DirectorySeparatorChar));
            var basePath = Path.Combine(folder, change.Path.Replace('/', Path.DirectorySeparatorChar));
            var localExists = File.Exists(local);
            var same = localExists && File.Exists(basePath) && SameTemplateBytes(local, basePath, relative, config);
            plan.Add(change.Status switch
            {
                'A' => !localExists ? new(relative, BpmTemplateChangeKind.Add, "new in Basis") : new(relative, BpmTemplateChangeKind.Conflict, "new in Basis, and the project already has a different file there"),
                'D' => !localExists ? new(relative, BpmTemplateChangeKind.Skip, "removed in Basis and already gone here") : same ? new(relative, BpmTemplateChangeKind.Delete, "removed in Basis") : new(relative, BpmTemplateChangeKind.Conflict, "removed in Basis, but you changed it"),
                _ => !localExists ? new(relative, BpmTemplateChangeKind.Skip, "changed in Basis, but you deleted it") : same ? new(relative, BpmTemplateChangeKind.Update, "changed in Basis") : new(relative, BpmTemplateChangeKind.Conflict, "changed in Basis and by you"),
            });
        }
        return new BpmTemplatePlan(checkoutName, from, toCommit, plan.OrderBy(c => c.Path, StringComparer.Ordinal).ToList());
    }

    public BpmResult Apply(ProjectLayout layout, BpmTemplatePlan plan, BpmCheckout checkout)
    {
        var projectPath = layout.Root;
        var checkoutFolder = layout.Checkout(plan.Checkout, checkout);
        var checkoutProjectFolder = checkout.ProjectFolder;
        var done = new List<string>();
        var issues = new List<BpmIssue>();
        int added = 0, updated = 0, deleted = 0;
        var config = BasisConfigService.TryRead(projectPath);
        foreach (var change in plan.Changes)
        {
            var local = Path.Combine(projectPath, change.Path.Replace('/', Path.DirectorySeparatorChar));
            var source = Path.Combine(checkoutFolder, (checkoutProjectFolder.Length == 0 ? change.Path : checkoutProjectFolder + "/" + change.Path).Replace('/', Path.DirectorySeparatorChar));
            try
            {
                switch (change.Kind)
                {
                    case BpmTemplateChangeKind.Add or BpmTemplateChangeKind.Update:
                        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                        File.WriteAllBytes(local, TemplateBytes(change.Path, File.ReadAllBytes(source), config));
                        if (change.Kind == BpmTemplateChangeKind.Add) added++; else updated++;
                        break;
                    case BpmTemplateChangeKind.Delete:
                        File.Delete(local);
                        deleted++;
                        break;
                    case BpmTemplateChangeKind.Conflict:
                        issues.Add(new(BpmIssueLevel.Warning, change.Path, $"{change.Path}: {change.Reason}. Left as it is; compare it with {source}."));
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { issues.Add(new(BpmIssueLevel.Error, change.Path, $"{change.Path}: {ex.Message}")); }
        }
        done.Add($"Template: {added} added, {updated} updated, {deleted} removed, {plan.Changes.Count(c => c.Kind == BpmTemplateChangeKind.Conflict)} left for you.");
        issues.AddRange(ValidateAssets(projectPath, plan.Changes.Where(c => c.Kind is BpmTemplateChangeKind.Add or BpmTemplateChangeKind.Update or BpmTemplateChangeKind.Delete).Select(c => c.Path).ToList()));
        return new BpmResult(!issues.Any(i => i.Level == BpmIssueLevel.Error), issues, done);
    }

    public static IReadOnlyList<BpmIssue> ValidateAssets(string projectPath, IReadOnlyCollection<string>? touched = null)
    {
        var check = touched?.Select(t => Path.GetFullPath(Path.Combine(projectPath, t.EndsWith(".meta", StringComparison.Ordinal) ? t : t + ".meta"))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var issues = new List<BpmIssue>();
        var assets = Path.Combine(projectPath, "Assets");
        if (!Directory.Exists(assets)) return issues;
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in Directory.EnumerateFiles(assets, "*.meta", SearchOption.AllDirectories))
        {
            var target = meta[..^5];
            if ((check is null || check.Contains(Path.GetFullPath(meta))) && !File.Exists(target) && !Directory.Exists(target)) issues.Add(new(BpmIssueLevel.Warning, Rel(projectPath, meta), $"{Rel(projectPath, meta)} has no asset next to it."));
            string? guid = null;
            try { guid = File.ReadLines(meta).Take(4).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("guid:", StringComparison.Ordinal))?[5..].Trim(); }
            catch (IOException) { }
            if (string.IsNullOrEmpty(guid)) continue;
            if (seen.TryGetValue(guid, out var other)) issues.Add(new(BpmIssueLevel.Error, Rel(projectPath, meta), $"{Rel(projectPath, meta)} and {Rel(projectPath, other)} share the GUID {guid}."));
            else seen[guid] = meta;
        }
        return issues;
    }

    private static readonly (string From, string To)[] ProjectSettingsRenames =
    {
        ("com.BasisUnity.BasisUnity", "org.BasisUnity.BasisUnity"),
        ("com.Basis-Unity.Basis-Unity", "org.Basis-Unity.Basis-Unity"),
    };

    public static byte[] TemplateBytes(string relativePath, byte[] bytes, BasisConfig? config = null)
    {
        if (!string.Equals(relativePath, BasisConfigService.ProjectSettingsFile, StringComparison.Ordinal)) return bytes;
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        var renamed = ProjectSettingsRenames.Aggregate(text, (t, r) => t.Replace(r.From, r.To, StringComparison.Ordinal));
        if (config is { HasIdentity: true } && BasisConfigService.Validate(config).All(i => i.Level != BpmIssueLevel.Error)) renamed = BasisConfigService.Apply(renamed, config);
        return renamed == text ? bytes : System.Text.Encoding.UTF8.GetBytes(renamed);
    }

    private static bool SameTemplateBytes(string local, string template, string relativePath, BasisConfig? config)
    {
        var expected = TemplateBytes(relativePath, File.ReadAllBytes(template), config);
        return new FileInfo(local).Length == expected.Length && File.ReadAllBytes(local).AsSpan().SequenceEqual(expected);
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
