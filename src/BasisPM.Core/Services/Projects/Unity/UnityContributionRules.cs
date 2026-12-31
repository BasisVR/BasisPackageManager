using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

internal sealed class UnityContributionRules : ProjectContributionRules
{
    public override string PackageFolderName => "Packages";

    public override string? EditorProjectFolder(string repositoryRoot, string editorProjectPath, BasisLayout layout)
    {
        var relative = Path.GetRelativePath(repositoryRoot, editorProjectPath).Replace('\\', '/').Trim('/');
        if (relative == ".") relative = "";
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return null;
        if (layout.ProjectFolder.Length > 0)
        {
            if (relative != layout.ProjectFolder && !relative.StartsWith(layout.ProjectFolder + "/", StringComparison.Ordinal)) return null;
            relative = relative.Length > layout.ProjectFolder.Length ? relative[(layout.ProjectFolder.Length + 1)..] : "";
        }
        return Join(layout.BasisFolder, relative);
    }

    public override (BasisChangeArea Area, string Name, string Folder) Classify(string path, string? editorProjectFolder)
    {
        if (editorProjectFolder is null) return (BasisChangeArea.Repository, "", "");
        var prefix = editorProjectFolder.Length == 0 ? "" : editorProjectFolder + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return (BasisChangeArea.Repository, "", "");
        var parts = path[prefix.Length..].Split('/');
        return parts.Length >= 3 && parts[0] == PackageFolderName
            ? (BasisChangeArea.Package, parts[1], prefix + PackageFolderName + "/" + parts[1])
            : (BasisChangeArea.Project, "", editorProjectFolder);
    }

    public override bool IsEditorChurn(BasisChange change, string? editorProjectFolder)
    {
        if (change.Kind != BasisChangeKind.Modified) return false;
        var prefix = editorProjectFolder is { Length: > 0 } folder ? folder + "/" : "";
        var inEditorProject = change.Path.StartsWith(prefix, StringComparison.Ordinal) ? change.Path[prefix.Length..] : null;
        if (inEditorProject is "Packages/packages-lock.json" or "ProjectSettings/ProjectVersion.txt" or "Assets/AddressableAssetsData/AddressableAssetSettings.asset") return true;
        return change.Path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) && change.Path.Contains("/Fonts/", StringComparison.OrdinalIgnoreCase);
    }

    public override IReadOnlyList<BasisChange> ExpandSelection(IEnumerable<BasisChange> changes, IEnumerable<string> paths)
    {
        var all = changes.ToDictionary(change => change.Path, StringComparer.Ordinal);
        var picked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (!all.ContainsKey(path)) continue;
            picked.Add(path);
            if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                if (all.ContainsKey(path[..^5])) picked.Add(path[..^5]);
            }
            else if (all.ContainsKey(path + ".meta")) picked.Add(path + ".meta");
            for (var folder = Parent(path); folder.Length > 0; folder = Parent(folder))
                if (all.TryGetValue(folder + ".meta", out var meta) && meta.Kind == BasisChangeKind.Added) picked.Add(meta.Path);
        }
        foreach (var meta in all.Values.Where(change => change.Path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) && change.Kind == BasisChangeKind.Deleted).OrderByDescending(change => change.Path.Length))
        {
            if (picked.Contains(meta.Path)) continue;
            var folder = meta.Path[..^5] + "/";
            var inside = all.Keys.Where(path => path.StartsWith(folder, StringComparison.Ordinal)).ToList();
            if (inside.Count > 0 && inside.All(picked.Contains)) picked.Add(meta.Path);
        }
        return all.Values.Where(change => picked.Contains(change.Path)).OrderBy(change => change.Path, StringComparer.Ordinal).ToList();
    }

    private static string Join(string folder, string path) => folder.Length == 0 ? path : path.Length == 0 ? folder : folder + "/" + path;
    private static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }
}
