using System.Text.Json;
using BasisPM.Core.Models;
using static BasisPM.Core.Services.BpmService;

namespace BasisPM.Core.Services;

public sealed record BpmPackageInfo(string Id, string Folder, string? Version, IReadOnlyDictionary<string, string> Needs, IReadOnlyDictionary<string, string> GitNeeds)
{
    public IReadOnlyDictionary<string, string> EditorNeeds { get; init; } = new Dictionary<string, string>();
    public IReadOnlySet<string> AssemblyNeeds { get; init; } = new HashSet<string>();
    public IReadOnlyList<string> BuildFolders { get; init; } = [];
    public IReadOnlyList<string> BuildFiles { get; init; } = [];
    public string? GitSource { get; init; }
    public IReadOnlyList<string> Replaces { get; init; } = Array.Empty<string>();
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
}

/// <summary>Read a package catalog without checking out Git blobs or executing package build logic.</summary>
internal sealed class BpmPackageIndex(ProjectPackageRules rules)
{
    public IReadOnlySet<string> EmbeddedIds(ProjectLayout layout) =>
        FromDisk(layout.Root, layout.PackagesRelative, false).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyDictionary<string, BpmPackageInfo>> FromGitAsync(GitService git, string repo, string commit, string packagesFolder, CancellationToken ct)
    {
        var index = new Dictionary<string, BpmPackageInfo>(StringComparer.OrdinalIgnoreCase);
        var names = await git.ListTreeNamesAsync(repo, $"{commit}:{packagesFolder}", ct).ConfigureAwait(false) ?? Array.Empty<string>();
        var blobs = await git.ListTreeBlobsAsync(repo, $"{commit}:{packagesFolder}", ct).ConfigureAwait(false);
        var buildFiles = blobs is null ? new List<KeyValuePair<string, string>>() : blobs.Where(b => rules.IsBuildFile(b.Key)).ToList();
        if (blobs is not null)
            await git.PrefetchBlobsAsync(repo, blobs.Where(b => b.Key == rules.ManifestFile || b.Key.Count(c => c == '/') == 1 && b.Key.EndsWith("/package.json", StringComparison.Ordinal)).Concat(buildFiles).Select(b => b.Value.Split(' ')[^1]).ToList(), ct).ConfigureAwait(false);
        var packageBlobs = (blobs ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>()).Where(b => b.Key.Count(c => c == '/') == 1 && b.Key.EndsWith("/package.json", StringComparison.Ordinal))
            .ToDictionary(b => b.Key, b => b.Value.Split(' ')[^1], StringComparer.Ordinal);
        IReadOnlyDictionary<string, string> packageTexts = packageBlobs.Count > 0
            ? await git.ReadBlobsAsync(repo, packageBlobs.Values.Distinct(StringComparer.Ordinal).ToList(), ct).ConfigureAwait(false)
            : new Dictionary<string, string>();
        foreach (var name in names)
        {
            var folder = ProjectLayout.Join(packagesFolder, name);
            var text = packageBlobs.TryGetValue(name + "/package.json", out var blob) && packageTexts.TryGetValue(blob, out var read)
                ? read
                : await git.ShowFileAsync(repo, commit, folder + "/package.json", ct).ConfigureAwait(false);
            if (text is not null && ParsePackage(text, null, folder) is { } info) index.TryAdd(info.Id, info);
        }
        if (rules.ManifestFile is { } manifestFile)
        {
            var text = await git.ShowFileAsync(repo, commit, ProjectLayout.Join(packagesFolder, manifestFile), ct).ConfigureAwait(false);
            rules.IndexManifest(index, text, packagesFolder, names.ToHashSet(StringComparer.Ordinal));
        }
        var parent = ParentFolder(packagesFolder);
        AddManifestSources(index, await git.ShowFileAsync(repo, commit, ProjectLayout.Join(parent, BpmStore.ManifestFileName), ct).ConfigureAwait(false));
        var presets = ProjectLayout.Join(parent, PresetsFolderName);
        foreach (var preset in (await git.ListTreeNamesAsync(repo, $"{commit}:{presets}", ct).ConfigureAwait(false) ?? Array.Empty<string>()).Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            AddManifestSources(index, await git.ShowFileAsync(repo, commit, presets + "/" + preset, ct).ConfigureAwait(false));
        }
        if (buildFiles.Count > 0)
        {
            var texts = await git.ReadBlobsAsync(repo, buildFiles.Select(b => b.Value.Split(' ')[^1]).ToList(), ct).ConfigureAwait(false);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, blob) in buildFiles)
            {
                if (texts.TryGetValue(blob.Split(' ')[^1], out var text)) files[path] = text;
            }
            rules.IndexBuildFiles(index, packagesFolder, files, names);
        }
        return index;
    }

    public IReadOnlyDictionary<string, BpmPackageInfo> FromDisk(string checkoutFolder, string packagesFolder, bool manifestSources = true)
    {
        var index = new Dictionary<string, BpmPackageInfo>(StringComparer.OrdinalIgnoreCase);
        var root = Path.Combine(checkoutFolder, packagesFolder.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(root)) return index;
        var buildFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var walk = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System };
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                var relative = Path.GetFileName(file);
                if (rules.IsBuildFile(relative)) buildFiles[relative] = File.ReadAllText(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading shared build inputs in {root}", ex);
        }
        var directories = Directory.GetDirectories(root);
        foreach (var dir in directories)
        {
            if (ReadPackage(Path.Combine(dir, "package.json"), null, ProjectLayout.Join(packagesFolder, Path.GetFileName(dir))) is not { } info) continue;
            index.TryAdd(info.Id, info);
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, rules.BuildFilePattern, walk))
                {
                    var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (rules.IsBuildFile(relative)) buildFiles[relative] = File.ReadAllText(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Reading build inputs in {dir}", ex);
            }
        }
        if (rules.ManifestFile is { } manifestFile)
        {
            var manifest = Path.Combine(root, manifestFile);
            if (File.Exists(manifest))
                rules.IndexManifest(index, File.ReadAllText(manifest), packagesFolder,
                    Directory.EnumerateFiles(root).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.Ordinal));
        }
        if (manifestSources)
        {
            var parent = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar))!;
            var bpmManifest = Path.Combine(parent, BpmStore.ManifestFileName);
            AddManifestSources(index, File.Exists(bpmManifest) ? File.ReadAllText(bpmManifest) : null);
            foreach (var preset in PresetFiles(Path.Combine(parent, PresetsFolderName)))
            {
                AddManifestSources(index, File.ReadAllText(preset));
            }
        }
        if (buildFiles.Count > 0)
            rules.IndexBuildFiles(index, packagesFolder, buildFiles, directories.Select(d => Path.GetFileName(d)).ToList());
        return index;
    }

    private static string ParentFolder(string folder)
    {
        var slash = folder.LastIndexOf('/');
        return slash < 0 ? "" : folder[..slash];
    }

    /// <summary>Adds the git packages a checkout's own bpm-manifest.json or bpm-presets list, so packages that moved out of the
    /// checkout into their own repositories still resolve for projects that take them from the checkout.</summary>
    private static void AddManifestSources(Dictionary<string, BpmPackageInfo> index, string? manifestText)
    {
        if (string.IsNullOrWhiteSpace(manifestText))
        {
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(manifestText.TrimStart('\uFEFF'), BpmStore.JsonRead);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("packages", out var packages))
            {
                return;
            }
            IEnumerable<(string? Id, JsonElement Entry)> entries = packages.ValueKind switch
            {
                JsonValueKind.Object => packages.EnumerateObject().Select(p => ((string?)p.Name, p.Value)),
                JsonValueKind.Array => packages.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
                    .Select(e => (e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null, e)),
                _ => Enumerable.Empty<(string?, JsonElement)>(),
            };
            foreach (var (id, entry) in entries)
            {
                if (id is null || index.ContainsKey(id) || !BasisDevStore.IsValidId(id) || entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                if (entry.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.String && string.Equals(enabled.GetString()?.Trim(), "no", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!entry.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() is not { } value || BpmVersion.Parse(value) is not { Kind: BpmVersionKind.Git })
                {
                    continue;
                }
                index[id] = new BpmPackageInfo(id, "", null, new Dictionary<string, string>(), new Dictionary<string, string>()) { GitSource = value.Trim() };
            }
        }
        catch (JsonException) { }
    }

    public static BpmPackageInfo? ReadPackage(string packageJson, string? expectedId, string folder)
    {
        try { return File.Exists(packageJson) ? ParsePackage(File.ReadAllText(packageJson), expectedId, folder) : null; }
        catch (IOException) { return null; }
    }

    public static BpmPackageInfo? ParsePackage(string text, string? expectedId, string folder)
    {
        try
        {
            using var document = JsonDocument.Parse(text.TrimStart('﻿'), BpmStore.JsonRead);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var id = root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : expectedId;
            if (string.IsNullOrWhiteSpace(id)) return null;
            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var needs = Map(root, "bpmDependencies") ?? Map(root, "vpmDependencies") ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var git = Map(root, "gitDependencies") ?? new Dictionary<string, string>(StringComparer.Ordinal);
            return new BpmPackageInfo(id, folder, version, needs, git)
            {
                EditorNeeds = Map(root, "dependencies") ?? new Dictionary<string, string>(StringComparer.Ordinal),
                DisplayName = Text(root, "displayName"),
                Description = Text(root, "description"),
                Replaces = List(root, "legacyPackages"),
            };
        }
        catch (JsonException) { return null; }

        static string? Text(JsonElement root, string key) =>
            root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

        static IReadOnlyList<string> List(JsonElement root, string key) =>
            root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToList()
                : Array.Empty<string>();

        static Dictionary<string, string>? Map(JsonElement root, string key)
        {
            if (!root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Object) return null;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.String && BasisDevStore.IsValidId(p.Name)) map[p.Name] = p.Value.GetString() ?? "";
            return map;
        }
    }
}
