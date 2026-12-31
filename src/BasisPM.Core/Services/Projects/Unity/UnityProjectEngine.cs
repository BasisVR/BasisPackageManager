using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed class UnityProjectEngine : ProjectEngine
{
    public UnityProjectEngine()
    {
        Mounts = new UnityProjectMounts(Manifest);
        Checkouts = new UnityCheckouts(Templates);
    }

    public override BasisRepository Basis { get; } = new UnityBasisRepository();
    public override ProjectSetup Setup { get; } = new UnityProjectSetup();
    public override ProjectPackageRules PackageRules { get; } = new UnityPackageRules();
    public override bool SupportsUnityProjectSettings => true;
    public override bool SupportsUnityPackageAuthoring => true;
    public override IProjectTemplates Templates { get; } = new UnityProjectTemplates();
    public override ProjectCheckouts Checkouts { get; }
    public override IProjectMounts Mounts { get; }
    public override string Name => "Unity";
    public override ProjectLayout Layout(string project) => new UnityProjectLayout(project);
    public override ProjectPackageMap PackageMap(string project) => new UnityPackageMap(Layout(project), Manifest);
    public override IProjectManifest Manifest { get; } = new UnityProjectManifest();
    public override string ManifestRelativePath => "Packages/manifest.json";
    public override ProjectContributionRules Contributions { get; } = new UnityContributionRules();
    public override IReadOnlyList<ProjectStorageFolder> StorageFolders { get; } =
    [
        new(StorageArea.Library, "Library", Cleanable: true, RequiresEditorClosed: true),
        new(StorageArea.PackageCache, "Library/PackageCache"),
        new(StorageArea.Temp, "Temp", Cleanable: true, RequiresEditorClosed: true),
        new(StorageArea.Logs, "Logs", Cleanable: true, KeepFolder: true),
        new(StorageArea.Obj, "obj")
    ];

    public override bool IsLegacyPartialRoot(string path) =>
        File.Exists(Path.Combine(Layout(path).Packages, "manifest.json"));

    public override bool IsRoot(string path)
    {
        if (!Directory.Exists(path)) return false;
        if (!Directory.Exists(Path.Combine(path, "Assets"))) return false;
        if (!Directory.Exists(Path.Combine(path, "ProjectSettings"))) return false;
        if (!File.Exists(Path.Combine(path, "ProjectSettings", "ProjectVersion.txt"))) return false;
        return true;
    }

    public override string ExplainMissingRoot(string path)
    {
        return !Directory.Exists(Path.Combine(path, "Assets"))
            ? "Not a Unity project: missing Assets folder."
            : !Directory.Exists(Path.Combine(path, "ProjectSettings"))
            ? "Not a Unity project: missing ProjectSettings folder."
            : !File.Exists(Path.Combine(path, "ProjectSettings", "ProjectVersion.txt"))
            ? "Not a Unity project: missing ProjectSettings/ProjectVersion.txt."
            : "Not a Unity project.";
    }

    public override bool IsEditorOpen(string path)
    {
        var lockFile = Path.Combine(path, "Temp", "UnityLockfile");
        if (!File.Exists(lockFile)) return false;
        if (!OperatingSystem.IsWindows()) return UnityOpenProbe.IsOpen(path);
        try
        {
            using var probe = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static string? ParseEditorVersion(string? projectVersionText)
    {
        if (string.IsNullOrEmpty(projectVersionText))
        {
            return null;
        }
        foreach (var line in projectVersionText.Split('\n'))
        {
            if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
            {
                var version = line["m_EditorVersion:".Length..].Trim();
                return version.Length == 0 ? null : version;
            }
        }
        return null;
    }

    public override string ReadVersion(string path)
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(path, "ProjectSettings", "ProjectVersion.txt")))
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal)) return line["m_EditorVersion:".Length..].Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Reading the Unity version of {path}", ex); }
        return "unknown";
    }
}
