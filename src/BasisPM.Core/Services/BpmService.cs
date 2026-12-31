using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public enum BpmIssueLevel { Info, Warning, Error }

public sealed record BpmIssue(BpmIssueLevel Level, string Subject, string Message);

public sealed record BpmCheckoutState(string Name, BpmHeld Held, string Folder, bool Exists, string? Head, string? Branch, string? Locked, int Changes);

public sealed record BpmMountLine(string Id, string? Line, string Source, bool Override)
{
    public string? Preset { get; init; }
}

public sealed record BpmReport(string ProjectPath, string BasisDevRoot, IReadOnlyList<BpmCheckoutState> Checkouts, IReadOnlyList<BpmMountLine> Mounts, IReadOnlyList<BpmIssue> Issues)
{
    public bool HasErrors => Issues.Any(i => i.Level == BpmIssueLevel.Error);
}

public sealed record BpmResult(bool Ok, IReadOnlyList<BpmIssue> Issues, IReadOnlyList<string> Done)
{
    public string Summary => string.Join("\n", Done.Concat(Issues.Select(i => i.Message)));
}

public sealed record BpmCheckoutPackage(string Id, string Checkout, string Folder, string? Version, string? DisplayName, string? Description);

public sealed partial class BpmService
{
    public const string DefaultCheckoutName = "Basis";
    public const string BasisUrl = BasisInstallService.BasisRepoUrl;

    private readonly GitService _git;
    private readonly ProjectService _projects;

    public BpmService(GitService git, ProjectService? projects = null)
    {
        _git = git;
        _projects = projects ?? ProjectService.Default;
    }

    private static BpmPackageIndex PackageIndex(ProjectEngine engine) => new(engine.PackageRules);

    public static string BasisDevRoot(string projectPath) => BasisDevStore.Root(projectPath);

    public static string? DefaultCheckout(BpmManifest manifest)
    {
        if (manifest.Checkouts is not { Count: > 0 } checkouts) return null;
        if (manifest.Settings?.DefaultCheckout is { Length: > 0 } named && checkouts.ContainsKey(named)) return named;
        if (checkouts.ContainsKey(DefaultCheckoutName)) return DefaultCheckoutName;
        return checkouts.Count == 1 ? checkouts.Keys.First() : null;
    }

    public Task<BpmResult> ResolveAsync(string projectPath, Catalog? catalog = null, bool refresh = false, Action<string>? progress = null, CancellationToken ct = default) =>
        ResolveAsync(_projects.Resolve(projectPath), projectPath, catalog, refresh, progress, ct);

    private async Task<BpmResult> ResolveAsync(ProjectEngine engine, string projectPath, Catalog? catalog, bool refresh, Action<string>? progress, CancellationToken ct)
    {
        var layout = engine.Layout(projectPath);
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        BpmManifest manifest;
        BpmLock previous;
        try { (manifest, previous) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout)); }
        catch (InvalidDataException ex) { return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, BpmStore.ManifestFileName, ex.Message) }, done); }

        var locked = new BpmLock { Checkouts = new Dictionary<string, BpmLockCheckout>(StringComparer.Ordinal), Extra = previous.Extra };
        var indexes = new Dictionary<string, IReadOnlyDictionary<string, BpmPackageInfo>>(StringComparer.Ordinal);
        foreach (var (name, checkout) in manifest.Checkouts ?? new Dictionary<string, BpmCheckout>())
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"Reading checkout {name}…");
            var (entry, index, problem) = await ResolveCheckoutAsync(engine, layout, name, checkout, previous.Checkouts?.GetValueOrDefault(name), refresh, progress, ct).ConfigureAwait(false);
            if (problem is not null) issues.Add(problem);
            if (entry is not null) locked.Checkouts[name] = entry;
            if (index is not null) indexes[name] = index;
        }
        issues.AddRange(SharedBranchIssues(manifest));
        var expansion = await ExpandPresetsAsync(layout, manifest, locked, true, ct).ConfigureAwait(false);
        issues.AddRange(expansion.Issues);
        if (catalog is null && expansion.Packages.Values.Select(p => p.Version).Concat(manifest.Packages.Values.Where(p => p.IsEnabled).Select(p => p.Version)).Any(v => BpmVersion.Parse(v).Kind == BpmVersionKind.Registry))
        {
            catalog = await RegistryCatalogAsync(ct).ConfigureAwait(false);
        }
        var presetPackages = await HoldToLtsAsync(manifest, expansion.Packages, catalog, done, issues, ct).ConfigureAwait(false);

        var defaultCheckout = DefaultCheckout(manifest);
        if (defaultCheckout is not null && indexes.GetValueOrDefault(defaultCheckout) is { } defaultIndex)
        {
            var lines = engine.Manifest.ReadDependencies(projectPath);
            foreach (var info in defaultIndex.Values.Where(i => i.GitSource is not null && !manifest.Packages.ContainsKey(i.Id) && !presetPackages.ContainsKey(i.Id)).OrderBy(i => i.Id, StringComparer.Ordinal))
            {
                if (lines.GetValueOrDefault(info.Id) is not { } line || !string.Equals(line.Trim(), info.GitSource, StringComparison.Ordinal))
                {
                    continue;
                }
                manifest.Packages[info.Id] = new BpmManifestPackage { Version = "checkout:" + defaultCheckout };
                done.Add($"{info.Id} comes from {defaultCheckout}'s manifest, so {defaultCheckout} provides it now.");
            }
        }
        var queue = new Queue<(string Id, string Version, int Depth, string? NeededBy)>();
        var replaces = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (id, package) in manifest.Packages)
        {
            if (!BasisDevStore.IsValidId(id)) { issues.Add(new(BpmIssueLevel.Error, id, $"\"{id}\" isn't a valid package name.")); continue; }
            if (package.IsEnabled && string.IsNullOrWhiteSpace(package.Version) && presetPackages.ContainsKey(id)) continue;
            if (package.IsEnabled) queue.Enqueue((id, package.Version, package.NeededBy is { Count: > 0 } ? 1 : 0, package.NeededBy is { Count: > 0 } needers ? needers[0] : null));
        }
        foreach (var package in presetPackages.Values.OrderBy(p => p.Id, StringComparer.Ordinal)) queue.Enqueue((package.Id, package.Version, 0, null));
        var disabled = manifest.Packages.Where(p => !p.Value.IsEnabled).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sources = new PackageSources(defaultCheckout, indexes);
        var embedded = PackageIndex(engine).EmbeddedIds(layout);

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (id, version, depth, neededBy) = queue.Dequeue();
            if (locked.Packages.TryGetValue(id, out var already))
            {
                already.Depth = Math.Min(already.Depth, depth);
                continue;
            }
            var listed = manifest.Packages.GetValueOrDefault(id);
            var preset = presetPackages.GetValueOrDefault(id);
            var (entry, info, problem) = await ResolvePackageAsync(engine, layout, id, version, listed, previous.Packages.GetValueOrDefault(id), indexes, catalog, refresh, ct).ConfigureAwait(false);
            if (problem is not null) issues.Add(neededBy is null ? preset is null ? problem : problem with { Message = problem.Message + $" (preset {preset.Preset} lists it)" } : problem with { Message = problem.Message + $" ({neededBy} needs it)" });
            if (entry is null) continue;
            entry.Depth = depth;
            entry.Preset = preset?.Preset;
            locked.Packages[id] = entry;
            replaces[id] = PackageReplacements.Of(id, entry.PackageVersion, info?.Replaces, catalog);
            if (info is null) continue;
            var allNeeds = engine.PackageRules.Dependencies(info, sources);
            if (allNeeds.Count > 0) entry.Dependencies = allNeeds;
            foreach (var (need, range) in allNeeds)
            {
                if (locked.Packages.ContainsKey(need) || embedded.Contains(need) || manifest.Packages.ContainsKey(need) && !disabled.Contains(need) || presetPackages.ContainsKey(need)) continue;
                if (disabled.Contains(need)) { issues.Add(new(BpmIssueLevel.Warning, need, $"{id} needs {need}, which {BpmStore.ManifestFileName} turns off.")); continue; }
                if (info.GitNeeds.TryGetValue(need, out var gitUrl)) queue.Enqueue((need, gitUrl, depth + 1, id));
                else if (engine.PackageRules.Provider(sources, entry, need) is { } provider) queue.Enqueue((need, "checkout:" + provider, depth + 1, id));
                else if (engine.PackageRules.UseRegistry(need))
                {
                    catalog ??= await RegistryCatalogAsync(ct).ConfigureAwait(false);
                    if (RegistryVersionFor(catalog, need, range) is { } release) queue.Enqueue((need, release, depth + 1, id));
                    else issues.Add(new(BpmIssueLevel.Warning, need, $"{id} needs {need} {range}, which no checkout, listed package or registry release provides."));
                }
            }
        }

        DropReplaced(manifest, locked, replaces, done, issues);
        var fromPresets = locked.Packages.Values.Count(p => p.Preset is not null);
        var summary = $"Locked {locked.Packages.Count} package(s) from {locked.Checkouts.Count} checkout(s) in {BpmStore.LockFileName}." + (fromPresets > 0 ? $" {fromPresets} came from preset(s) {string.Join(", ", expansion.Presets.Select(p => p.Reference))}." : "");
        try { BpmStore.Save(layout, manifest, locked); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { issues.Add(new(BpmIssueLevel.Error, BpmStore.LockFileName, ex.Message)); }
        done.Add(summary);
        return new BpmResult(!issues.Any(i => i.Level == BpmIssueLevel.Error), issues, done);
    }

    /// <summary>Takes packages another locked package replaces out of the lock, then the dependencies only they needed. One the
    /// project lists, or that a checkout or a folder provides, stays and is reported instead.</summary>
    private static void DropReplaced(BpmManifest manifest, BpmLock locked, IReadOnlyDictionary<string, IReadOnlyList<string>> replaces, List<string> done, List<BpmIssue> issues)
    {
        var dropped = false;
        foreach (var (replacer, ids) in replaces.OrderBy(r => manifest.Packages.ContainsKey(r.Key) ? 0 : 1).ThenBy(r => r.Key, StringComparer.Ordinal))
        {
            if (!locked.Packages.ContainsKey(replacer))
            {
                continue;
            }
            foreach (var id in ids)
            {
                if (locked.Packages.Keys.FirstOrDefault(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase)) is not { } key)
                {
                    continue;
                }
                if (BpmVersion.Parse(locked.Packages[key].Version).Kind != BpmVersionKind.Git || manifest.Packages.ContainsKey(key))
                {
                    issues.Add(new(BpmIssueLevel.Warning, key, $"{replacer} replaces {key}, but the project has both. Remove {key} if they clash."));
                    continue;
                }
                locked.Packages.Remove(key);
                done.Add($"Left out {key}: {replacer} replaces it.");
                dropped = true;
            }
        }
        while (dropped)
        {
            var needed = locked.Packages.Values.SelectMany(p => p.Dependencies?.Keys ?? Enumerable.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unneeded = locked.Packages.Where(p => p.Value.Depth > 0 && p.Value.Preset is null && !manifest.Packages.ContainsKey(p.Key) && !needed.Contains(p.Key)).Select(p => p.Key).ToList();
            foreach (var id in unneeded)
            {
                locked.Packages.Remove(id);
            }
            dropped = unneeded.Count > 0;
        }
    }

    private async Task<(BpmLockCheckout? Entry, IReadOnlyDictionary<string, BpmPackageInfo>? Index, BpmIssue? Problem)> ResolveCheckoutAsync(
        ProjectEngine engine, ProjectLayout layout, string name, BpmCheckout checkout, BpmLockCheckout? previous, bool refresh, Action<string>? progress, CancellationToken ct)
    {
        var folder = layout.Checkout(name, checkout);
        switch (checkout.Kind)
        {
            case BpmHeld.Pinned:
            {
                if (string.IsNullOrWhiteSpace(checkout.Url)) return (null, null, new(BpmIssueLevel.Error, name, $"Checkout {name} is pinned but has no url."));
                if (string.IsNullOrWhiteSpace(checkout.Commit)) return (null, null, new(BpmIssueLevel.Error, name, $"Checkout {name} is pinned but has no commit."));
                if (!string.IsNullOrWhiteSpace(checkout.Path)) return (null, null, new(BpmIssueLevel.Error, name, $"Checkout {name} is pinned, so it has to live in {layout.WorkspaceName}. Remove its path, or hold it as a working tree."));
                var bare = layout.BareRepository(name, checkout);
                var ensured = await EnsureBareAsync(bare, checkout.Url.Trim(), progress, ct).ConfigureAwait(false);
                if (!ensured.Ok) return (null, null, new(BpmIssueLevel.Error, name, $"Couldn't get {checkout.Url}: {ensured.Output}"));
                var commit = await FindCommitAsync(bare, checkout.Commit.Trim(), progress, ct).ConfigureAwait(false);
                if (commit is null) return (null, null, new(BpmIssueLevel.Error, name, $"{checkout.Commit} isn't in {checkout.Url}. It may have been rewritten away."));
                var index = await PackageIndex(engine).FromGitAsync(_git, bare, commit, checkout.PackagesFolder, ct).ConfigureAwait(false);
                var problem = BpmVersion.IsCommitHash(checkout.Commit) ? null : new BpmIssue(BpmIssueLevel.Warning, name, $"Checkout {name} pins {checkout.Commit}, which isn't a commit hash. The lock records {Short(commit)}; put the hash in {BpmStore.ManifestFileName} so the pin can't move.");
                return (new BpmLockCheckout { Url = checkout.Url.Trim(), Commit = commit, Held = "pinned" }, index, problem);
            }
            case BpmHeld.WorkingTree:
            {
                var entry = new BpmLockCheckout { Url = Blank(checkout.Url), Branch = Blank(checkout.Branch), Held = "working-tree", Path = Blank(checkout.Path) };
                if (!Directory.Exists(folder))
                {
                    entry.Commit = previous?.Commit;
                    return (entry, null, new(BpmIssueLevel.Warning, name, $"Working tree {name} isn't at {folder} yet, so its packages can't be read. Run restore first."));
                }
                entry.Commit = _git.IsGitRepo(folder) ? await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false) : null;
                entry.Branch = (_git.IsGitRepo(folder) ? await _git.GetCurrentBranchAsync(folder, ct).ConfigureAwait(false) : null) ?? entry.Branch;
                return (entry, PackageIndex(engine).FromDisk(folder, checkout.PackagesFolder), null);
            }
            default:
                if (!Directory.Exists(folder)) return (new BpmLockCheckout { Held = "inline", Path = Blank(checkout.Path) }, null, new(BpmIssueLevel.Error, name, $"Checkout {name} points at {folder}, which doesn't exist."));
                return (new BpmLockCheckout { Held = "inline", Path = Blank(checkout.Path) }, PackageIndex(engine).FromDisk(folder, checkout.PackagesFolder), null);
        }
    }

    private async Task<(BpmLockPackage? Entry, BpmPackageInfo? Info, BpmIssue? Problem)> ResolvePackageAsync(ProjectEngine engine, ProjectLayout layout, string id, string version,
        BpmManifestPackage? listed, BpmLockPackage? previous, Dictionary<string, IReadOnlyDictionary<string, BpmPackageInfo>> indexes, Catalog? catalog, bool refresh, CancellationToken ct)
    {
        var wanted = BpmVersion.Parse(version);
        switch (wanted.Kind)
        {
            case BpmVersionKind.Checkout:
                if (!indexes.TryGetValue(wanted.Value, out var index))
                    return (previous, null, new(BpmIssueLevel.Error, id, $"{id} comes from checkout {wanted.Value}, which couldn't be read."));
                if (!index.TryGetValue(id, out var info))
                {
                    // A package that moved out of the checkout into its own repository is still in the registry.
                    catalog ??= await RegistryCatalogAsync(ct).ConfigureAwait(false);
                    if (RegistryVersionFor(catalog, id, null) is not { } release) return (null, null, new(BpmIssueLevel.Error, id, $"Checkout {wanted.Value} has no package called {id}."));
                    var fromRegistry = await ResolvePackageAsync(engine, layout, id, release, listed, previous, indexes, catalog, refresh, ct).ConfigureAwait(false);
                    if (fromRegistry.Entry is not null)
                    {
                        fromRegistry.Entry.Requested = version;
                    }
                    return fromRegistry;
                }
                if (info.GitSource is { } gitSource)
                {
                    var earlier = previous is null ? null : new BpmLockPackage { Version = previous.Version, Requested = gitSource, PackageVersion = previous.PackageVersion, Dependencies = previous.Dependencies };
                    var (gitEntry, gitInfo, gitProblem) = await ResolvePackageAsync(engine, layout, id, gitSource, listed, earlier, indexes, catalog, refresh, ct).ConfigureAwait(false);
                    if (gitEntry is not null)
                    {
                        gitEntry.Requested = version;
                    }
                    return (gitEntry, gitInfo, gitProblem);
                }
                return (new BpmLockPackage
                {
                    Version = "checkout:" + wanted.Value,
                    Requested = version,
                    Folder = info.Folder,
                    PackageVersion = info.Version,
                    ForkOf = Blank(listed?.ForkOf),
                    BuildFolders = info.BuildFolders.Count == 0 ? null : info.BuildFolders.ToList(),
                    BuildFiles = info.BuildFiles.Count == 0 ? null : info.BuildFiles.ToList(),
                }, info, null);
            case BpmVersionKind.Git:
            {
                if (!GitUrlPolicy.IsSafeRef(wanted.Ref) || !GitUrlPolicy.IsSafeSubPath(wanted.SubPath) || !_git.CanFetch(wanted.Url))
                    return (null, null, new(BpmIssueLevel.Error, id, $"{version} isn't a git source BPM will fetch."));
                var clone = layout.Clone(id);
                var commit = BpmVersion.IsCommitHash(wanted.Ref) ? wanted.Ref : null;
                if (commit is null && !refresh && previous is not null && previous.Requested == version && BpmVersion.Parse(previous.Version) is { Kind: BpmVersionKind.Git } old && BpmVersion.IsCommitHash(old.Ref)) commit = old.Ref;
                if (commit is null && MountService.IsWorkingClone(clone) && !refresh) commit = await _git.ResolveCommitAsync(clone, wanted.Ref ?? "HEAD", ct).ConfigureAwait(false);
                commit ??= await _git.ResolveRemoteRefAsync(wanted.Url!, wanted.Ref, ct).ConfigureAwait(false);
                if (commit is null) return (null, null, new(BpmIssueLevel.Error, id, $"Couldn't find {wanted.Ref ?? "the default branch"} in {wanted.Url}."));
                var root = MountService.IsWorkingClone(clone) ? BasisDevStore.PackageRoot(clone, wanted.SubPath) : null;
                var read = root is not null ? BpmPackageIndex.ReadPackage(Path.Combine(root, "package.json"), id, "") : null;
                return (new BpmLockPackage { Version = BpmVersion.Git(wanted.Url!, wanted.SubPath, commit), Requested = version, PackageVersion = read?.Version ?? previous?.PackageVersion, ForkOf = Blank(listed?.ForkOf), Dependencies = previous?.Dependencies }, read, null);
            }
            case BpmVersionKind.File:
            {
                var full = Path.GetFullPath(Path.Combine(layout.Root, wanted.Value));
                var read = BpmPackageIndex.ReadPackage(Path.Combine(full, "package.json"), id, "");
                if (read is null) return (null, null, new(BpmIssueLevel.Error, id, $"{wanted.Value} has no package.json for {id}."));
                return (new BpmLockPackage { Version = "file:" + wanted.Value.Replace('\\', '/'), Requested = version, PackageVersion = read.Version }, read, null);
            }
            case BpmVersionKind.Registry:
            {
                if (catalog?.Packages.GetValueOrDefault(id) is not { } entry) return (null, null, new(BpmIssueLevel.Error, id, $"{id} {version} needs the package registry, which couldn't be read."));
                var range = SemVerRange.TryParse(version, out var parsed) ? parsed : null;
                var pick = entry.Versions.Where(v => SemVer.TryParse(v.Key, out var sv) && (range is null ? v.Key == version : range.Satisfies(sv)))
                    .OrderByDescending(v => SemVer.Parse(v.Key)).Select(v => v.Value).FirstOrDefault();
                if (pick is null || UpmGitUrl.Parse(pick.Url) is not { } source) return (null, null, new(BpmIssueLevel.Error, id, $"The registry has no release of {id} that matches {version}."));
                var commit = Blank(pick.Commit) ?? await _git.ResolveRemoteRefAsync(source.CloneUrl, pick.Ref ?? source.Ref, ct).ConfigureAwait(false);
                if (commit is null) return (null, null, new(BpmIssueLevel.Error, id, $"Couldn't find the commit of {id} {pick.Version}."));
                var needs = (pick.Dependencies ?? new Dictionary<string, string>()).Where(d => engine.PackageRules.UseRegistry(d.Key)).ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);
                var registryInfo = new BpmPackageInfo(id, "", pick.Version, needs, pick.GitDependencies ?? new Dictionary<string, string>());
                return (new BpmLockPackage { Version = BpmVersion.Git(source.CloneUrl, source.Path, commit), Requested = version, PackageVersion = pick.Version, ForkOf = Blank(listed?.ForkOf) }, registryInfo, null);
            }
            default:
                return (null, null, new(BpmIssueLevel.Error, id, $"\"{version}\" isn't a version BPM understands."));
        }
    }

    /// <summary>The registry release to use for a package nothing in the project lists: the newest that satisfies <paramref name="range"/>,
    /// or else the newest at or above the version it names, the way Unity reads a dependency. Null when the registry has none.</summary>
    public static string? RegistryVersionFor(Catalog? catalog, string id, string? range)
    {
        if (catalog?.Packages.GetValueOrDefault(id) is not { } package)
        {
            return null;
        }
        var releases = package.Versions.Keys.Where(v => SemVer.TryParse(v, out _)).OrderByDescending(SemVer.Parse).ToList();
        if (string.IsNullOrWhiteSpace(range))
        {
            return releases.FirstOrDefault();
        }
        if (SemVerRange.TryParse(range, out var wanted) && wanted is not null && releases.FirstOrDefault(v => wanted.Satisfies(SemVer.Parse(v))) is { } match)
        {
            return match;
        }
        return SemVer.TryParse(range, out var least) ? releases.FirstOrDefault(v => SemVer.Parse(v).CompareTo(least) >= 0) : null;
    }

    /// <summary>Turns a listed package on or off. A package a preset brings in is turned off with an entry that has no version, so the
    /// preset keeps choosing it, and turning it back on removes that entry again.</summary>
    public async Task<BpmResult> ApplyEnabledAsync(string projectPath, string id, bool enabled, Catalog? catalog,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        var engine = _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        var manifest = BpmStore.ReadManifest(layout);
        var locked = BpmStore.ReadLock(layout);
        var steps = new List<BpmResult>();
        var applied = false;
        SetEnabled(layout, id, enabled);
        try
        {
            steps.Add(await ResolveAsync(engine, projectPath, catalog, false, progress, ct).ConfigureAwait(false));
            if (steps[^1].Ok && enabled)
                steps.Add(await RestoreAsync(engine, projectPath, progress, ct).ConfigureAwait(false));
            if (steps[^1].Ok)
                steps.Add(await MountAsync(engine, projectPath, ct).ConfigureAwait(false));
            applied = steps[^1].Ok;
            return new(applied, steps.SelectMany(step => step.Issues).ToList(),
                applied ? steps.SelectMany(step => step.Done).ToList() : []);
        }
        finally
        {
            // Mount application restores its own outputs. Keep the persisted selection in sync.
            if (!applied) BpmStore.Save(layout, manifest, locked);
        }
    }

    public static void SetEnabled(string projectPath, string id, bool enabled)
        => SetEnabled(ProjectLayout.For(projectPath), id, enabled);

    public static void SetEnabled(ProjectLayout layout, string id, bool enabled)
    {
        BpmStore.Update(layout, (manifest, locked) =>
        {
            var key = manifest.Packages.Keys.FirstOrDefault(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase));
            if (key is null)
            {
                var fromPreset = locked.Packages.FirstOrDefault(p => string.Equals(p.Key, id, StringComparison.OrdinalIgnoreCase) && p.Value.Preset is not null).Key
                    ?? throw new ArgumentException($"{id} isn't listed in {BpmStore.ManifestFileName} or brought in by a preset.");
                if (!enabled)
                {
                    manifest.Packages[fromPreset] = new BpmManifestPackage { Enabled = "no" };
                }
                return;
            }
            if (enabled && string.IsNullOrWhiteSpace(manifest.Packages[key].Version))
            {
                manifest.Packages.Remove(key);
                return;
            }
            manifest.Packages[key].Enabled = enabled ? "yes" : "no";
        });
    }

    /// <summary>Turns a package from a checkout on or off. One the manifest doesn't list yet (a dependency, or a Basis package the
    /// project never asked for) is added from <paramref name="checkoutName"/>, or the checkout it's locked from, or the default checkout.
    /// A package that's turned off keeps its folder in the checkout, so turning it back on downloads nothing.</summary>
    public static void SetCheckoutPackageEnabled(string projectPath, string id, bool enabled, string? checkoutName = null)
        => SetCheckoutPackageEnabled(ProjectLayout.For(projectPath), id, enabled, checkoutName);

    public static void SetCheckoutPackageEnabled(ProjectLayout layout, string id, bool enabled, string? checkoutName = null)
    {
        if (!BasisDevStore.IsValidId(id))
        {
            throw new ArgumentException($"\"{id}\" isn't a valid package name.");
        }
        var locked = BpmStore.ReadLock(layout);
        BpmStore.Update(layout, (manifest, _) =>
        {
            var key = manifest.Packages.Keys.FirstOrDefault(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase));
            if (key is not null)
            {
                manifest.Packages[key].Enabled = enabled ? "yes" : "no";
                return;
            }
            var entry = locked.Packages.FirstOrDefault(p => string.Equals(p.Key, id, StringComparison.OrdinalIgnoreCase)).Value;
            var lockedFrom = entry is not null && BpmVersion.Parse(entry.Version) is { Kind: BpmVersionKind.Checkout } from ? from.Value : null;
            var checkout = Blank(checkoutName) ?? lockedFrom ?? DefaultCheckout(manifest) ?? throw new ArgumentException($"{BpmStore.ManifestFileName} has no checkout to take {id} from.");
            if (manifest.Checkouts?.ContainsKey(checkout) != true)
            {
                throw new ArgumentException($"{BpmStore.ManifestFileName} has no checkout called {checkout}.");
            }
            manifest.Packages[id] = new BpmManifestPackage { Version = "checkout:" + checkout, Enabled = enabled ? null : "no" };
        });
    }

    /// <summary>The packages the default checkout has at its locked commit, read from its git repository, so packages outside the sparse
    /// checkout are listed too. Packages Basis only names by git URL or tarball are left out.</summary>
    public async Task<IReadOnlyList<BpmCheckoutPackage>> ListCheckoutPackagesAsync(string projectPath, CancellationToken ct = default)
    {
        var engine = _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        BpmManifest manifest;
        BpmLock locked;
        try
        {
            (manifest, locked) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout));
        }
        catch (InvalidDataException)
        {
            return Array.Empty<BpmCheckoutPackage>();
        }
        if (DefaultCheckout(manifest) is not { } name || manifest.Checkouts?.GetValueOrDefault(name) is not { } checkout)
        {
            return Array.Empty<BpmCheckoutPackage>();
        }
        var folder = layout.Checkout(name, checkout);
        var repo = checkout.Kind == BpmHeld.Pinned ? layout.BareRepository(name, checkout) : folder;
        if (!Directory.Exists(repo))
        {
            return Array.Empty<BpmCheckoutPackage>();
        }
        var commit = locked.Checkouts?.GetValueOrDefault(name)?.Commit ?? Blank(checkout.Commit) ?? await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false);
        if (commit is null)
        {
            return Array.Empty<BpmCheckoutPackage>();
        }
        var index = await PackageIndex(engine).FromGitAsync(_git, repo, commit, checkout.PackagesFolder, ct).ConfigureAwait(false);
        return index.Values
            .Where(p => p.GitSource is null && p.Folder.StartsWith(checkout.PackagesFolder + "/", StringComparison.Ordinal) && !p.Folder.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .Select(p => new BpmCheckoutPackage(p.Id, name, p.Folder, p.Version, p.DisplayName, p.Description))
            .ToList();
    }

    public BpmResult Embed(string projectPath, string id)
    {
        var engine = _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        var fail = (string message) => new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, id, message) }, Array.Empty<string>());
        BpmManifest manifest;
        BpmLock locked;
        try { (manifest, locked) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout)); }
        catch (InvalidDataException ex) { return fail(ex.Message); }
        var key = locked.Packages.Keys.FirstOrDefault(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase));
        if (key is null) return fail($"{id} isn't in {BpmStore.LockFileName}. Lock first.");
        var package = locked.Packages[key];
        var version = BpmVersion.Parse(package.Version);
        string source, url, commit, subPath;
        switch (version.Kind)
        {
            case BpmVersionKind.Checkout:
                if (manifest.Checkouts?.GetValueOrDefault(version.Value) is not { } checkout || string.IsNullOrWhiteSpace(package.Folder)) return fail($"{key} comes from checkout {version.Value}, which {BpmStore.ManifestFileName} doesn't define.");
                if (locked.Checkouts?.GetValueOrDefault(version.Value)?.Commit is not { } at || string.IsNullOrWhiteSpace(checkout.Url)) return fail($"Checkout {version.Value} has no url and locked commit, so the copy couldn't say where it came from.");
                source = Path.Combine(layout.Checkout(version.Value, checkout), package.Folder.Replace('/', Path.DirectorySeparatorChar));
                (url, commit, subPath) = (checkout.Url.Trim(), at, package.Folder.Trim('/'));
                break;
            case BpmVersionKind.Git when BpmVersion.IsCommitHash(version.Ref):
                if (BasisDevStore.PackageRoot(layout.Clone(key), version.SubPath) is not { } clonedRoot) return fail($"{package.Version} has a path BPM won't follow.");
                source = clonedRoot;
                (url, commit, subPath) = (version.Url!, version.Ref!, version.SubPath ?? "");
                break;
            default:
                return fail($"{key} is {package.Version}, which is already a folder of yours.");
        }
        if (source.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) return fail($"{key} is a .tgz in its checkout, so there's no folder to copy. Unpack it into {layout.PackagesRelative}/ by hand.");
        if (!File.Exists(Path.Combine(source, "package.json"))) return fail($"{source} has no package.json. Run restore first.");
        var folderName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var target = layout.Package(folderName);
        if (Directory.Exists(target)) return fail($"{layout.PackagesRelative}/{folderName} already exists. Move it away first.");
        ProjectFiles.CopyFolder(source, target, skipGit: true);
        BpmStore.Update(layout, (m, _) =>
        {
            var listed = m.Packages.Keys.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            var entry = listed is null ? new BpmManifestPackage() : m.Packages[listed];
            entry.Version = "file:" + layout.PackagesRelative + "/" + folderName;
            entry.CopiedFrom = BpmVersion.Git(url, subPath, commit);
            m.Packages[listed ?? key] = entry;
        });
        return new BpmResult(true, Array.Empty<BpmIssue>(), new[] { $"Copied {key} into {layout.PackagesRelative}/{folderName} from {Short(commit)}. Its mount line goes away, and {BpmStore.ManifestFileName} records where it came from so it can be diffed and sent back." });
    }

    public async Task<BpmReport> StatusAsync(string projectPath, CancellationToken ct = default)
    {
        var issues = new List<BpmIssue>();
        var checkouts = new List<BpmCheckoutState>();
        var engine = _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        var root = layout.Workspace;
        BpmManifest manifest;
        BpmLock locked;
        try { (manifest, locked) = (BpmStore.ReadManifest(layout), BpmStore.ReadLock(layout)); }
        catch (InvalidDataException ex) { return new BpmReport(projectPath, root, checkouts, Array.Empty<BpmMountLine>(), new[] { new BpmIssue(BpmIssueLevel.Error, BpmStore.ManifestFileName, ex.Message) }); }

        if (File.Exists(BpmStore.LegacyPath(layout))) issues.Add(new(BpmIssueLevel.Info, BpmStore.LegacyFileName, $"{layout.PackagesRelative}/{BpmStore.LegacyFileName} is still the package list. The next change replaces it with {BpmStore.ManifestFileName} and {BpmStore.LockFileName}."));
        foreach (var (id, package) in manifest.Packages.Where(p => p.Value.IsEnabled && !string.IsNullOrWhiteSpace(p.Value.Version)))
        {
            if (!locked.Packages.TryGetValue(id, out var entry)) issues.Add(new(BpmIssueLevel.Warning, id, $"{id} is in {BpmStore.ManifestFileName} but not in {BpmStore.LockFileName}. Lock again."));
            else if (entry.Requested is { } requested && requested != package.Version) issues.Add(new(BpmIssueLevel.Warning, id, $"{id} asks for {package.Version}, but the lock was made from {requested}. Lock again."));
        }
        foreach (var id in manifest.Packages.Where(p => !p.Value.IsEnabled).Select(p => p.Key).Where(locked.Packages.ContainsKey))
            issues.Add(new(BpmIssueLevel.Warning, id, $"{id} is turned off but still locked. Lock again."));
        if (manifest.Presets is { Count: > 0 } || locked.Packages.Values.Any(p => p.Preset is not null))
        {
            var expansion = await ExpandPresetsAsync(layout, manifest, locked, false, ct).ConfigureAwait(false);
            issues.AddRange(expansion.Issues);
            foreach (var package in expansion.Packages.Values)
            {
                if (!locked.Packages.TryGetValue(package.Id, out var entry)) issues.Add(new(BpmIssueLevel.Warning, package.Id, $"{package.Id} comes from preset {package.Preset} but isn't in {BpmStore.LockFileName}. Lock again."));
                else if (entry.Requested is { } requested && requested != package.Version) issues.Add(new(BpmIssueLevel.Warning, package.Id, $"Preset {package.Preset} asks for {package.Id} {package.Version}, but the lock was made from {requested}. Lock again."));
            }
            var presets = (manifest.Presets ?? new List<string>()).Select(p => p.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, package) in locked.Packages.Where(p => p.Value.Preset is { } from && !presets.Contains(from)))
                issues.Add(new(BpmIssueLevel.Warning, id, $"{id} was locked from preset {package.Preset}, which {BpmStore.ManifestFileName} doesn't use any more. Lock again."));
        }
        foreach (var (id, package) in manifest.Packages.Where(p => !string.IsNullOrWhiteSpace(p.Value.CopiedFrom)))
            issues.Add(new(BpmIssueLevel.Info, id, $"{id} is your copy in {BpmVersion.Parse(package.Version).Value}, taken from {package.CopiedFrom}. Diff it against that commit to send changes back."));
        issues.AddRange(SharedBranchIssues(manifest));
        issues.AddRange(engine.Setup.Inspect(layout));
        if (Directory.Exists(root))
            foreach (var file in BpmIgnore.Files(root).Where(f => !f.Covered))
                issues.Add(new(BpmIssueLevel.Warning, layout.WorkspaceName, $"{file.Vcs} doesn't ignore {layout.WorkspaceName}. Add \"{file.Line}\" to {file.Path}, or anything in it gets committed."));

        string? pinCommit = null;
        var defaultName = DefaultCheckout(manifest);
        foreach (var (name, checkout) in manifest.Checkouts ?? new Dictionary<string, BpmCheckout>())
        {
            var folder = layout.Checkout(name, checkout);
            var entry = locked.Checkouts?.GetValueOrDefault(name);
            var exists = Directory.Exists(folder);
            string? head = null, branch = null;
            var changes = 0;
            if (exists && _git.IsGitRepo(folder))
            {
                head = await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false);
                branch = await _git.GetCurrentBranchAsync(folder, ct).ConfigureAwait(false);
                changes = checkout.Kind == BpmHeld.Pinned
                    ? await engine.Checkouts.CountPinnedChangesAsync(_git, layout, folder, ct).ConfigureAwait(false)
                    : (await _git.GetChangesAsync(folder, ct).ConfigureAwait(false)).Count;
            }
            checkouts.Add(new(name, checkout.Kind, folder, exists, head, branch, entry?.Commit, changes));
            if (entry is null) { issues.Add(new(BpmIssueLevel.Warning, name, $"Checkout {name} isn't in {BpmStore.LockFileName}. Lock again.")); continue; }
            if (name == defaultName && checkout.Kind == BpmHeld.Pinned) pinCommit = entry.Commit;
            if (!exists) { issues.Add(new(checkout.Kind == BpmHeld.Pinned ? BpmIssueLevel.Warning : BpmIssueLevel.Error, name, $"{name} isn't at {folder}. Run restore.")); continue; }
            switch (checkout.Kind)
            {
                case BpmHeld.Pinned:
                    if (head != entry.Commit) issues.Add(new(BpmIssueLevel.Warning, name, $"{name} is at {Short(head)}, but the lock pins {Short(entry.Commit)}. Run restore."));
                    if (changes > 0) issues.Add(new(BpmIssueLevel.Warning, name, $"{name} is pinned and has {changes} edited file(s). The project's version control ignores {layout.WorkspaceName}, so those edits never reach anyone else."));
                    break;
                case BpmHeld.WorkingTree:
                    if (entry.Commit is { } lockedAt && head is not null && lockedAt != head)
                        issues.Add(new(BpmIssueLevel.Info, name, $"{name} is at {Short(head)}; the lock was written at {Short(lockedAt)}. Lock again before committing the lock, and push {branch ?? "the branch"} first so teammates can fetch it."));
                    break;
            }
        }
        if (pinCommit is not null && defaultName is not null)
            foreach (var (name, checkout) in (manifest.Checkouts ?? new()).Where(c => c.Value.Kind == BpmHeld.WorkingTree && string.Equals(c.Value.Repository, manifest.Checkouts![defaultName].Repository ?? defaultName, StringComparison.OrdinalIgnoreCase)))
            {
                var folder = layout.Checkout(name, checkout);
                if (!Directory.Exists(folder) || !_git.IsGitRepo(folder)) continue;
                if (await _git.ResolveCommitAsync(folder, pinCommit, ct).ConfigureAwait(false) is null) continue;
                var mergeBase = await _git.GetMergeBaseAsync(folder, "HEAD", pinCommit, ct).ConfigureAwait(false);
                if (mergeBase != pinCommit) issues.Add(new(BpmIssueLevel.Warning, name, $"{name} isn't rebased onto the {defaultName} pin {Short(pinCommit)} (it's based on {Short(mergeBase)}), so its packages and the upstream ones may not fit together."));
            }

        var mounts = DesiredLines(layout, manifest, locked, issues);
        issues.AddRange(engine.Mounts.Inspect(layout, mounts));
        issues.AddRange(await CompareServerLockAsync(layout, locked, ct).ConfigureAwait(false));
        return new BpmReport(projectPath, root, checkouts, mounts, issues);
    }

    public async Task<IReadOnlyList<BpmIssue>> CompareServerLockAsync(string projectPath, BpmLock locked, CancellationToken ct = default)
    {
        return await CompareServerLockAsync(_projects.Layout(projectPath), locked, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<BpmIssue>> CompareServerLockAsync(ProjectLayout layout, BpmLock locked, CancellationToken ct)
    {
        var issues = new List<BpmIssue>();
        var clone = layout.ServerRoot;
        if (clone is null || !File.Exists(ServerPackageService.LockPath(clone))) return issues;
        IReadOnlyDictionary<string, ServerPackageLockEntry> server;
        try { server = new ServerPackageService(_git).LoadLock(clone); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return issues; }
        foreach (var (id, entry) in locked.Packages)
        {
            if (!server.TryGetValue(id, out var serverEntry) || string.IsNullOrWhiteSpace(serverEntry.Commit)) continue;
            var client = BpmVersion.Parse(entry.Version);
            var clientCommit = client.Kind == BpmVersionKind.Git && BpmVersion.IsCommitHash(client.Ref) ? client.Ref
                : client.Kind == BpmVersionKind.Checkout ? locked.Checkouts?.GetValueOrDefault(client.Value)?.Commit : null;
            if (clientCommit is null) continue;
            if (!clientCommit.StartsWith(serverEntry.Commit, StringComparison.OrdinalIgnoreCase) && !serverEntry.Commit.StartsWith(clientCommit, StringComparison.OrdinalIgnoreCase))
                issues.Add(new(BpmIssueLevel.Warning, id, $"The client locks {id} at {Short(clientCommit)} but the Basis Server locks it at {Short(serverEntry.Commit)}. Both halves have to come from the same commit."));
        }
        return issues;
    }

    public async Task<BpmResult> AddWorkingTreeAsync(string projectPath, string name, string? url, string? branch, IReadOnlyCollection<string> packages, string? path = null, Action<string>? progress = null, CancellationToken ct = default, ProjectEngine? engine = null)
    {
        engine ??= _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        var done = new List<string>();
        BpmResult Fail(string subject, string message) => new(false, new[] { new BpmIssue(BpmIssueLevel.Error, subject, message) }, done);
        name = name.Trim();
        if (ValidateNewCheckout(layout, name, packages, out var manifest, out var ids) is { } problem) return problem;
        branch = Blank(branch);
        if (branch is not null && !GitUrlPolicy.IsSafeRef(branch))
        {
            return Fail(branch, $"'{branch}' isn't a valid branch name.");
        }
        var defaultName = DefaultCheckout(manifest);
        var upstream = defaultName is null ? null : manifest.Checkouts![defaultName];
        BpmCheckout checkout;
        if (path is not null)
        {
            var full = Path.GetFullPath(Path.Combine(layout.Root, path));
            if (!Directory.Exists(full))
            {
                return Fail(name, $"{full} doesn't exist. BPM only reads and mounts folders outside {layout.WorkspaceName}, so put the checkout there first.");
            }
            var isGit = _git.IsGitRepo(full);
            checkout = new BpmCheckout
            {
                Path = Path.GetRelativePath(layout.Root, full).Replace('\\', '/'),
                Held = isGit ? "working-tree" : "inline",
                Branch = isGit ? await _git.GetCurrentBranchAsync(full, ct).ConfigureAwait(false) : null,
                Packages = upstream?.Packages,
            };
            var index = PackageIndex(engine).FromDisk(full, checkout.PackagesFolder);
            if (ids.Where(i => !index.ContainsKey(i)).ToList() is { Count: > 0 } absent)
            {
                return Fail(absent[0], $"{full} has no {string.Join(", ", absent)} under {checkout.PackagesFolder}.");
            }
            ids = ids.Select(i => index[i].Id).ToList();
        }
        else
        {
            if (defaultName is null || upstream is not { Kind: BpmHeld.Pinned } || string.IsNullOrWhiteSpace(upstream.Url))
            {
                return Fail(name, $"A working tree in {layout.WorkspaceName} shares the repository of the default checkout, and {BpmStore.ManifestFileName} has no pinned default checkout. Give a folder instead.");
            }
            if (branch is null)
            {
                return Fail(name, $"Working tree {name} needs a branch.");
            }
            url = Blank(url) ?? upstream.Url.Trim();
            if (!_git.CanFetch(url))
            {
                return Fail(url, $"{url} isn't a git source BPM will fetch.");
            }
            var pin = BpmStore.ReadLock(layout).Checkouts?.GetValueOrDefault(defaultName)?.Commit;
            if (pin is null)
            {
                return Fail(defaultName, $"{defaultName} isn't locked yet. Lock first.");
            }
            var bare = layout.BareRepository(defaultName, upstream);
            var ensured = await EnsureBareAsync(bare, upstream.Url.Trim(), progress, ct).ConfigureAwait(false);
            if (!ensured.Ok)
            {
                return Fail(defaultName, ensured.Output);
            }
            var index = await PackageIndex(engine).FromGitAsync(_git, bare, pin, upstream.PackagesFolder, ct).ConfigureAwait(false);
            if (ids.Where(i => !index.ContainsKey(i)).ToList() is { Count: > 0 } absent)
            {
                return Fail(absent[0], $"{defaultName} at {Short(pin)} has no package called {string.Join(", ", absent)}.");
            }
            ids = ids.Select(i => index[i].Id).ToList();
            progress?.Invoke($"Looking for {branch} in {url}…");
            if (await _git.ResolveRemoteRefAsync(url, branch, ct).ConfigureAwait(false) is null)
            {
                if (await _git.ResolveCommitAsync(bare, "refs/heads/" + branch, ct).ConfigureAwait(false) is null)
                {
                    var made = await _git.UpdateRefAsync(bare, "refs/heads/" + branch, pin, null, $"basispm: start {branch} at the {defaultName} pin", ct).ConfigureAwait(false);
                    if (!made.Ok)
                    {
                        return Fail(branch, made.Output);
                    }
                }
                done.Add($"{branch} isn't on {url} yet, so it starts at the {defaultName} pin {Short(pin)}. Push it before you commit {BpmStore.LockFileName}, so teammates can restore it.");
            }
            checkout = new BpmCheckout
            {
                Url = url,
                Branch = branch,
                Held = "working-tree",
                Repository = Blank(upstream.Repository) ?? defaultName,
                Packages = upstream.Packages,
                Sparse = ids.Select(i => index[i].Folder).Where(f => f.Length > 0).Order(StringComparer.Ordinal).ToList(),
            };
        }

        BpmStore.Update(layout, (m, _) =>
        {
            m.Checkouts ??= new Dictionary<string, BpmCheckout>(StringComparer.Ordinal);
            m.Checkouts[name] = checkout;
            foreach (var id in ids)
            {
                var key = m.Packages.Keys.FirstOrDefault(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase)) ?? id;
                var entry = m.Packages.GetValueOrDefault(key) ?? new BpmManifestPackage();
                entry.Version = "checkout:" + name;
                m.Packages[key] = entry;
            }
        });
        done.Add($"Added {name} to {BpmStore.ManifestFileName}" + (checkout.Branch is { } on ? $" on {on}" : "") + $". It now provides {string.Join(", ", ids)}.");
        return await RelockAndMountAsync(engine, projectPath, done, true, progress, ct).ConfigureAwait(false);
    }

    public async Task<BpmResult> RemoveWorkingTreeAsync(string projectPath, string name, Action<string>? progress = null, CancellationToken ct = default)
    {
        var engine = _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        var done = new List<string>();
        var manifest = BpmStore.ReadManifest(layout);
        if (manifest.Checkouts?.GetValueOrDefault(name) is not { } checkout || checkout.Kind == BpmHeld.Pinned)
        {
            return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, name, $"{name} isn't a working tree or inline checkout in {BpmStore.ManifestFileName}.") }, done);
        }
        if (string.Equals(name, DefaultCheckout(manifest), StringComparison.Ordinal))
        {
            return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, name, $"{name} is the default checkout, so the other packages need it.") }, done);
        }
        var fallback = DefaultCheckout(manifest);
        var moved = new List<string>();
        BpmStore.Update(layout, (m, _) =>
        {
            m.Checkouts!.Remove(name);
            foreach (var (id, package) in m.Packages)
            {
                if (BpmVersion.Parse(package.Version) is not { Kind: BpmVersionKind.Checkout } from || from.Value != name)
                {
                    continue;
                }
                package.Version = fallback is null ? package.Version : "checkout:" + fallback;
                moved.Add(id);
            }
        });
        var folder = layout.Checkout(name, checkout);
        done.Add($"Removed {name} from {BpmStore.ManifestFileName}" + (moved.Count > 0 && fallback is not null ? $"; {fallback} provides {string.Join(", ", moved)} again" : "") + $". {folder} was left on disk; delete it yourself once anything on its branch is pushed.");
        return await RelockAndMountAsync(engine, projectPath, done, false, progress, ct).ConfigureAwait(false);
    }

    private async Task<BpmResult> RelockAndMountAsync(ProjectEngine engine, string projectPath, List<string> done, bool restoreFirst, Action<string>? progress, CancellationToken ct)
    {
        var issues = new List<BpmIssue>();
        var steps = new List<Func<Task<BpmResult>>>
        {
            () => ResolveAsync(engine, projectPath, null, false, progress, ct),
            () => RestoreAsync(engine, projectPath, progress, ct),
        };
        if (restoreFirst)
        {
            steps.Insert(0, () => RestoreAsync(engine, projectPath, progress, ct));
        }
        foreach (var step in steps)
        {
            var result = await step().ConfigureAwait(false);
            done.AddRange(result.Done);
            issues.AddRange(result.Issues);
            if (!result.Ok)
            {
                return new BpmResult(false, issues, done);
            }
        }
        if (engine.Mounts.CanMount(engine.Layout(projectPath)))
        {
            var mounted = await MountAsync(engine, projectPath, ct).ConfigureAwait(false);
            done.AddRange(mounted.Done);
            issues.AddRange(mounted.Issues);
        }
        return new BpmResult(!issues.Any(i => i.Level == BpmIssueLevel.Error), issues.DistinctBy(i => (i.Level, i.Subject, i.Message)).ToList(), done.Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>Moves a pinned checkout to <paramref name="rev"/> and brings the project along: lock, restore, template files, mount. Template files the user changed are left as they are and come back as warnings.</summary>
    public Task<BpmResult> SwitchCheckoutAsync(string projectPath, string checkoutName, string rev, Catalog? catalog, Action<string>? progress = null, CancellationToken ct = default) =>
        SwitchCheckoutAsync(_projects.Resolve(projectPath), projectPath, checkoutName, rev, catalog, progress, ct);

    private async Task<BpmResult> SwitchCheckoutAsync(ProjectEngine engine, string projectPath, string checkoutName, string rev, Catalog? catalog, Action<string>? progress, CancellationToken ct)
    {
        var layout = engine.Layout(projectPath);
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        bool Step(BpmResult result)
        {
            issues.AddRange(result.Issues);
            done.AddRange(result.Done);
            return result.Ok;
        }
        if (!Step(await MovePinAsync(engine, projectPath, checkoutName, rev, progress, ct).ConfigureAwait(false)))
        {
            return new BpmResult(false, issues, done);
        }
        var after = BpmStore.ReadManifest(layout).Checkouts![checkoutName].Commit!;
        var plan = await PlanTemplateAsync(engine, projectPath, checkoutName, after, ct).ConfigureAwait(false);
        if (!Step(await ResolveAsync(engine, projectPath, catalog, false, progress, ct).ConfigureAwait(false)) || !Step(await RestoreAsync(engine, projectPath, progress, ct).ConfigureAwait(false)))
        {
            return new BpmResult(false, issues, done);
        }
        if (!plan.IsEmpty) Step(ApplyTemplate(engine, projectPath, plan));
        var mounted = Step(await MountAsync(engine, projectPath, ct).ConfigureAwait(false));
        return new BpmResult(mounted && issues.All(i => i.Level != BpmIssueLevel.Error), issues, done);
    }

    public Task<BpmResult> MovePinAsync(string projectPath, string checkoutName, string rev, Action<string>? progress = null, CancellationToken ct = default) =>
        MovePinAsync(_projects.Resolve(projectPath), projectPath, checkoutName, rev, progress, ct);

    private async Task<BpmResult> MovePinAsync(ProjectEngine engine, string projectPath, string checkoutName, string rev, Action<string>? progress, CancellationToken ct)
    {
        var layout = engine.Layout(projectPath);
        var manifest = BpmStore.ReadManifest(layout);
        if (manifest.Checkouts?.GetValueOrDefault(checkoutName) is not { } checkout || checkout.Kind != BpmHeld.Pinned || string.IsNullOrWhiteSpace(checkout.Url))
            return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, checkoutName, $"{checkoutName} isn't a pinned checkout in {BpmStore.ManifestFileName}.") }, Array.Empty<string>());
        var folder = layout.Checkout(checkoutName, checkout);
        var bare = layout.BareRepository(checkoutName, checkout);
        var ensured = await EnsureBareAsync(bare, checkout.Url, progress, ct).ConfigureAwait(false);
        if (!ensured.Ok) return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, checkoutName, ensured.Output) }, Array.Empty<string>());
        progress?.Invoke($"Fetching {checkout.Url}…");
        await _git.FetchRemoteAsync(bare, "origin", progress, ct).ConfigureAwait(false);
        var commit = await FindCommitAsync(bare, rev, progress, ct).ConfigureAwait(false);
        if (commit is null) return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, rev, $"{rev} isn't in {checkout.Url}.") }, Array.Empty<string>());
        if (checkoutName == DefaultCheckout(manifest) && await _projects.CheckRevisionAsync(_git, engine, bare, commit, ct).ConfigureAwait(false) is { } mismatch)
            return new(false, [mismatch], []);
        if (_git.IsGitRepo(folder) && await _git.ResolveCommitAsync(folder, "HEAD", ct).ConfigureAwait(false) is { } head && head != commit)
        {
            var (_, _, conflict) = await InspectPinMoveAsync(engine, layout, checkoutName, folder, head, commit, false, ct).ConfigureAwait(false);
            if (conflict is not null)
                return new BpmResult(false, [new(BpmIssueLevel.Error, checkoutName, conflict)], []);
        }
        var from = BpmStore.ReadLock(layout).Checkouts?.GetValueOrDefault(checkoutName)?.Commit;
        var branch = !BpmVersion.IsCommitHash(rev) && await _git.ResolveCommitAsync(bare, "refs/heads/" + rev, ct).ConfigureAwait(false) == commit ? rev : null;
        BpmStore.Update(layout, (m, _) =>
        {
            m.Checkouts![checkoutName].Commit = commit;
            m.Checkouts[checkoutName].Branch = branch;
        });
        var done = new List<string> { $"Moved the {checkoutName} pin from {Short(from)} to {Short(commit)}" + (branch is null ? "." : $", the newest commit on {branch}.") };
        if (from is not null && from != commit)
        {
            var changed = await ChangedPackagesAsync(bare, from, commit, checkout.PackagesFolder, ct).ConfigureAwait(false);
            var lockedFolders = BpmStore.ReadLock(layout).Packages.Where(p => BpmVersion.Parse(p.Value.Version) is { Kind: BpmVersionKind.Checkout } v && v.Value == checkoutName && p.Value.Folder is not null)
                .ToDictionary(p => p.Value.Folder![(checkout.PackagesFolder.Length + 1)..], p => p.Key, StringComparer.Ordinal);
            var yours = changed.Where(lockedFolders.ContainsKey).Select(f => lockedFolders[f]).Order(StringComparer.Ordinal).ToList();
            done.Add(yours.Count > 0 ? $"Locked packages that changed, so retest them: {string.Join(", ", yours)}." : "None of the locked packages changed.");
            if (changed.Count > yours.Count) done.Add($"{changed.Count - yours.Count} other Basis package(s) changed that this project doesn't use.");
        }
        return new BpmResult(true, Array.Empty<BpmIssue>(), done);
    }

    public async Task<IReadOnlyList<string>> ChangedPackagesAsync(string bare, string from, string to, string packagesFolder, CancellationToken ct = default)
    {
        var changes = await _git.DiffTreesAsync(bare, from, to, ct).ConfigureAwait(false) ?? Array.Empty<GitTreeChange>();
        var prefix = packagesFolder + "/";
        return changes.Where(c => c.Path.StartsWith(prefix, StringComparison.Ordinal) && c.Path.IndexOf('/', prefix.Length) > prefix.Length)
            .Select(c => c.Path[prefix.Length..c.Path.IndexOf('/', prefix.Length)]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    private async Task<GitResult> EnsureBareAsync(string bare, string url, Action<string>? progress, CancellationToken ct)
    {
        if (Directory.Exists(bare) && Directory.Exists(Path.Combine(bare, "objects"))) return new GitResult(true, 0, "");
        Directory.CreateDirectory(Path.GetDirectoryName(bare)!);
        progress?.Invoke($"Downloading {url}…");
        return await _git.CloneBareAsync(url, bare, blobless: true, progress, ct).ConfigureAwait(false);
    }

    private async Task<string?> FindCommitAsync(string bare, string rev, Action<string>? progress, CancellationToken ct)
    {
        if (!GitUrlPolicy.IsSafeRef(rev)) return null;
        var commit = await _git.ResolveCommitAsync(bare, rev, ct).ConfigureAwait(false);
        if (commit is not null && (BpmVersion.IsCommitHash(rev) || commit == rev)) return commit;
        if (BpmVersion.IsCommitHash(rev) && rev.Length == 40) await _git.FetchCommitAsync(bare, "origin", rev, progress, ct).ConfigureAwait(false);
        else await _git.FetchRemoteAsync(bare, "origin", progress, ct).ConfigureAwait(false);
        return await _git.ResolveCommitAsync(bare, rev, ct).ConfigureAwait(false) ?? commit;
    }

    private static string RemoteName(string checkoutName) => new string(checkoutName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).TrimStart('-', '.') is { Length: > 0 } n ? n : "fork";

    public static string Short(string? commit) => string.IsNullOrEmpty(commit) ? "(none)" : commit.Length > 10 ? commit[..10] : commit;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
