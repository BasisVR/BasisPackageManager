using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed partial class BpmService
{
    public Task<BpmTemplatePlan> PlanTemplateAsync(string projectPath, string checkoutName, string toCommit, CancellationToken ct = default)
    {
        var engine = _projects.Resolve(projectPath);
        return PlanTemplateAsync(engine, projectPath, checkoutName, toCommit, ct);
    }

    private Task<BpmTemplatePlan> PlanTemplateAsync(ProjectEngine engine, string projectPath, string checkoutName, string toCommit, CancellationToken ct) =>
        engine.Templates?.PlanAsync(_git, engine.Layout(projectPath), checkoutName, toCommit, ct)
            ?? Task.FromResult(BpmTemplatePlan.None);
    public BpmResult ApplyTemplate(string projectPath, BpmTemplatePlan plan)
    {
        var engine = _projects.Resolve(projectPath);
        return ApplyTemplate(engine, projectPath, plan);
    }

    private BpmResult ApplyTemplate(ProjectEngine engine, string projectPath, BpmTemplatePlan plan)
    {
        var layout = engine.Layout(projectPath);
        if (engine.Templates is null || BpmStore.ReadManifest(layout).Checkouts?.GetValueOrDefault(plan.Checkout) is not { } checkout)
            return new(false, [new(BpmIssueLevel.Error, plan.Checkout, $"No project template is available for {plan.Checkout}.")], []);
        return engine.Templates.Apply(layout, plan, checkout);
    }

    public Task<BpmResult> InitAsync(string projectPath, bool followsTemplate, string url, string? rev, IReadOnlyCollection<string>? packages,
        bool copyTemplate, Action<string>? progress = null, CancellationToken ct = default, ProjectEngine? engine = null) =>
        InitAsync(ProjectInitialization.Create(projectPath, engine, url, rev, packages, followsTemplate, copyTemplate), progress, ct);

    public async Task<BpmResult> InitAsync(ProjectInitialization request, Action<string>? progress = null, CancellationToken ct = default)
    {
        var projectPath = request.ProjectPath;
        if (request.Fork is { } fork && (!_git.CanFetch(fork.Url) || Blank(fork.Branch) is null ||
            !GitUrlPolicy.IsSafeRef(fork.Branch) || fork.Edits.Count == 0))
            return new(false, [new(BpmIssueLevel.Error, ProjectFork.CheckoutName,
                "A fork requires a valid repository, branch and at least one package to edit.")], []);
        var existing = _projects.Identify(projectPath);
        var requestedUrl = Blank(request.Url);
        var engine = request.Engine ?? existing;
        GitService.RemoteTreeStage? stagedSource = null;
        if (engine is null)
        {
            var basis = _projects.DefaultEngine.Basis;
            if (request.Revision is not null) requestedUrl ??= Blank(basis.Url);
            var revision = requestedUrl is null ? null : basis.RevisionFor(requestedUrl, request.Revision);
            if (requestedUrl is not null) progress?.Invoke("Detecting the project engine from the Basis repository…");
            if (requestedUrl is not null && _projects.Engines.Count > 1)
            {
                var parent = Directory.GetParent(Path.GetFullPath(projectPath))?.FullName ?? Path.GetTempPath();
                var stagePath = Path.Combine(parent, ".basispm-source-stage-" + Guid.NewGuid().ToString("N"));
                var detection = await _projects.DetectBasisEngineWithSourceAsync(_git, requestedUrl, revision, stagePath, ct).ConfigureAwait(false);
                engine = detection.Engine ?? _projects.DefaultEngine;
                stagedSource = detection.Source;
            }
            else engine = _projects.DefaultEngine;
        }
        var layout = engine.Layout(projectPath);
        var template = request.TemplateFor(engine);
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        BpmResult Fail(string message) => new(false, [new(BpmIssueLevel.Error, engine.Name, message)], done);
        void DiscardStage() { if (stagedSource is not null) FileRetry.DeleteDirectory(stagedSource.Repository); }
        bool Step(BpmResult result)
        {
            done.AddRange(result.Done);
            issues.AddRange(result.Issues);
            return result.Ok;
        }

        if (!_projects.Engines.Contains(engine)) { DiscardStage(); return Fail($"Unknown project engine {engine.Name}."); }
        if (existing is not null && existing != engine) { DiscardStage(); return Fail($"{projectPath} already contains a {existing.Name} project."); }
        if (template != ProjectTemplateMode.None && engine.Templates is null)
            { DiscardStage(); return Fail($"{engine.Name} does not support copying a Basis project template."); }
        if (BpmStore.Exists(layout))
        {
            DiscardStage();
            if (request.Fork is { } retryFork && existing == engine)
                return await ResumeForkAsync(engine, projectPath, retryFork, requestedUrl, request.Revision, progress, ct).ConfigureAwait(false);
            return Fail($"{projectPath} already has a package manifest.");
        }
        if (existing is null && !engine.Setup.CanCreateAt(layout))
            { DiscardStage(); return Fail($"Choose an empty folder or an existing {engine.Name} project."); }

        var url = requestedUrl ?? engine.Basis.Url;
        var (seed, errors) = await PrepareSourceAsync(engine, layout, DefaultCheckoutName, url, request.Revision ?? stagedSource?.Revision,
            request.Packages, primary: true, template, progress, ct, stagedSource).ConfigureAwait(false);
        if (seed is null) return new(false, errors, done);
        var manifest = new BpmManifest
        {
            Settings = template == ProjectTemplateMode.Follow ? new BpmSettings { Template = DefaultCheckoutName } : null,
            Checkouts = new(StringComparer.Ordinal) { [DefaultCheckoutName] = seed.Checkout },
        };
        var selected = request.Packages is { Count: > 0 } chosen ? chosen : seed.Packages.Keys.Order(StringComparer.Ordinal).ToList();
        foreach (var id in selected) manifest.Packages[id] = new() { Version = "checkout:" + DefaultCheckoutName };

        Directory.CreateDirectory(projectPath);
        if (existing is null && !Step(await engine.Setup.CreateAsync(seed, manifest, ct).ConfigureAwait(false)))
            return new(false, issues, done);
        BpmStore.Save(layout, manifest, new BpmLock());
        done.Add($"Wrote {BpmStore.ManifestFileName}: Basis pinned at {Short(seed.Commit)}, {manifest.Packages.Count} package(s).");
        if (!Step(await ResolveAsync(engine, projectPath, null, false, progress, ct).ConfigureAwait(false)) ||
            !Step(await RestoreAsync(engine, projectPath, progress, ct).ConfigureAwait(false)))
            return new(false, issues, done);

        if (template != ProjectTemplateMode.None && engine.Templates is { } templates &&
            !Step(await CopyTemplateAsync(engine, templates, seed, manifest, progress, ct).ConfigureAwait(false)))
            return new(false, issues, done);
        if (!Step(await engine.Setup.ConfigureAsync(seed, ct).ConfigureAwait(false))) return new(false, issues, done);
        var mounted = Step(await MountAsync(engine, projectPath, ct).ConfigureAwait(false));
        var gitReady = WriteStarterGitIgnore(engine, layout, done, issues);
        EnsureIgnored(engine, layout, done, issues, gitReady);
        if (!mounted || issues.Any(i => i.Level == BpmIssueLevel.Error)) return new(false, issues, done);
        if (request.Fork is { } tree && !Step(await AddWorkingTreeAsync(projectPath, ProjectFork.CheckoutName,
            tree.Url, tree.Branch, tree.Edits, progress: progress, ct: ct, engine: engine).ConfigureAwait(false)))
            return new(false, issues, done);
        return new(true, issues, done);
    }

    private async Task<BpmResult> ResumeForkAsync(ProjectEngine engine, string projectPath, ProjectFork fork,
        string? requestedUrl, string? requestedRevision, Action<string>? progress, CancellationToken ct)
    {
        var layout = engine.Layout(projectPath);
        var manifest = BpmStore.ReadManifest(layout);
        var primary = manifest.Checkouts?.GetValueOrDefault(DefaultCheckoutName);
        var locked = BpmStore.ReadLock(layout).Checkouts?.GetValueOrDefault(DefaultCheckoutName);
        if (primary is null || locked?.Commit is null || string.IsNullOrWhiteSpace(locked.Url))
            return new(false, [new(BpmIssueLevel.Error, DefaultCheckoutName,
                "The existing Basis pin is incomplete, so fork setup can't be resumed.")], []);
        if (Blank(requestedUrl) is { } url && !string.Equals(url, locked.Url, StringComparison.Ordinal))
            return new(false, [new(BpmIssueLevel.Error, DefaultCheckoutName,
                "The existing Basis pin uses a different repository URL, so fork setup can't be resumed with that source.")], []);
        if (Blank(requestedRevision) is { } revision)
        {
            var bare = layout.BareRepository(DefaultCheckoutName, primary);
            var commit = await FindCommitAsync(bare, revision, progress, ct).ConfigureAwait(false);
            if (commit is null || !string.Equals(commit, locked.Commit, StringComparison.Ordinal))
                return new(false, [new(BpmIssueLevel.Error, revision,
                    $"Fork setup can resume only at the existing Basis pin {Short(locked.Commit)}.")], []);
        }
        if (manifest.Checkouts?.GetValueOrDefault(ProjectFork.CheckoutName) is not { } checkout)
            return await AddWorkingTreeAsync(projectPath, ProjectFork.CheckoutName, fork.Url, fork.Branch,
                fork.Edits, progress: progress, ct: ct, engine: engine).ConfigureAwait(false);
        if (checkout.Kind != BpmHeld.WorkingTree || checkout.Branch != fork.Branch ||
            checkout.Url != fork.Url || fork.Edits.Any(id => manifest.Packages.GetValueOrDefault(id)?.Version != "checkout:" + ProjectFork.CheckoutName))
            return new(false, [new(BpmIssueLevel.Error, ProjectFork.CheckoutName,
                "A different fork checkout is already recorded. Remove it before retrying setup with new fork details.")], []);
        return await RelockAndMountAsync(engine, projectPath, [], true, progress, ct).ConfigureAwait(false);
    }

    private async Task<BpmResult> CopyTemplateAsync(ProjectEngine engine, IProjectTemplates templates, ProjectSeed seed,
        BpmManifest manifest, Action<string>? progress, CancellationToken ct)
    {
        var layout = seed.Layout;
        var checkout = seed.Checkout;
        var folder = layout.Checkout(DefaultCheckoutName, checkout);
        var source = Path.Combine(folder, templates.CheckoutProjectFolder(checkout).Replace('/', Path.DirectorySeparatorChar));
        if (seed.Template == ProjectTemplateMode.Follow) return templates.Copy(layout.Root, source);

        // A one-time copy only needs the template folders while we read them.
        var locked = BpmStore.ReadLock(layout);
        var entry = locked.Checkouts![DefaultCheckoutName];
        var regular = engine.Checkouts.PinnedPaths(manifest, locked, DefaultCheckoutName, checkout);
        var expanded = regular.Union(templates.Folders(checkout), StringComparer.Ordinal).ToList();
        Task<GitResult> Restore(IReadOnlyList<string> folders) =>
            RestorePinnedAsync(engine, layout, DefaultCheckoutName, checkout, entry, folders, true, progress, ct);

        var widened = await Restore(expanded).ConfigureAwait(false);
        if (!widened.Ok) return new(false, [new(BpmIssueLevel.Error, DefaultCheckoutName, widened.Output)], []);
        var copied = templates.Copy(layout.Root, source);
        var narrowed = await Restore(regular).ConfigureAwait(false);
        if (narrowed.Ok) return copied;
        return new(false, [.. copied.Issues, new(BpmIssueLevel.Error, DefaultCheckoutName, narrowed.Output)], copied.Done);
    }

    private static bool WriteStarterGitIgnore(ProjectEngine engine, ProjectLayout layout, List<string> done, List<BpmIssue> issues)
    {
        if (engine.Setup.StarterGitIgnore is not { } ignore) return false;
        var path = Path.Combine(layout.Root, ".gitignore");
        if (File.Exists(path))
        {
            return false;
        }
        try
        {
            File.WriteAllText(path, ignore + $"\n# Basis Package Manager's checkouts, restored from {BpmStore.LockFileName}\n/{layout.WorkspaceName}/\n");
            done.Add($"Added Basis's {engine.Name} .gitignore, which also leaves out {layout.WorkspaceName}.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(new(BpmIssueLevel.Warning, ".gitignore", $"Couldn't write the project's .gitignore: {ex.Message}"));
            return false;
        }
    }

    private static void EnsureIgnored(ProjectEngine engine, ProjectLayout layout, List<string> done, List<BpmIssue> issues, bool gitReady = false)
    {
        var root = layout.Workspace;
        var name = layout.WorkspaceName;
        try
        {
            var ignoreFiles = BpmIgnore.Files(root);
            foreach (var written in BpmIgnore.Ensure(root))
            {
                done.Add($"Added {name} to {written}.");
            }
            if (ignoreFiles.Count == 0)
            {
                var start = gitReady ? "No version control was found here. The .gitignore is ready if you start using git; with another one," : "No version control was found here. If you add one,";
                issues.Add(new(BpmIssueLevel.Info, name, $"{start} ignore {name} and commit {TrackedFiles(engine, layout)}."));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(new(BpmIssueLevel.Warning, name, $"Couldn't add {name} to the ignore list: {ex.Message}"));
        }
    }

    public static string TrackedFiles(ProjectEngine engine, ProjectLayout layout)
    {
        var files = new[] { BpmStore.ManifestFileName, BpmStore.LockFileName }.Concat(engine.Setup.TrackedFiles(layout)).ToList();
        return string.Join(", ", files.SkipLast(1)) + " and " + files[^1];
    }

    public string? BasisCloneRoot(string projectPath)
    {
        var project = Path.GetFullPath(projectPath);
        var engine = _projects.Resolve(project);
        return BasisCloneRoot(engine, project);
    }

    private string? BasisCloneRoot(ProjectEngine engine, string project)
    {
        var layout = engine.Layout(project);
        if (!PackageIndex(engine).EmbeddedIds(layout).Any(k => k.StartsWith("com.basis.", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        var dir = new DirectoryInfo(project);
        for (var i = 0; i < 4 && dir is not null; i++, dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return dir.FullName;
            }
        }
        return null;
    }

    public BpmResult InitContributor(string projectPath)
    {
        var engine = _projects.Resolve(projectPath);
        var layout = engine.Layout(projectPath);
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        if (BpmStore.Exists(layout))
        {
            return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, BpmStore.ManifestFileName, $"{projectPath} already has a package manifest.") }, done);
        }
        if (BasisCloneRoot(engine, projectPath) is not { } clone)
        {
            return new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, DefaultCheckoutName, $"{projectPath} isn't a {engine.Name} project inside a clone of Basis. Clone Basis first (clone-basis), then set it up.") }, done);
        }
        var project = Path.GetFullPath(projectPath);
        var checkout = new BpmCheckout
        {
            Path = Path.GetRelativePath(project, clone).Replace('\\', '/'),
            Held = "inline",
            Packages = Path.GetRelativePath(clone, layout.Packages).Replace('\\', '/'),
        };
        var manifest = new BpmManifest { Checkouts = new Dictionary<string, BpmCheckout>(StringComparer.Ordinal) { [DefaultCheckoutName] = checkout } };
        BpmStore.Save(layout, manifest, new BpmLock());
        done.Add($"Wrote {BpmStore.ManifestFileName}. The Basis packages stay embedded in {layout.PackagesRelative} and come from this clone. Additional packages are mounted from {layout.WorkspaceName}.");
        engine.Setup.PrepareContributor(layout);
        EnsureIgnored(engine, layout, done, issues);
        return new BpmResult(!issues.Any(i => i.Level == BpmIssueLevel.Error), issues, done);
    }
}
