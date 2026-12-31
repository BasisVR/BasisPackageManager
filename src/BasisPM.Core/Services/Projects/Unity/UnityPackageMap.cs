using System.Text.Json;
using System.Text.Json.Nodes;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed class UnityPackageMap : ProjectPackageMap
{
    public const string AssetsId = "Assets";
    private readonly string _manifest;
    private readonly string _assets;
    private readonly string _cache;
    private readonly Lazy<Dictionary<string, LockedPackage>?> _locked;
    private string LockPath { get; }
    private sealed record LockedPackage(string? Source, string? Commit);

    internal UnityPackageMap(ProjectLayout layout, IProjectManifest manifest) : base(layout, manifest)
    {
        _manifest = UnityProjectManifest.PathFor(layout.Root);
        _assets = Path.Combine(layout.Root, AssetsId);
        _cache = Path.Combine(layout.Root, "Library", "PackageCache");
        LockPath = layout.Package("packages-lock.json");
        _locked = new(ReadLock);
    }

    public override bool PreferEmbedded => true;
    protected override ProjectPackageRef? ProjectFiles =>
        Directory.Exists(_assets) ? new(AssetsId, Path.GetFullPath(_assets), PackageOrigin.Project) : null;

    public override IReadOnlyList<InventoryRegistryScope> RegistryScopes =>
        (UnityProjectManifest.TryRead(_manifest)?.ScopedRegistries ?? [])
            .SelectMany(registry => (registry.Scopes ?? []).Select(scope =>
                new InventoryRegistryScope(string.IsNullOrEmpty(registry.Name) ? registry.Url : registry.Name, scope))).ToList();

    public override bool HasCache => Directory.Exists(_cache);
    public override IEnumerable<string> LockedIds => _locked.Value?.Keys.AsEnumerable() ?? [];
    public override string? LockedCommit(string id) => _locked.Value?.GetValueOrDefault(id)?.Commit;

    public override (string Folder, string Commit)? CachedPackage(string id)
    {
        if (!HasCache) return null;
        try
        {
            var dir = Directory.EnumerateDirectories(_cache, id + "@*").FirstOrDefault();
            if (dir is null) return null;
            var name = Path.GetFileName(dir);
            return (dir, LockedCommit(id) ?? name[(name.IndexOf('@') + 1)..]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            DiagnosticLog.Write($"Reading cached package {id}", ex);
            return null;
        }
    }

    protected override IEnumerable<ProjectPackageRef> CachedPackages()
    {
        if (!HasCache) yield break;
        foreach (var dir in SafeDirectories(_cache))
        {
            var folder = Path.GetFileName(dir);
            var at = folder.IndexOf('@');
            var id = ReadName(dir) ?? (at > 0 ? folder[..at] : folder);
            if (_locked.Value?.ContainsKey(id) == true || Dependencies.ContainsKey(id))
                yield return new(id, Path.GetFullPath(dir), PackageOrigin.Cache);
        }
    }

    public override IReadOnlyList<string> Unresolved(IReadOnlyList<ProjectPackageRef> found)
    {
        var have = found.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_locked.Value is { } locked)
            return locked.Where(p => p.Value.Source is "registry" or "git" && !have.Contains(p.Key)).Select(p => p.Key).ToList();
        return Dependencies.Where(p => !have.Contains(p.Key) && !p.Value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && !p.Key.StartsWith("com.unity.modules.", StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList();
    }

    private Dictionary<string, LockedPackage>? ReadLock()
    {
        static string? Field(JsonElement entry, string name) => entry.ValueKind == JsonValueKind.Object &&
            entry.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

        if (!File.Exists(LockPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(LockPath), BpmStore.JsonRead);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("dependencies", out var list)
                || list.ValueKind != JsonValueKind.Object) return null;
            var locked = new Dictionary<string, LockedPackage>(StringComparer.OrdinalIgnoreCase);
            foreach (var dep in list.EnumerateObject())
                locked[dep.Name] = new(Field(dep.Value, "source"), Field(dep.Value, "hash"));
            return locked;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading the package sources in {LockPath}", ex);
            return null;
        }
    }

    public override void ForgetLocked(string packageId)
    {
        var path = LockPath;
        try
        {
            if (!File.Exists(path)) return;
            var text = File.ReadAllText(path);
            if (JsonNode.Parse(text) is not JsonObject root || root["dependencies"] is not JsonObject locked) return;
            if (locked.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, packageId, StringComparison.OrdinalIgnoreCase)) is not { } key) return;
            locked.Remove(key);
            var options = new JsonSerializerOptions(LockJson) { NewLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n" };
            File.WriteAllText(path, root.ToJsonString(options) + (text.EndsWith('\n') ? options.NewLine : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { DiagnosticLog.Write($"Removing {packageId} from {path}", ex); }
    }

    private static readonly JsonSerializerOptions LockJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
