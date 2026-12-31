using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed partial class BpmService
{
    public Task<BpmResult> MountAsync(string projectPath, CancellationToken ct = default) =>
        MountAsync(_projects.Resolve(projectPath), projectPath, ct);

    private Task<BpmResult> MountAsync(ProjectEngine engine, string projectPath, CancellationToken ct)
    {
        var layout = engine.Layout(projectPath);
        BpmManifest manifest;
        BpmLock locked;
        try { (manifest, locked) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout)); }
        catch (InvalidDataException ex) { return Task.FromResult(new BpmResult(false, [new(BpmIssueLevel.Error, BpmStore.ManifestFileName, ex.Message)], [])); }
        var issues = new List<BpmIssue>();
        var lines = DesiredLines(layout, manifest, locked, issues);
        return engine.Mounts.ApplyAsync(new(layout, lines, manifest.Settings, issues), ct);
    }

    public bool CanMount(string projectPath)
    {
        var engine = _projects.Resolve(projectPath);
        return engine.Mounts.CanMount(engine.Layout(projectPath));
    }

    public static IReadOnlyList<BpmMountLine> DesiredLines(string projectPath, BpmManifest manifest, BpmLock locked, List<BpmIssue>? issues = null) =>
        DesiredLines(ProjectLayout.For(projectPath), manifest, locked, issues);

    private static IReadOnlyList<BpmMountLine> DesiredLines(ProjectLayout layout, BpmManifest manifest, BpmLock locked, List<BpmIssue>? issues)
    {
        var projectPath = layout.Root;
        var overrides = BpmStore.ReadLocal(layout).Overrides ?? new Dictionary<string, string>();
        var packagesFolder = layout.Packages;
        var result = new List<BpmMountLine>();
        foreach (var (id, package) in locked.Packages.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (overrides.TryGetValue(id, out var overridePath))
            {
                var full = Path.GetFullPath(Path.Combine(projectPath, overridePath));
                if (!File.Exists(Path.Combine(full, "package.json"))) issues?.Add(new(BpmIssueLevel.Error, id, $"The local override for {id} points at {full}, which has no package.json."));
                result.Add(new(id, layout.ManifestLine(full), "override " + overridePath, true) { Preset = package.Preset });
                continue;
            }
            var version = BpmVersion.Parse(package.Version);
            switch (version.Kind)
            {
                case BpmVersionKind.Checkout:
                    if (manifest.Checkouts?.GetValueOrDefault(version.Value) is not { } checkout || string.IsNullOrWhiteSpace(package.Folder))
                    {
                        issues?.Add(new(BpmIssueLevel.Error, id, $"{id} comes from checkout {version.Value}, which {BpmStore.ManifestFileName} doesn't define."));
                        continue;
                    }
                    var folder = Path.Combine(layout.Checkout(version.Value, checkout), package.Folder.Replace('/', Path.DirectorySeparatorChar));
                    result.Add(new(id, layout.ManifestLine(folder), version.Value, false) { Preset = package.Preset });
                    break;
                case BpmVersionKind.Git:
                    var clone = layout.Clone(id);
                    var packageRoot = string.IsNullOrEmpty(version.SubPath) ? clone : Path.Combine(clone, version.SubPath.Replace('/', Path.DirectorySeparatorChar));
                    result.Add(new(id, layout.ManifestLine(packageRoot), "clone", false) { Preset = package.Preset });
                    break;
                case BpmVersionKind.File:
                    var target = Path.GetFullPath(Path.Combine(projectPath, version.Value));
                    var embedded = BasisDevStore.SamePath(Path.GetDirectoryName(target), packagesFolder);
                    result.Add(new(id, embedded ? null : layout.ManifestLine(target), embedded ? "embedded" : "file", false) { Preset = package.Preset });
                    break;
            }
        }
        foreach (var (id, overridePath) in overrides.Where(o => !locked.Packages.ContainsKey(o.Key)).OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            var full = Path.GetFullPath(Path.Combine(projectPath, overridePath));
            if (!File.Exists(Path.Combine(full, "package.json")))
            {
                issues?.Add(new(BpmIssueLevel.Error, id, $"The local override for {id} points at {full}, which has no package.json."));
            }
            result.Add(new(id, layout.ManifestLine(full), "override " + overridePath, true));
        }
        return result;
    }

    public string AddLocalPackage(string projectPath, string folder)
    {
        var full = Path.GetFullPath(folder);
        var info = BpmPackageIndex.ReadPackage(Path.Combine(full, "package.json"), null, "") ?? throw new ArgumentException($"{full} has no package.json with a name.");
        SetOverride(projectPath, info.Id, full);
        return info.Id;
    }

    public void SetOverride(string projectPath, string id, string? path)
    {
        if (!BasisDevStore.IsValidId(id)) throw new ArgumentException($"\"{id}\" isn't a valid package name.");
        string? relative = null;
        if (path is not null)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(Path.Combine(full, "package.json"))) throw new ArgumentException($"{full} has no package.json.");
            relative = Path.GetRelativePath(Path.GetFullPath(projectPath), full).Replace('\\', '/');
        }
        BpmStore.UpdateLocal(_projects.Layout(projectPath), project =>
        {
            project.Overrides ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (relative is null) project.Overrides.Remove(id);
            else project.Overrides[id] = relative;
        });
    }
}
