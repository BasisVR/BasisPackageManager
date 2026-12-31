using BasisPM.Core.Models;
using System.Text.Json;

namespace BasisPM.Core.Services;

/// <summary>
/// A project's engine owns its file conventions and integration with the editor.
/// Implementations are stateless. A single instance can serve many open projects.
/// </summary>
public abstract class ProjectEngine
{
    /// <summary>Prepare the client after its project files or checked out sources change.</summary>
    public virtual Task BuildClientAsync(string project, CancellationToken ct) => Task.CompletedTask;

    public virtual string? ClientBuildCommand(string project) => null;

    public abstract string Name { get; }
    public abstract bool IsRoot(string path);
    public virtual bool IsLegacyPartialRoot(string path) => false;
    public abstract string ExplainMissingRoot(string path);
    public abstract string ReadVersion(string path);
    public abstract bool IsEditorOpen(string path);
    public abstract ProjectLayout Layout(string project);
    public abstract BasisRepository Basis { get; }
    public abstract ProjectSetup Setup { get; }
    public virtual ProjectTemplateMode DefaultGameTemplate => Templates is null ? ProjectTemplateMode.None : ProjectTemplateMode.Copy;
    public abstract IProjectManifest Manifest { get; }
    public abstract string ManifestRelativePath { get; }
    public virtual IReadOnlySet<string> ReadBasisPackageIds(string? manifestText)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(manifestText)) return ids;
        try
        {
            using var document = JsonDocument.Parse(manifestText);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("dependencies", out var dependencies) && dependencies.ValueKind == JsonValueKind.Object)
                foreach (var dependency in dependencies.EnumerateObject()) ids.Add(dependency.Name);
        }
        catch (JsonException ex) { DiagnosticLog.Write($"Reading the {Name} Basis package manifest", ex); }
        return ids;
    }
    public virtual ProjectPackageMap PackageMap(string project) => new(Layout(project), Manifest);
    public abstract ProjectPackageRules PackageRules { get; }
    public virtual bool SupportsUnityProjectSettings => false;
    public virtual bool SupportsUnityPackageAuthoring => false;
    public virtual IProjectTemplates? Templates => null;
    public virtual ProjectContributionRules? Contributions => null;
    public virtual ProjectCheckouts Checkouts { get; } = new();
    public abstract IProjectMounts Mounts { get; }
    public virtual IReadOnlyList<ProjectStorageFolder> StorageFolders => [];
}

/// <summary>Editor-owned project data that storage tools can measure or clean safely.</summary>
public sealed record ProjectStorageFolder(StorageArea Area, string RelativePath, bool Cleanable = false,
    bool KeepFolder = false, bool RequiresEditorClosed = false);

/// <summary>Optional editor-specific rules for grouping and selecting contribution changes.</summary>
public abstract class ProjectContributionRules : IProjectContributionRules
{
    public abstract string PackageFolderName { get; }
    public abstract string? EditorProjectFolder(string repositoryRoot, string editorProjectPath, BasisLayout layout);
    public abstract (BasisChangeArea Area, string Name, string Folder) Classify(string path, string? editorProjectFolder);
    public virtual bool IsEditorChurn(BasisChange change, string? editorProjectFolder) => false;
    public virtual IReadOnlyList<BasisChange> ExpandSelection(IEnumerable<BasisChange> changes, IEnumerable<string> paths)
    {
        var all = changes.ToDictionary(change => change.Path, StringComparer.Ordinal);
        var picked = paths.Where(all.ContainsKey).ToHashSet(StringComparer.Ordinal);
        return all.Values.Where(change => picked.Contains(change.Path)).OrderBy(change => change.Path, StringComparer.Ordinal).ToList();
    }
}

/// <summary>The editor's package selection, independent of BPM's shared manifest and lock.</summary>
public interface IProjectManifest
{
    IReadOnlyDictionary<string, string> ReadDependencies(string project);
    IReadOnlyDictionary<string, string> ReadDependenciesFromText(string? text) =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    Task<PackageManifest> ReadAsync(string project, CancellationToken ct);
    Task SaveAsync(string project, PackageManifest manifest, CancellationToken ct);
}
