using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public static class BasisDevStore
{
    public const string FolderName = ".basisdev";
    public const string SidecarExtension = ".json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ToolName { get; } = "BasisPM " + (typeof(BasisDevStore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0");

    public static string Root(string projectPath) => Root(ProjectLayout.For(projectPath));
    public static string Root(ProjectLayout layout) => layout.Workspace;

    public static string CloneFolder(string projectPath, string packageId) => CloneFolder(ProjectLayout.For(projectPath), packageId);
    public static string CloneFolder(ProjectLayout layout, string packageId) => layout.Clone(packageId);

    public static string SidecarPath(string projectPath, string packageId) => SidecarPath(ProjectLayout.For(projectPath), packageId);
    public static string SidecarPath(ProjectLayout layout, string packageId) => Path.Combine(layout.Metadata, packageId + SidecarExtension);

    public static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 214 && id[0] != '.' && id.Trim() == id
        && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && id.IndexOfAny(new[] { '/', '\\', ':' }) < 0;

    public static BasisDevSidecar? Read(string projectPath, string packageId)
        => Read(ProjectLayout.For(projectPath), packageId);

    public static BasisDevSidecar? Read(ProjectLayout layout, string packageId)
    {
        if (!IsValidId(packageId)) return null;
        var path = SidecarPath(layout, packageId);
        return File.Exists(path) ? Load(path, packageId) : null;
    }

    public static IReadOnlyList<BasisDevSidecar> List(string projectPath)
        => List(ProjectLayout.For(projectPath));

    public static IReadOnlyList<BasisDevSidecar> List(ProjectLayout layout)
    {
        var result = new List<BasisDevSidecar>();
        var root = layout.Metadata;
        if (!Directory.Exists(root)) return result;
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*" + SidecarExtension, SearchOption.TopDirectoryOnly))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (IsValidId(id) && Load(path, id) is { } sidecar) result.Add(sidecar);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Listing workspace sidecars in {root}", ex); }
        result.Sort((a, b) => string.Compare(a.Package, b.Package, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public static IReadOnlyDictionary<string, string> ListClones(string projectPath)
        => ListClones(ProjectLayout.For(projectPath));

    public static IReadOnlyDictionary<string, string> ListClones(ProjectLayout layout)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var root = Root(layout);
        if (!Directory.Exists(root)) return result;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(folder);
                if (IsValidId(name) && MountService.IsWorkingClone(folder)) result[name] = folder;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Listing workspace clones in {root}", ex); }
        return result;
    }

    public static void Write(string projectPath, BasisDevSidecar sidecar)
        => Write(ProjectLayout.For(projectPath), sidecar);

    public static void Write(ProjectLayout layout, BasisDevSidecar sidecar)
    {
        if (!IsValidId(sidecar.Package)) throw new ArgumentException($"\"{sidecar.Package}\" can't be used as a workspace sidecar name.");
        if (ResolveFolder(layout, sidecar.Folder) is null) throw new ArgumentException($"\"{sidecar.Folder}\" isn't a folder inside the project's {layout.PackagesRelative} or {layout.WorkspaceName} folder.");
        sidecar.Format = BasisDevSidecar.CurrentFormat;
        AtomicFile.WriteAllText(SidecarPath(layout, sidecar.Package), JsonSerializer.Serialize(sidecar, Json) + "\n");
    }

    public static bool Delete(string projectPath, string packageId)
        => Delete(ProjectLayout.For(projectPath), packageId);

    public static bool Delete(ProjectLayout layout, string packageId)
    {
        if (!IsValidId(packageId)) return false;
        var path = SidecarPath(layout, packageId);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public static string RelativeFolder(string projectPath, string folder) =>
        Path.GetRelativePath(Path.GetFullPath(projectPath), Path.GetFullPath(folder)).Replace('\\', '/').TrimEnd('/');

    public static string? ResolveFolder(string projectPath, string? relativeFolder)
        => ResolveFolder(ProjectLayout.For(projectPath), relativeFolder);

    public static string? ResolveFolder(ProjectLayout layout, string? relativeFolder)
    {
        if (string.IsNullOrWhiteSpace(relativeFolder) || relativeFolder.Contains(':') || Path.IsPathRooted(relativeFolder) || relativeFolder.StartsWith('/')) return null;
        var parts = relativeFolder.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Any(p => p == ".") || !IsValidId(parts[^1])) return null;
        var project = Path.GetFullPath(layout.Root);
        var full = Path.GetFullPath(Path.Combine(project, Path.Combine(parts)));
        var parent = Path.GetDirectoryName(full);
        return SamePath(parent, layout.Packages) || SamePath(parent, Root(layout)) ? full : null;
    }

    public static string? ResolveFolder(string projectPath, BasisDevSidecar sidecar) => ResolveFolder(projectPath, sidecar.Folder);

    public static bool IsCloneFolder(string projectPath, string? folder)
        => IsCloneFolder(ProjectLayout.For(projectPath), folder);

    public static bool IsCloneFolder(ProjectLayout layout, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return SamePath(Path.GetDirectoryName(full), Root(layout)) && IsValidId(Path.GetFileName(full));
    }

    internal static bool SamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static string ManifestLine(string projectPath, string packageRoot) =>
        ManifestLine(ProjectLayout.For(projectPath), packageRoot);

    public static string ManifestLine(ProjectLayout layout, string packageRoot) => layout.ManifestLine(packageRoot);

    public static string? PackageRoot(string cloneFolder, string? subPath)
    {
        if (!GitUrlPolicy.IsSafeSubPath(subPath)) return null;
        var root = string.IsNullOrEmpty(subPath) ? cloneFolder : Path.Combine(cloneFolder, subPath.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(Path.Combine(root, "package.json")) ? root : null;
    }

    private static BasisDevSidecar? Load(string path, string packageId)
    {
        try
        {
            var sidecar = JsonSerializer.Deserialize<BasisDevSidecar>(File.ReadAllText(path), Json);
            if (sidecar is null) return null;
            if (string.IsNullOrWhiteSpace(sidecar.Package)) sidecar.Package = packageId;
            if (!string.Equals(sidecar.Package, packageId, StringComparison.OrdinalIgnoreCase))
            {
                DiagnosticLog.Write($"Reading workspace sidecar {path}", new InvalidDataException($"It describes {sidecar.Package}, not {packageId}."));
                return null;
            }
            sidecar.Upstream ??= new BasisDevUpstream();
            sidecar.Manifest ??= new BasisDevManifestLine();
            return sidecar;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading workspace sidecar {path}", ex);
            if (ex is JsonException) AtomicFile.KeepUnreadableCopy(path);
            return null;
        }
    }
}
