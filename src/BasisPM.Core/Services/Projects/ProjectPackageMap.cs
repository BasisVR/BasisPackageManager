using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>A snapshot of the editor's package locations for one operation.</summary>
public class ProjectPackageMap(ProjectLayout layout, IProjectManifest manifest)
{
    private readonly Lazy<IReadOnlyDictionary<string, string>> _dependencies = new(() => manifest.ReadDependencies(layout.Root));
    public IReadOnlyDictionary<string, string> Dependencies => _dependencies.Value;
    public static ProjectPackageMap For(string project) => ProjectService.Default.Resolve(project).PackageMap(project);

    public virtual IReadOnlyList<InventoryRegistryScope> RegistryScopes => [];
    public virtual IEnumerable<string> LockedIds => [];
    public virtual string? LockedCommit(string id) => null;
    public virtual void ForgetLocked(string id) { }
    public virtual bool HasCache => false;
    public virtual (string Folder, string Commit)? CachedPackage(string id) => null;

    public virtual bool PreferEmbedded => false;
    protected virtual ProjectPackageRef? ProjectFiles => null;
    protected virtual IEnumerable<ProjectPackageRef> CachedPackages() => [];

    public IReadOnlyList<ProjectPackageRef> List(bool includeProject = true)
    {
        var found = new Dictionary<string, ProjectPackageRef>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(layout.Packages))
            foreach (var dir in SafeDirectories(layout.Packages))
                if (ReadName(dir) is { } name) found.TryAdd(name, new(name, Path.GetFullPath(dir), PackageOrigin.Embedded));

        foreach (var (id, value) in Dependencies)
        {
            if ((PreferEmbedded && found.ContainsKey(id)) || layout.LocalFolder(value) is not { } folder) continue;
            found[id] = new(id, folder, PackageOrigin.Local);
        }
        foreach (var cached in CachedPackages()) found.TryAdd(cached.Id, cached);

        var list = found.Values.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToList();
        if (includeProject && ProjectFiles is { } project) list.Insert(0, project);
        return list;
    }

    public virtual IReadOnlyList<string> Unresolved(IReadOnlyList<ProjectPackageRef> found)
    {
        var have = found.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Dependencies.Keys.Where(id => !have.Contains(id)).ToList();
    }

    public static ProjectPackageRef? Owner(IReadOnlyList<ProjectPackageRef> packages, string project, string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        string full;
        try { full = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(project, file)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        ProjectPackageRef? best = null;
        foreach (var package in packages)
        {
            var root = Path.TrimEndingDirectorySeparator(package.Root) + Path.DirectorySeparatorChar;
            if (full.StartsWith(root, Platform.PathComparison()) && (best is null || root.Length > best.Root.Length + 1)) best = package;
        }
        return best;
    }

    public static string? ReadName(string folder)
    {
        var path = Path.Combine(folder, "package.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() is { Length: > 0 } value ? value : Path.GetFileName(folder);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return Path.GetFileName(folder); }
    }

    protected static IEnumerable<string> SafeDirectories(string folder)
    {
        try { return Directory.EnumerateDirectories(folder).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Listing {folder}", ex); return Array.Empty<string>(); }
    }
}
