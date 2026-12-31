using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

internal sealed class UnityPackageRules : ProjectPackageRules
{
    public override string BuildFilePattern => "*.asmdef*";
    public override string ManifestFile => "manifest.json";
    public override bool UseRegistry(string id) => !id.StartsWith("com.unity.", StringComparison.OrdinalIgnoreCase);

    // Unity itself supplies registry packages and engine modules. Only infer
    // dependencies from UPM or assembly references that Basis can supply.
    protected override IEnumerable<KeyValuePair<string, string>> ImplicitDependencies(BpmPackageInfo package, PackageSources sources) =>
        package.EditorNeeds.Where(pair => sources.InDefault(pair.Key))
            .Concat(base.ImplicitDependencies(package, sources).Where(pair => sources.InDefault(pair.Key)));

    public override void IndexManifest(Dictionary<string, BpmPackageInfo> index, string? manifestText, string packagesFolder, IReadOnlySet<string> present)
    {
        if (string.IsNullOrWhiteSpace(manifestText)) return;
        try
        {
            using var document = JsonDocument.Parse(manifestText, BpmStore.JsonRead);
            if (!document.RootElement.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Object) return;
            foreach (var p in deps.EnumerateObject())
            {
                if (index.ContainsKey(p.Name) || p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { } value) continue;
                if (BpmVersion.Parse(value) is { Kind: BpmVersionKind.Git })
                {
                    index[p.Name] = new BpmPackageInfo(p.Name, "", null, new Dictionary<string, string>(), new Dictionary<string, string>()) { GitSource = value.Trim() };
                    continue;
                }
                if (!value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !value.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) continue;
                var file = value[5..];
                if (file.Contains('/') || file.Contains(Path.DirectorySeparatorChar) || !present.Contains(file)) continue;
                index[p.Name] = new BpmPackageInfo(p.Name, ProjectLayout.Join(packagesFolder, file), null, new Dictionary<string, string>(), new Dictionary<string, string>());
            }
        }
        catch (JsonException) { }
    }

    public override bool IsBuildFile(string path)
    {
        if (!path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".asmdef.meta", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = path.Split('/');
        return parts.Length > 1 && parts[..^1].All(p => p.Length > 0 && !p.StartsWith('.') && !p.EndsWith('~'));
    }

    private static readonly System.Text.RegularExpressions.Regex MetaGuid = new(@"^guid:\s*([0-9a-fA-F]{32})\s*$", System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>Adds each package's asmdef references to the index as package needs, since Basis packages often reference
    /// assemblies in other packages without listing those packages in package.json. Paths are relative to the packages folder.</summary>
    public override void IndexBuildFiles(Dictionary<string, BpmPackageInfo> index, string packagesFolder, IReadOnlyDictionary<string, string> files, IReadOnlyCollection<string> folders)
    {
        var prefix = packagesFolder.Length == 0 ? "" : packagesFolder + "/";
        var byFolder = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var info in index.Values)
        {
            if (info.Folder.StartsWith(prefix, StringComparison.Ordinal) && info.Folder.Length > prefix.Length) byFolder.TryAdd(info.Folder[prefix.Length..].Split('/')[0], info.Id);
        }
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        var byGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var references = new List<(string Owner, List<string> References)>();
        foreach (var (path, text) in files)
        {
            if (!path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) || !byFolder.TryGetValue(path.Split('/')[0], out var owner)) continue;
            try
            {
                using var document = JsonDocument.Parse(text.TrimStart('\uFEFF'), BpmStore.JsonRead);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } assembly) byName.TryAdd(assembly, owner);
                if (files.TryGetValue(path + ".meta", out var meta) && MetaGuid.Match(meta) is { Success: true } guid) byGuid.TryAdd(guid.Groups[1].Value, owner);
                if (root.TryGetProperty("references", out var refs) && refs.ValueKind == JsonValueKind.Array)
                {
                    references.Add((owner, refs.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!.Trim()).Where(r => r.Length > 0).ToList()));
                }
            }
            catch (JsonException) { }
        }
        var needs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (owner, refs) in references)
        {
            foreach (var reference in refs)
            {
                var target = reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase) ? byGuid.GetValueOrDefault(reference[5..].Trim()) : byName.GetValueOrDefault(reference);
                if (target is null || string.Equals(target, owner, StringComparison.OrdinalIgnoreCase)) continue;
                if (!needs.TryGetValue(owner, out var set)) needs[owner] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(target);
            }
        }
        foreach (var (owner, set) in needs)
        {
            if (index.TryGetValue(owner, out var info)) index[owner] = info with { AssemblyNeeds = set };
        }
    }
}
