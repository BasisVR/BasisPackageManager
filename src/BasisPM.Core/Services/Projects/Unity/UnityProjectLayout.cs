namespace BasisPM.Core.Services;

internal sealed class UnityProjectLayout(string project) : ProjectLayout(project)
{
    public const string DevFolder = ".basisdev";
    private const int MaxLevels = 4;

    public override string PackagesRelative => "Packages";

    // Backups are also available for incomplete projects missing ProjectVersion.txt.
    public override bool CanBackUp => !string.IsNullOrWhiteSpace(Root)
        && Directory.Exists(Path.Combine(Root, "Assets")) && Directory.Exists(Path.Combine(Root, "ProjectSettings"));
    public override IReadOnlyList<string> BackupFolders => ["Assets", PackagesRelative, "ProjectSettings", "UserSettings"];
    public override string WorkspaceName => DevFolder;

    // A Unity project inside a Basis clone normally shares a workspace with
    // its server. A closer existing workspace always wins.
    public override string Workspace
    {
        get
        {
            var path = Path.GetFullPath(Root);
            var folder = new DirectoryInfo(path);
            for (var level = 0; level <= MaxLevels && folder is not null; level++, folder = folder.Parent)
            {
                var candidate = Path.Combine(folder.FullName, WorkspaceName);
                if (Directory.Exists(candidate)) return candidate;
            }
            return Path.Combine(CloneRoot ?? path, WorkspaceName);
        }
    }

    private string? CloneRoot
    {
        get
        {
            var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root)))?.FullName;
            return parent is not null && Directory.Exists(Path.Combine(parent, ServerPackageService.ServerFolderName))
                && (Directory.Exists(Path.Combine(parent, ".git")) || File.Exists(Path.Combine(parent, ".git")))
                ? parent : null;
        }
    }

    public override string? ServerRoot => CloneRoot ?? Path.GetDirectoryName(Path.GetFullPath(Root));
}
