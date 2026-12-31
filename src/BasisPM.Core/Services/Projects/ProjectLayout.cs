using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>
/// All paths here belong to one editor project. The repository, working copies
/// and machine-local metadata can each have different roots.
/// </summary>
public abstract class ProjectLayout(string root)
{
    public string Root { get; } = root;
    public abstract string PackagesRelative { get; }
    public string Packages => Path.Combine(Root, PackagesRelative.Replace('/', Path.DirectorySeparatorChar));
    public abstract string WorkspaceName { get; }
    public virtual string Workspace => Path.Combine(Path.GetFullPath(Root), WorkspaceName);
    public virtual string Metadata => Workspace;
    public virtual string? ServerRoot => null;

    public abstract bool CanBackUp { get; }
    public abstract IReadOnlyList<string> BackupFolders { get; }
    public virtual bool IncludeInBackup(FileSystemInfo entry) => true;

    public static ProjectLayout For(string project) => ProjectService.Default.Layout(project);

    // Paths inside Git trees always use forward slashes.
    internal static string Join(string parent, string child) => parent.Length == 0 ? child : parent + "/" + child;

    public string Package(string folder) => Path.Combine(Packages, folder);
    public string Clone(string name) => Path.Combine(Workspace, name);
    public string Checkout(string name, BpmCheckout checkout) =>
        string.IsNullOrWhiteSpace(checkout.Path) ? Clone(name) : Path.GetFullPath(Path.Combine(Root, checkout.Path));

    public string BareRepository(string name, BpmCheckout checkout) =>
        BareRepository(string.IsNullOrWhiteSpace(checkout.Repository) ? name : checkout.Repository.Trim());

    public string BareRepository(string name) => Path.Combine(Metadata, name.ToLowerInvariant() + ".git");

    public string ManifestLine(string packageRoot) =>
        "file:" + Path.GetRelativePath(Path.GetFullPath(Packages), Path.GetFullPath(packageRoot)).Replace('\\', '/');

    public string? LocalFolder(string? manifestValue)
    {
        if (manifestValue is null || !manifestValue.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        var target = manifestValue[5..].Trim();
        if (target.Length == 0 || target.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(Packages, target));
            return File.Exists(Path.Combine(full, "package.json")) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}
