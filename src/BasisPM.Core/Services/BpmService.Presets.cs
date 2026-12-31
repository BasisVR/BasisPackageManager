using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public enum BpmPresetSource { Project, Basis, Registry, File }

/// <summary>A preset found for a reference in bpm-manifest.json. <see cref="Folder"/> is where its file: paths start, or null for a registry list.</summary>
public sealed record BpmPreset(string Reference, PackageList List, BpmPresetSource Source, string? Folder, string? FilePath)
{
    public string Id => string.IsNullOrWhiteSpace(List.Id) ? Reference : List.Id.Trim();
    public string Name => string.IsNullOrWhiteSpace(List.Name) ? Id : List.Name.Trim();
}

public sealed record BpmPresetPackage(string Id, string Version, string Preset);

public sealed record BpmPresetExpansion(IReadOnlyDictionary<string, BpmPresetPackage> Packages, IReadOnlyList<BpmIssue> Issues, IReadOnlyList<BpmPreset> Presets);

public sealed partial class BpmService
{
    public const string PresetsFolderName = "bpm-presets";
    public const string BasisLabsPreset = "basis-labs";

    private static readonly JsonSerializerOptions PresetJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Loads the registry's package lists when a preset id isn't found on disk. Left null, the default registry is used.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<PackageList>?>>? PackageLists { get; init; }

    private IReadOnlyList<PackageList>? _registryLists;

    /// <summary>Loads the registry's catalog when a lock needs it and the caller passed none. Left null, the default registry is used.</summary>
    public Func<CancellationToken, Task<Catalog?>>? Catalogs { get; init; }

    private Catalog? _registryCatalog;

    /// <summary>Loads the registry's lts.json. Left null, the default registry is used.</summary>
    public Func<CancellationToken, Task<IReadOnlyDictionary<string, LtsRelease>?>>? LtsReleases { get; init; }

    /// <summary>The long-term-support branch the project's Basis checkout follows, or null when it follows another branch or a commit.</summary>
    public static string? LtsBranch(BpmManifest manifest) =>
        DefaultCheckout(manifest) is { } name && manifest.Checkouts?.GetValueOrDefault(name) is { } checkout
            && BasisChannels.Classify(checkout.Branch) == BasisChannel.LongTermSupport ? checkout.Branch!.Trim() : null;

    // A project whose Basis checkout follows a long-term-support branch takes each preset package at the version lts.json records as
    // known good for that branch, or at a newer release that lists the branch under basis.lts in its package.json. Packages the
    // project lists itself keep their own version; presets that list git URLs or local folders are left as they are.
    private async Task<IReadOnlyDictionary<string, BpmPresetPackage>> HoldToLtsAsync(BpmManifest manifest, IReadOnlyDictionary<string, BpmPresetPackage> packages,
        Catalog? catalog, List<string> done, List<BpmIssue> issues, CancellationToken ct)
    {
        if (packages.Count == 0 || LtsBranch(manifest) is not { } branch)
        {
            return packages;
        }
        var releases = LtsReleases is not null ? await LtsReleases(ct).ConfigureAwait(false) : await new LtsService().TryLoadAsync(null, ct).ConfigureAwait(false);
        if (releases is null)
        {
            issues.Add(new BpmIssue(BpmIssueLevel.Warning, branch, $"The registry's {LtsService.FileName} couldn't be read, so preset packages use the versions their presets list instead of the ones known good for {branch}."));
            return packages;
        }
        if (LtsService.Find(releases, branch) is not { } release)
        {
            return packages;
        }
        var (held, count, fixes) = HoldToLts(packages, branch, release, catalog);
        if (count > 0)
        {
            done.Add($"{branch} holds {count} preset package(s) at the versions known good for it" + (fixes.Count > 0 ? $", with LTS fixes {string.Join(", ", fixes)}." : "."));
        }
        return held;
    }

    /// <summary>Puts each registry-versioned preset package at the version <paramref name="release"/> records for <paramref name="branch"/>,
    /// or at a newer release that lists the branch under basis.lts. Returns the packages, how many were held and the LTS fixes taken.</summary>
    public static (IReadOnlyDictionary<string, BpmPresetPackage> Packages, int Held, IReadOnlyList<string> Fixes) HoldToLts(
        IReadOnlyDictionary<string, BpmPresetPackage> packages, string branch, LtsRelease release, Catalog? catalog)
    {
        var held = new Dictionary<string, BpmPresetPackage>(packages, StringComparer.OrdinalIgnoreCase);
        var count = 0;
        var fixes = new List<string>();
        foreach (var (id, package) in packages)
        {
            if (BpmVersion.Parse(package.Version).Kind != BpmVersionKind.Registry)
            {
                continue;
            }
            if (LtsService.KnownGood(release, branch, id, catalog?.Packages.GetValueOrDefault(id)) is not { } version)
            {
                continue;
            }
            held[id] = package with { Version = version };
            count++;
            if (!string.Equals(version, release.Packages[id].Trim(), StringComparison.Ordinal))
            {
                fixes.Add($"{id} {version}");
            }
        }
        return (held, count, fixes);
    }

    public static bool IsPresetFile(string reference) =>
        reference.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || reference.Contains('/') || reference.Contains('\\');

    public static bool IsPresetId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 100 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !id.StartsWith('.');

    /// <summary>How <paramref name="reference"/> is written in bpm-manifest.json: an id as it is, a file relative to the project with forward slashes.</summary>
    public static string PresetReference(string projectPath, string reference)
    {
        var trimmed = reference.Trim();
        if (!IsPresetFile(trimmed))
        {
            return trimmed;
        }
        var project = Path.GetFullPath(projectPath);
        var full = Path.GetFullPath(Path.Combine(project, trimmed));
        var relative = Path.GetRelativePath(project, full);
        return (Path.IsPathRooted(relative) ? full : relative).Replace('\\', '/');
    }

    /// <summary>A preset's version as the project sees it: a file: path is moved from the preset's folder to the project's.
    /// Null when the preset has no folder, such as a registry list, so a file: path in it can't mean anything.</summary>
    public static string? RebaseVersion(string version, string? presetFolder, string projectPath)
    {
        var parsed = BpmVersion.Parse(version);
        if (parsed.Kind != BpmVersionKind.File)
        {
            return version.Trim();
        }
        if (presetFolder is null)
        {
            return null;
        }
        if (Path.IsPathRooted(parsed.Value))
        {
            return "file:" + parsed.Value.Replace('\\', '/');
        }
        var full = Path.GetFullPath(Path.Combine(presetFolder, parsed.Value));
        var relative = Path.GetRelativePath(Path.GetFullPath(projectPath), full);
        return "file:" + (Path.IsPathRooted(relative) ? full : relative).Replace('\\', '/');
    }

    /// <summary>Every preset the project can use: the project's bpm-presets folder, then the default checkout's, then the registry's
    /// package lists marked as presets. Basis Labs comes first; an id found twice keeps the first.</summary>
    public async Task<IReadOnlyList<BpmPreset>> ListPresetsAsync(string projectPath, bool registry = true, CancellationToken ct = default)
    {
        var layout = _projects.Layout(projectPath);
        var found = new List<BpmPreset>();
        BpmManifest manifest;
        BpmLock locked;
        try
        {
            (manifest, locked) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout));
        }
        catch (InvalidDataException)
        {
            (manifest, locked) = (new BpmManifest(), new BpmLock());
        }
        foreach (var file in PresetFiles(Path.Combine(projectPath, PresetsFolderName)))
        {
            if (ReadPresetFile(file, projectPath, BpmPresetSource.Project) is { } preset)
            {
                found.Add(preset);
            }
        }
        found.AddRange(await BasisPresetsAsync(layout, manifest, locked, null, ct).ConfigureAwait(false));
        if (registry && await RegistryListsAsync(ct).ConfigureAwait(false) is { } lists)
        {
            found.AddRange(lists.Where(l => l is not null && l.Preset && IsPresetId(l.Id?.Trim())).Select(l => new BpmPreset(l.Id.Trim(), l, BpmPresetSource.Registry, null, null)));
        }
        return found.DistinctBy(p => p.Reference, StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => string.Equals(p.Reference, BasisLabsPreset, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(p => p.Source)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Finds the preset <paramref name="reference"/> names: a file relative to the project, or an id looked up in the project's
    /// bpm-presets folder, the default checkout's bpm-presets folder, then the registry's package lists.</summary>
    public async Task<(BpmPreset? Preset, string? Problem)> FindPresetAsync(string projectPath, BpmManifest manifest, BpmLock? locked, string reference, bool registry = true, CancellationToken ct = default)
    {
        return await FindPresetAsync(_projects.Layout(projectPath), manifest, locked, reference, registry, ct).ConfigureAwait(false);
    }

    private async Task<(BpmPreset? Preset, string? Problem)> FindPresetAsync(ProjectLayout layout, BpmManifest manifest, BpmLock? locked, string reference, bool registry, CancellationToken ct)
    {
        var projectPath = layout.Root;
        var trimmed = reference.Trim();
        if (IsPresetFile(trimmed))
        {
            var path = Path.GetFullPath(Path.Combine(projectPath, trimmed));
            if (!File.Exists(path))
            {
                return (null, $"Preset {trimmed} points at {path}, which doesn't exist.");
            }
            try
            {
                return (ReadPreset(File.ReadAllText(path), trimmed, BpmPresetSource.File, Path.GetDirectoryName(path), path), null);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return (null, $"Preset {trimmed} couldn't be read: {ex.Message}");
            }
        }
        if (!IsPresetId(trimmed))
        {
            return (null, $"\"{trimmed}\" isn't a preset id or a .json file.");
        }
        var local = Path.Combine(projectPath, PresetsFolderName, trimmed + ".json");
        if (File.Exists(local))
        {
            try
            {
                return (ReadPreset(File.ReadAllText(local), trimmed, BpmPresetSource.Project, Path.GetDirectoryName(local), local), null);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return (null, $"Preset {trimmed} in {PresetsFolderName} couldn't be read: {ex.Message}");
            }
        }
        if ((await BasisPresetsAsync(layout, manifest, locked ?? new BpmLock(), trimmed, ct).ConfigureAwait(false)).FirstOrDefault() is { } fromBasis)
        {
            return (fromBasis, null);
        }
        if (!registry)
        {
            return (null, null);
        }
        var lists = await RegistryListsAsync(ct).ConfigureAwait(false);
        if (lists is null)
        {
            return (null, $"Preset {trimmed} isn't in {PresetsFolderName}, and the package registry couldn't be reached to look for it.");
        }
        if (lists.FirstOrDefault(l => string.Equals(l.Id?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)) is { } list)
        {
            return (new BpmPreset(trimmed, list, BpmPresetSource.Registry, null, null), null);
        }
        return (null, $"There's no preset {trimmed} in {PresetsFolderName}, in the Basis checkout or in the package registry.");
    }

    /// <summary>The packages the manifest's presets add, with file: paths moved to the project. A package the manifest lists itself is left
    /// out, so its own version and enabled win; an entry with no version only turns the preset's package on or off. When two presets list
    /// one package, the first in the list wins. With <paramref name="registry"/> off, presets only the registry has are skipped quietly.</summary>
    public async Task<BpmPresetExpansion> ExpandPresetsAsync(string projectPath, BpmManifest manifest, BpmLock? locked, bool registry = true, CancellationToken ct = default)
        => await ExpandPresetsAsync(_projects.Layout(projectPath), manifest, locked, registry, ct).ConfigureAwait(false);

    private async Task<BpmPresetExpansion> ExpandPresetsAsync(ProjectLayout layout, BpmManifest manifest, BpmLock? locked, bool registry, CancellationToken ct)
    {
        var projectPath = layout.Root;
        var packages = new Dictionary<string, BpmPresetPackage>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<BpmIssue>();
        var presets = new List<BpmPreset>();
        var listed = manifest.Packages.Where(p => !(p.Value.IsEnabled && string.IsNullOrWhiteSpace(p.Value.Version))).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in (manifest.Presets ?? new List<string>()).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var (preset, problem) = await FindPresetAsync(layout, manifest, locked, reference, registry, ct).ConfigureAwait(false);
            if (preset is null)
            {
                if (problem is not null)
                {
                    issues.Add(new(BpmIssueLevel.Error, reference, problem));
                }
                continue;
            }
            presets.Add(preset);
            foreach (var entry in preset.List.Packages.Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Id)))
            {
                var id = entry.Id.Trim();
                if (!BasisDevStore.IsValidId(id))
                {
                    issues.Add(new(BpmIssueLevel.Error, id, $"Preset {reference} lists \"{id}\", which isn't a valid package name."));
                    continue;
                }
                if (listed.Contains(id))
                {
                    continue;
                }
                if ((Blank(entry.Version) ?? Blank(entry.GitUrl)) is not { } wanted)
                {
                    issues.Add(new(BpmIssueLevel.Warning, id, $"Preset {reference} lists {id} without a version, so it was left out."));
                    continue;
                }
                if (RebaseVersion(wanted, preset.Folder, projectPath) is not { } version)
                {
                    issues.Add(new(BpmIssueLevel.Error, id, $"Preset {reference} comes from the registry, so {id} can't be the local folder {wanted}."));
                    continue;
                }
                if (packages.TryGetValue(id, out var earlier))
                {
                    if (!string.Equals(earlier.Version, version, StringComparison.Ordinal))
                    {
                        issues.Add(new(BpmIssueLevel.Warning, id, $"Presets {earlier.Preset} and {reference} both list {id}, at {earlier.Version} and {version}. {earlier.Preset} comes first in {BpmStore.ManifestFileName}, so its version is used."));
                    }
                    continue;
                }
                packages[id] = new BpmPresetPackage(id, version, reference);
            }
        }
        return new BpmPresetExpansion(packages, issues, presets);
    }

    /// <summary>Adds a preset to bpm-manifest.json after checking it can be found. Lock, restore and mount afterwards.</summary>
    public async Task<BpmResult> AddPresetAsync(string projectPath, string reference, CancellationToken ct = default)
    {
        var layout = _projects.Layout(projectPath);
        var done = new List<string>();
        BpmResult Fail(string message) => new(false, new[] { new BpmIssue(BpmIssueLevel.Error, reference, message) }, done);
        if (!BpmStore.Exists(layout))
        {
            return Fail($"{projectPath} has no {BpmStore.ManifestFileName}. Set the project up first.");
        }
        var written = PresetReference(projectPath, reference);
        BpmManifest manifest;
        BpmLock locked;
        try
        {
            (manifest, locked) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout));
        }
        catch (InvalidDataException ex)
        {
            return Fail(ex.Message);
        }
        if (FindPresetEntry(projectPath, manifest, written) is { } existing)
        {
            return new BpmResult(true, Array.Empty<BpmIssue>(), new[] { $"{BpmStore.ManifestFileName} already uses preset {existing}." });
        }
        var (preset, problem) = await FindPresetAsync(layout, manifest, locked, written, true, ct).ConfigureAwait(false);
        if (preset is null)
        {
            return Fail(problem ?? $"There's no preset {written}.");
        }
        BpmStore.Update(layout, (m, _) => (m.Presets ??= new List<string>()).Add(written));
        var count = preset.List.Packages.Count(p => p is not null && !string.IsNullOrWhiteSpace(p.Id));
        var own = preset.List.Packages.Count(p => p is not null && manifest.Packages.ContainsKey(p.Id?.Trim() ?? ""));
        done.Add($"Added preset {preset.Name} ({count} package(s)) to {BpmStore.ManifestFileName}." + (own > 0 ? $" {own} of them {BpmStore.ManifestFileName} already lists, and those entries win." : ""));
        return new BpmResult(true, Array.Empty<BpmIssue>(), done);
    }

    /// <summary>Takes a preset out of bpm-manifest.json. Lock and mount afterwards, which unmounts the packages only it brought in.</summary>
    public static BpmResult RemovePreset(string projectPath, string reference)
        => RemovePreset(ProjectLayout.For(projectPath), reference);

    public BpmResult RemovePresetForEngine(string projectPath, string reference) => RemovePreset(_projects.Layout(projectPath), reference);

    private static BpmResult RemovePreset(ProjectLayout layout, string reference)
    {
        var projectPath = layout.Root;
        BpmManifest manifest;
        try
        {
            manifest = BpmStore.ReadManifest(layout);
        }
        catch (InvalidDataException ex)
        {
            return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, BpmStore.ManifestFileName, ex.Message) }, Array.Empty<string>());
        }
        if (FindPresetEntry(projectPath, manifest, PresetReference(projectPath, reference)) is not { } existing)
        {
            var inUse = manifest.Presets is { Count: > 0 } presets ? $" It uses {string.Join(", ", presets)}." : " It uses no presets.";
            return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, reference, $"{BpmStore.ManifestFileName} doesn't use preset {reference.Trim()}.{inUse}") }, Array.Empty<string>());
        }
        BpmStore.Update(layout, (m, _) => m.Presets?.RemoveAll(p => string.Equals(p.Trim(), existing, StringComparison.OrdinalIgnoreCase)));
        return new BpmResult(true, Array.Empty<BpmIssue>(), new[] { $"Removed preset {existing} from {BpmStore.ManifestFileName}." });
    }

    /// <summary>The entry in the manifest's presets that <paramref name="written"/> means: the same text, the same file, or a file named after the id.</summary>
    public static string? FindPresetEntry(string projectPath, BpmManifest manifest, string written)
    {
        foreach (var entry in manifest.Presets ?? new List<string>())
        {
            var trimmed = entry.Trim();
            if (string.Equals(trimmed, written, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            if (IsPresetFile(trimmed) && IsPresetFile(written) && BasisDevStore.SamePath(Path.GetFullPath(Path.Combine(projectPath, trimmed)), Path.GetFullPath(Path.Combine(projectPath, written))))
            {
                return trimmed;
            }
            if (IsPresetFile(trimmed) && !IsPresetFile(written) && string.Equals(Path.GetFileNameWithoutExtension(trimmed), written, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }
        return null;
    }

    private async Task<IReadOnlyList<PackageList>?> RegistryListsAsync(CancellationToken ct)
    {
        if (_registryLists is { } loaded)
        {
            return loaded;
        }
        try
        {
            return _registryLists = PackageLists is not null ? await PackageLists(ct).ConfigureAwait(false) : await new PackageListService().TryLoadAsync(null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("Loading the registry's package lists for presets", ex);
            return null;
        }
    }

    private async Task<Catalog?> RegistryCatalogAsync(CancellationToken ct)
    {
        if (_registryCatalog is { } loaded)
        {
            return loaded;
        }
        try
        {
            return _registryCatalog = Catalogs is not null ? await Catalogs(ct).ConfigureAwait(false) : await new CatalogService().TryLoadAsync(CatalogService.DefaultCatalogUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("Loading the registry's catalog for a lock", ex);
            return null;
        }
    }

    // The default checkout's bpm-presets folder, next to its Packages folder. A pinned checkout is sparse, so its presets are read from
    // the bare repository at the locked commit; a working tree or inline checkout from disk.
    private async Task<IReadOnlyList<BpmPreset>> BasisPresetsAsync(string projectPath, BpmManifest manifest, BpmLock locked, string? onlyId, CancellationToken ct) =>
        await BasisPresetsAsync(_projects.Layout(projectPath), manifest, locked, onlyId, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<BpmPreset>> BasisPresetsAsync(ProjectLayout layout, BpmManifest manifest, BpmLock locked, string? onlyId, CancellationToken ct)
    {
        var projectPath = layout.Root;
        var found = new List<BpmPreset>();
        if (DefaultCheckout(manifest) is not { } name || manifest.Checkouts?.GetValueOrDefault(name) is not { } checkout)
        {
            return found;
        }
        var relative = ProjectLayout.Join(checkout.ProjectFolder, PresetsFolderName);
        var folder = Path.Combine(layout.Checkout(name, checkout), relative.Replace('/', Path.DirectorySeparatorChar));
        if (checkout.Kind != BpmHeld.Pinned)
        {
            foreach (var file in PresetFiles(folder).Where(f => onlyId is null || string.Equals(Path.GetFileNameWithoutExtension(f), onlyId, StringComparison.OrdinalIgnoreCase)))
            {
                if (ReadPresetFile(file, projectPath, BpmPresetSource.Basis, onlyId) is { } preset)
                {
                    found.Add(preset);
                }
            }
            return found;
        }
        var bare = layout.BareRepository(name, checkout);
        var commit = locked.Checkouts?.GetValueOrDefault(name)?.Commit ?? Blank(checkout.Commit);
        if (commit is null || !BpmVersion.IsCommitHash(commit) || !Directory.Exists(bare))
        {
            return found;
        }
        var names = await _git.ListTreeNamesAsync(bare, $"{commit}:{relative}", ct).ConfigureAwait(false) ?? Array.Empty<string>();
        foreach (var file in names.Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (onlyId is not null && !string.Equals(id, onlyId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (await _git.ShowFileAsync(bare, commit, relative + "/" + file, ct).ConfigureAwait(false) is not { } text)
            {
                continue;
            }
            try
            {
                found.Add(ReadPreset(text, onlyId ?? id, BpmPresetSource.Basis, folder, null));
            }
            catch (JsonException ex)
            {
                DiagnosticLog.Write($"Reading preset {file} of checkout {name}", ex);
            }
        }
        return found;
    }

    internal static IEnumerable<string> PresetFiles(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json").Where(f => IsPresetId(Path.GetFileNameWithoutExtension(f))).Order(StringComparer.Ordinal) : Enumerable.Empty<string>();

    private static BpmPreset? ReadPresetFile(string file, string projectPath, BpmPresetSource source, string? reference = null)
    {
        try
        {
            return ReadPreset(File.ReadAllText(file), reference ?? Path.GetFileNameWithoutExtension(file), source, Path.GetDirectoryName(file), file);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading preset {file} for {projectPath}", ex);
            return null;
        }
    }

    private static BpmPreset ReadPreset(string text, string reference, BpmPresetSource source, string? folder, string? path)
    {
        var list = JsonSerializer.Deserialize<PackageList>(text, PresetJson) ?? throw new JsonException("The file holds no package list.");
        list.Packages ??= new List<PackageListEntry>();
        list.Packages.RemoveAll(p => p is null);
        return new BpmPreset(reference, list, source, folder, path);
    }
}
