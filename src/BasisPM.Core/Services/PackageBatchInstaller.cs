using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>One package of a batch install: a registry entry, or a package known only by its git URL.</summary>
public sealed class BatchPackage
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public CatalogPackageVersion? Entry { get; init; }

    /// <summary>The git URL to clone. <see cref="ResolveUrlAsync"/>, when set, picks it instead (for example the latest release).</summary>
    public string? GitUrl { get; init; }
    public Func<CancellationToken, Task<string?>>? ResolveUrlAsync { get; set; }
    public Func<PackageReview, Task<bool>>? Review { get; set; }

    /// <summary>Asked for by the user (the package list names it), not only pulled in as a dependency.</summary>
    public bool Direct { get; init; }

    /// <summary>Batch packages that need this one.</summary>
    public List<string> NeededBy { get; } = new();
}

public enum BatchOutcome { Added, Declined, Failed, Sequential }

public enum BatchPhase { Fetching, Fetched, Applied, Failed }

/// <param name="Url">The git URL the package was installed from, or the one the sequential install should use.</param>
public sealed record BatchPackageResult(BatchPackage Package, BatchOutcome Outcome, string? Message = null, string? Url = null);

public enum PlanSkipReason { NoGitUrl, Conflict, Advised, NeedsAdvised, Missing }

/// <param name="AdvisedId">For <see cref="PlanSkipReason.Advised"/> and <see cref="PlanSkipReason.NeedsAdvised"/>, the package the advisory names, and its URL.</param>
public sealed record PlanSkip(string Id, string Label, PlanSkipReason Reason, string? Detail = null, string? AdvisedId = null, string? AdvisedUrl = null);

/// <summary>Thrown by a <see cref="BatchPackage"/> callback when the user turned the package down.</summary>
public sealed class PackageDeclinedException() : InvalidOperationException("The package wasn't installed.");

public sealed class PackageListPlan
{
    /// <summary>Packages to install, dependencies before the packages that need them.</summary>
    public List<BatchPackage> Install { get; } = new();

    /// <summary>List entries that are already in the project.</summary>
    public List<string> Present { get; } = new();

    /// <summary>Dependencies already in the project or asked for directly, with the package that needs each.</summary>
    public List<(string Id, string NeededBy)> PresentDependencies { get; } = new();

    public List<PlanSkip> Skipped { get; } = new();
}

/// <summary>
/// Installs many packages at once: every clone is fetched (and reviewed) in parallel, then all of them are applied to the
/// project in one pass, with one save of <c>Packages/manifest.json</c>. A package that fails doesn't stop the others.
/// </summary>
public sealed class PackageBatchInstaller
{
    public const int DefaultConcurrency = 6;

    private readonly MountService _mounts;
    private readonly int _concurrency;

    public PackageBatchInstaller(MountService mounts, int concurrency = DefaultConcurrency)
    {
        _mounts = mounts;
        _concurrency = Math.Max(1, concurrency);
    }

    /// <summary>
    /// Works out what a package list adds: its entries plus their registry dependencies, each once, leaving out what
    /// <paramref name="isPresent"/> says the project already has. <paramref name="isAdvised"/> refuses a package (and whatever needs it).
    /// A dependency that <paramref name="isReplaced"/> or a package of the list says is replaced isn't added.
    /// </summary>
    public static PackageListPlan Plan(Catalog catalog, CatalogService catalogs, IEnumerable<PackageListEntry> list, PackageManifest manifest,
        Func<string, bool> isPresent, Func<string, string?, bool>? isAdvised = null, Func<string, bool>? isReplaced = null)
    {
        var plan = new PackageListPlan();
        var latest = catalogs.AllLatest(catalog).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var resolver = new DependencyResolver(catalogs);
        var installed = manifest.Dependencies.Where(d => !string.IsNullOrWhiteSpace(d.Value) && SemVerRange.TryParse(d.Value, out _)).Select(d => (d.Key, d.Value)).ToList();
        var direct = new List<(PackageListEntry Entry, CatalogPackageVersion? Listed)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in list)
        {
            if (string.IsNullOrWhiteSpace(package.Id) || !seen.Add(package.Id))
            {
                continue;
            }
            if (isPresent(package.Id))
            {
                plan.Present.Add(package.Id);
                continue;
            }
            direct.Add((package, latest.GetValueOrDefault(package.Id)));
        }
        var directIds = direct.Select(d => d.Entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var replacedByList = direct.Where(d => d.Listed is not null).SelectMany(d => PackageReplacements.Clean(d.Listed!.Name, d.Listed.LegacyPackages)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Provided(string id) => isPresent(id) || replacedByList.Contains(id) || isReplaced?.Invoke(id) == true;
        var items = new Dictionary<string, BatchPackage>(StringComparer.OrdinalIgnoreCase);
        var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dependenciesOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (package, listed) in direct)
        {
            var label = listed?.DisplayName is { Length: > 0 } display ? display : string.IsNullOrWhiteSpace(package.Name) ? package.Id : package.Name!;
            if (listed is null)
            {
                var url = !string.IsNullOrWhiteSpace(package.GitUrl) ? package.GitUrl.Trim() : UpmGitUrl.Parse(package.Version) is not null ? package.Version!.Trim() : null;
                if (url is null || !GitUrlPolicy.IsSafeDependencyUrl(url) || !BasisDevStore.IsValidId(package.Id))
                {
                    plan.Skipped.Add(new PlanSkip(package.Id, label, PlanSkipReason.NoGitUrl));
                    continue;
                }
                if (isAdvised?.Invoke(package.Id, url) == true)
                {
                    plan.Skipped.Add(new PlanSkip(package.Id, label, PlanSkipReason.Advised, AdvisedId: package.Id, AdvisedUrl: url));
                    continue;
                }
                items[package.Id] = new BatchPackage { Id = package.Id, Label = label, GitUrl = url, Direct = true };
                continue;
            }
            if (isAdvised?.Invoke(listed.Name, listed.Url) == true)
            {
                plan.Skipped.Add(new PlanSkip(listed.Name, label, PlanSkipReason.Advised, AdvisedId: listed.Name, AdvisedUrl: listed.Url));
                refused.Add(listed.Name);
                continue;
            }
            var requested = new List<(string, string)>();
            if (SemVer.TryParse(listed.Version, out _))
            {
                requested.Add((listed.Name, $"^{listed.Version}"));
            }
            requested.AddRange(installed.Where(i => !i.Key.Equals(listed.Name, StringComparison.OrdinalIgnoreCase)));
            var resolution = resolver.Resolve(catalog, requested);
            if (resolution.Conflicts.Count > 0)
            {
                plan.Skipped.Add(new PlanSkip(listed.Name, label, PlanSkipReason.Conflict, string.Join("; ", resolution.Conflicts)));
                continue;
            }
            var main = resolution.Resolved.GetValueOrDefault(listed.Name);
            if (main is null && string.IsNullOrWhiteSpace(listed.Url) && !SemVer.TryParse(listed.Version, out _))
            {
                plan.Skipped.Add(new PlanSkip(listed.Name, label, PlanSkipReason.Missing));
                continue;
            }
            var dependencies = resolution.Resolved.Where(r => !r.Key.Equals(listed.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var blocked = dependencies.FirstOrDefault(d => !Provided(d.Key) && (refused.Contains(d.Key) || isAdvised?.Invoke(d.Key, d.Value.Url) == true));
            if (blocked.Value is not null)
            {
                refused.Add(blocked.Key);
                plan.Skipped.Add(new PlanSkip(listed.Name, label, PlanSkipReason.NeedsAdvised, blocked.Value.DisplayName, blocked.Key, blocked.Value.Url));
                continue;
            }
            items[listed.Name] = new BatchPackage { Id = listed.Name, Label = label, Entry = main ?? listed, Direct = true };
            dependenciesOf[listed.Name] = dependencies.Select(d => d.Key).ToList();
            foreach (var (name, version) in dependencies)
            {
                if (directIds.Contains(name) || Provided(name) || manifest.Dependencies.Keys.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    plan.PresentDependencies.Add((name, listed.Name));
                    continue;
                }
                if (!items.TryGetValue(name, out var dependency))
                {
                    items[name] = dependency = new BatchPackage { Id = name, Label = string.IsNullOrWhiteSpace(version.DisplayName) ? name : version.DisplayName, Entry = version };
                }
                dependency.NeededBy.Add(listed.Name);
            }
        }

        var ordered = InstallOrder.DependenciesFirst(items.Values.ToList(), i => i.Id,
            id => dependenciesOf.GetValueOrDefault(id) ?? InstallOrder.DependencyIds(items.GetValueOrDefault(id)?.Entry ?? latest.GetValueOrDefault(id)));
        plan.Install.AddRange(ordered);
        return plan;
    }

    /// <summary>
    /// Fetches every package in parallel (at most the configured number at once), then applies the fetched ones together.
    /// Reviews run one at a time. A package <paramref name="sequential"/> picks, one without a git URL, one whose URL is a release page
    /// and one whose tree isn't a package come back as <see cref="BatchOutcome.Sequential"/> for the caller's one-by-one install.
    /// </summary>
    public async Task<IReadOnlyList<BatchPackageResult>> InstallAsync(BasisInstall install, IReadOnlyList<BatchPackage> packages,
        Action<BatchPackage, BatchPhase>? onProgress = null, Func<BatchPackage, bool>? sequential = null, CancellationToken ct = default,
        Func<Func<Task>, Task>? applyGate = null)
    {
        var results = new BatchPackageResult?[packages.Count];
        var fetched = new FetchedClone?[packages.Count];
        using var slots = new SemaphoreSlim(_concurrency);
        using var reviews = new SemaphoreSlim(1);
        var progressGate = new object();
        void Report(BatchPackage package, BatchPhase phase)
        {
            if (onProgress is null)
            {
                return;
            }
            lock (progressGate)
            {
                onProgress(package, phase);
            }
        }

        async Task FetchAsync(int index)
        {
            var package = packages[index];
            if (sequential?.Invoke(package) == true)
            {
                results[index] = new BatchPackageResult(package, BatchOutcome.Sequential);
                return;
            }
            await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Report(package, BatchPhase.Fetching);
                var url = package.ResolveUrlAsync is null ? null : await package.ResolveUrlAsync(ct).ConfigureAwait(false);
                url ??= package.GitUrl ?? package.Entry?.Url;
                if (string.IsNullOrWhiteSpace(url) || UpmGitUrl.Parse(url) is not { } parsed || parsed is { IsGitHub: true, FromReleasePage: true })
                {
                    results[index] = new BatchPackageResult(package, BatchOutcome.Sequential, Url: url);
                    return;
                }
                Func<PackageReview, Task<bool>>? review = package.Review is null ? null : async r =>
                {
                    await reviews.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        return await package.Review(r).ConfigureAwait(false);
                    }
                    finally
                    {
                        reviews.Release();
                    }
                };
                var (clone, result) = await _mounts.FetchCloneAsync(install, package.Id, url, null, ct, false, review).ConfigureAwait(false);
                if (clone is not null)
                {
                    fetched[index] = clone;
                    results[index] = new BatchPackageResult(package, BatchOutcome.Added, Url: clone.MountedValue);
                    Report(package, BatchPhase.Fetched);
                    return;
                }
                results[index] = result.NotAPackage ? new BatchPackageResult(package, BatchOutcome.Sequential, result.Error, url)
                    : result.Declined ? new BatchPackageResult(package, BatchOutcome.Declined, result.Error, url)
                    : new BatchPackageResult(package, BatchOutcome.Failed, result.Error, url);
                if (results[index]!.Outcome == BatchOutcome.Failed)
                {
                    Report(package, BatchPhase.Failed);
                }
            }
            catch (PackageDeclinedException ex)
            {
                results[index] = new BatchPackageResult(package, BatchOutcome.Declined, ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                DiagnosticLog.Write($"Fetching {package.Id} for a batch install", ex);
                results[index] = new BatchPackageResult(package, BatchOutcome.Failed, ex.Message);
                Report(package, BatchPhase.Failed);
            }
            finally
            {
                slots.Release();
            }
        }

        try
        {
            await Task.WhenAll(Enumerable.Range(0, packages.Count).Select(FetchAsync)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var clone in fetched.OfType<FetchedClone>())
            {
                MountService.Discard(clone);
            }
            throw;
        }

        var ready = fetched.OfType<FetchedClone>().ToList();
        try
        {
            if (applyGate is null)
            {
                await _mounts.ApplyClonesAsync(install, ready, ct).ConfigureAwait(false);
            }
            else
            {
                await applyGate(() => _mounts.ApplyClonesAsync(install, ready, ct)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            DiagnosticLog.Write($"Adding {ready.Count} fetched packages to {install.UnityProjectPath}", ex);
            for (var i = 0; i < packages.Count; i++)
            {
                if (fetched[i] is not null)
                {
                    results[i] = new BatchPackageResult(packages[i], BatchOutcome.Failed, ex.Message);
                    Report(packages[i], BatchPhase.Failed);
                }
            }
            return results.Select(r => r!).ToList();
        }

        var added = results.Where(r => r?.Outcome == BatchOutcome.Added).Select(r => r!.Package).ToList();
        var addedIds = added.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var package in added)
        {
            if (package.Direct)
            {
                BasisPackagesStore.MarkDirect(install.UnityProjectPath, package.Id);
            }
            foreach (var dependent in package.NeededBy.Where(addedIds.Contains))
            {
                BasisPackagesStore.MarkNeededBy(install.UnityProjectPath, package.Id, dependent, installedForIt: !package.Direct);
            }
            Report(package, BatchPhase.Applied);
        }
        return results.Select(r => r!).ToList();
    }

    /// <summary>Records that each already-present dependency is needed by a package the batch added.</summary>
    public static void MarkPresentDependencies(BasisInstall install, PackageListPlan plan, IEnumerable<BatchPackageResult> results)
    {
        var added = results.Where(r => r.Outcome == BatchOutcome.Added).Select(r => r.Package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, neededBy) in plan.PresentDependencies.Where(d => added.Contains(d.NeededBy)))
        {
            BasisPackagesStore.MarkNeededBy(install.UnityProjectPath, id, neededBy, installedForIt: false);
        }
    }
}
