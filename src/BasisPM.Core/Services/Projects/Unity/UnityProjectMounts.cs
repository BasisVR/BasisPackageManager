using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

internal sealed class UnityProjectMounts(IProjectManifest manifest) : IProjectMounts
{
    public bool CanMount(ProjectLayout layout) => File.Exists(UnityProjectManifest.PathFor(layout.Root));

    public PackageManifest? ReadListedPackages(ProjectLayout layout) =>
        CanMount(layout) ? UnityProjectManifest.TryRead(UnityProjectManifest.PathFor(layout.Root)) : null;

    public async Task<BpmResult> ApplySelectionAsync(ProjectLayout layout, PackageManifest previous, PackageManifest proposed,
        BpmSettings? settings, CancellationToken ct)
    {
        var path = UnityProjectManifest.PathFor(layout.Root);
        if (!File.Exists(path))
            return new(false, [new(BpmIssueLevel.Error, "manifest.json", $"{path} doesn't exist.")], []);
        if (UnityProjectManifest.TryRead(path) is not { } current)
            return new(false, [new(BpmIssueLevel.Error, "manifest.json", $"{path} isn't valid JSON, so it was left unchanged.")], []);
        current.Dependencies = new Dictionary<string, string>(proposed.Dependencies, StringComparer.OrdinalIgnoreCase);
        await manifest.SaveAsync(layout.Root, current, ct).ConfigureAwait(false);
        return new(true, [], ["Saved the Unity package selection."]);
    }

    public async Task<BpmResult> ApplyAsync(BpmMountPlan plan, CancellationToken ct)
    {
        var layout = plan.Layout;
        var lines = plan.Lines;
        var issues = plan.Issues.ToList();
        var done = new List<string>();
        var manifestPath = UnityProjectManifest.PathFor(layout.Root);
        if (!File.Exists(manifestPath)) return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, "manifest.json", $"{manifestPath} doesn't exist.") }, done);

        var local = BpmStore.ReadLocal(layout);
        if (UnityProjectManifest.TryRead(manifestPath) is not { } unityManifest) return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, "manifest.json", $"{manifestPath} isn't valid JSON, so it was left unchanged.") }, done);
        var dependencies = unityManifest.Dependencies;
        var changed = 0;
        foreach (var mount in lines)
        {
            if (mount.Line is null) continue;
            if (!Exists(layout, mount.Line))
            {
                issues.Add(new(BpmIssueLevel.Error, mount.Id, $"{mount.Id} should load from {mount.Line[5..]}, which isn't there yet, so its line in Packages/manifest.json was left as it is. Run restore."));
                continue;
            }
            if (dependencies.TryGetValue(mount.Id, out var current) && current == mount.Line) continue;
            dependencies[mount.Id] = mount.Line;
            changed++;
        }
        var wanted = lines.Where(l => l.Line is not null).ToDictionary(l => l.Id, l => l.Line!, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, line) in local.Mounted ?? new Dictionary<string, string>())
        {
            if (wanted.ContainsKey(id) || !dependencies.TryGetValue(id, out var current) || current != line) continue;
            dependencies.Remove(id);
            changed++;
            done.Add($"Unmounted {id}.");
        }
        foreach (var embedded in lines.Where(l => l.Line is not null && Directory.Exists(layout.Package(l.Id))))
            issues.Add(new(BpmIssueLevel.Warning, embedded.Id, $"Packages/{embedded.Id} is embedded, and Unity uses it instead of the mount line."));
        if (changed > 0) await manifest.SaveAsync(layout.Root, unityManifest, ct).ConfigureAwait(false);
        BpmStore.UpdateLocal(layout, project => project.Mounted = wanted.Count == 0 ? null : new Dictionary<string, string>(wanted, StringComparer.Ordinal));
        var overrides = lines.Count(l => l.Override);
        done.Add(changed == 0 ? "Packages/manifest.json already mounts everything in the lock." : $"Wrote {changed} line(s) in Packages/manifest.json.");
        if (overrides > 0) issues.Add(new(BpmIssueLevel.Warning, "overrides", $"{overrides} local override(s) change Packages/manifest.json on this machine only. Don't commit those lines."));
        return new BpmResult(!issues.Any(i => i.Level == BpmIssueLevel.Error), issues, done);
    }

    private static bool Exists(ProjectLayout layout, string line)
    {
        var target = Path.GetFullPath(Path.Combine(layout.Packages, line[5..].Replace('/', Path.DirectorySeparatorChar)));
        return File.Exists(target) || File.Exists(Path.Combine(target, "package.json"));
    }

    public IEnumerable<BpmIssue> Inspect(ProjectLayout layout, IReadOnlyList<BpmMountLine> mounts)
    {
        var issues = new List<BpmIssue>();
        var manifestPath = UnityProjectManifest.PathFor(layout.Root);
        if (File.Exists(manifestPath))
        {
            var dependencies = UnityProjectManifest.TryRead(manifestPath)?.Dependencies ?? new Dictionary<string, string>();
            foreach (var mount in mounts.Where(m => m.Line is not null))
            {
                dependencies.TryGetValue(mount.Id, out var current);
                if (mount.Source == "clone" && !MountService.IsWorkingClone(layout.Clone(mount.Id))) issues.Add(new(BpmIssueLevel.Warning, mount.Id, $"{mount.Id} isn't cloned into {layout.WorkspaceName} yet. Run restore."));
                if (current != mount.Line) issues.Add(new(BpmIssueLevel.Warning, mount.Id, current is null ? $"{mount.Id} isn't mounted in Packages/manifest.json. Run mount." : $"Packages/manifest.json loads {mount.Id} from {current}, not {mount.Line}. Run mount."));
            }
        }
        if (mounts.Any(m => m.Override)) issues.Add(new(BpmIssueLevel.Info, "overrides", "Local overrides are active, so Packages/manifest.json differs from what's committed on this machine. Don't commit those lines."));
        return issues;
    }
}
