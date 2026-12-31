using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.Cli;

internal sealed partial class ConsoleApplication
{
    private const string BpmGroup = "Project files (bpm-manifest.json)";

    private BpmService Bpm => new(_git, _projects) { PackageLists = RegistryPackageListsAsync, Catalogs = async _ => await LoadCatalogAsync() };

    private async Task<IReadOnlyList<PackageList>?> RegistryPackageListsAsync(CancellationToken ct) => await _packageLists.TryLoadAsync((await _settings.LoadAsync()).CatalogUrl, ct);

    private IEnumerable<CliCommand> BpmCommands() => new List<CliCommand>
    {
        new()
        {
            Name = "init-project", Group = BpmGroup, Aliases = new[] { "init", "create-project" },
            Summary = "Start an engine project that takes Basis from BPM",
            Usage = new[] { "init-project <folder> [--content|--game] [--engine <name>] [--at <commit|branch>] [--packages <id>[,<id>]] [--preset <id>] [--copy-template] [--basis <git-url>]", "init-project <folder> --fork <git-url> --branch <branch> --edit <id>[,<id>] [--content|--game] [--engine <name>] [--at <rev>]", "init-project <folder> --contributor [--engine <name>] [--at <branch>] [--basis <git-url>]" },
            Details = "Writes bpm-manifest.json with Basis pinned to a commit hash, stores its sparse checkout in the selected engine's workspace, locks the packages and mounts them using the engine's project format. "
                + "Unity uses .basisdev and Packages/manifest.json. --content (Unity avatars, worlds, props) copies the Basis Assets and ProjectSettings and keeps them following Basis; every Basis package is listed. "
                + "--game (or --app, for application developers) leaves project files to you: list the Basis packages you want with --packages and their dependencies come along. In an existing Unity project it says which layers and tags "
                + "Basis expects instead of touching ProjectSettings. --copy-template copies the Unity template once for a new game. --fork carries a fork of Basis: the packages named with --edit come from a working tree of your fork on --branch, rebased onto the pin, and the rest from the pin. "
                + "--contributor makes a full clone of Basis (or your fork) instead, the project you send PRs from; "
                + "in an existing clone it writes a manifest for additional packages and leaves the Basis packages embedded. --preset adds a preset, such as basis-labs, once the project is set up. "
                + "Commit bpm-manifest.json, bpm-lock.json and the engine's project manifest. A project without a .gitignore gets the engine's ignore rules, even outside git, so it's ready if you start using git.",
            Options = new[]
            {
                new CliOption("--content", "Unity: Assets, ProjectSettings and editor version follow Basis"), new CliOption("--game", "Keep project files owned by this project (the default)"), new CliOption("--app", "The same as --game"),
                new CliOption("--at", "Basis commit or branch to pin (developer by default)", "<rev>"), new CliOption("--packages", "Basis packages to use", "<ids>"),
                new CliOption("--copy-template", "Unity: copy Basis Assets and ProjectSettings once"), new CliOption("--basis", "Basis repository to use", "<git-url>"),
                new CliOption("--engine", "Override engine auto-detection (Unity is the fallback)", "<name>", ValueKind: ArgKind.Engine),
                new CliOption("--contributor", "Clone all of Basis to work on Basis itself"),
                new CliOption("--fork", "Your fork of Basis, held as a working tree", "<git-url>"),
                new CliOption("--branch", "Branch of the working tree", "<branch>"), new CliOption("--edit", "Basis packages to take from the working tree", "<ids>"),
                new CliOption("--preset", "Preset to add, such as basis-labs", "<id>", ValueKind: ArgKind.Preset),
            },
            Args = new[] { ArgKind.Path },
            Examples = new[]
            {
                new CliExample("init-project D:\\Avatars\\Mine --content", "An avatar project that follows Basis"),
                new CliExample("init-project D:\\Game --game --packages com.basis.framework,com.basis.sdk", "Use two Basis packages in your own game"),
                new CliExample("init-project D:\\Game --game --fork https://github.com/me/Basis.git --branch my-game --edit com.basis.framework", "A game on a fork of Basis"),
                new CliExample("init-project D:\\Basis --contributor", "Clone Basis to work on it"),
                new CliExample("init-project D:\\Labs --game --preset basis-labs", "Basis with the Basis Labs packages"),
            },
            SeeAlso = new[] { "lock", "restore", "pin", "add-working-tree", "add-preset" },
            Run = InitProjectAsync,
        },
        new()
        {
            Name = "add-working-tree", Group = BpmGroup, Aliases = new[] { "fork-packages" }, Summary = "Take some packages from a branch you edit",
            Usage = new[] { "add-working-tree <name> --branch <branch> --packages <id>[,<id>] [--url <git-url>]", "add-working-tree <name> --path <folder> --packages <id>[,<id>]" },
            Details = "Adds a checkout held as a working tree to bpm-manifest.json and points the named packages at it, so they replace the upstream copies of the same name. "
                + "Without --path it's a second worktree of the default checkout's repository in the engine workspace, holding only those packages, on --branch of --url (the default checkout's url when left out). "
                + "A branch that isn't on the remote yet starts at the pin; push it before you commit the lock. With --path it mounts a checkout you keep elsewhere, which BPM only reads. "
                + "Two working trees of one repository need a branch each.",
            Options = new[]
            {
                new CliOption("--branch", "Branch to check out", "<branch>"), new CliOption("--packages", "Packages to take from it", "<ids>"),
                new CliOption("--url", "Repository of the branch", "<git-url>"), new CliOption("--path", "A checkout you keep outside the engine workspace", "<folder>"),
            },
            Examples = new[] { new CliExample("add-working-tree Edits --branch fix-ik --packages com.basis.eerie", "Edit com.basis.eerie on a topic branch") },
            SeeAlso = new[] { "remove-working-tree", "manifest", "contribute" },
            Run = AddWorkingTreeAsync,
        },
        new()
        {
            Name = "remove-working-tree", Group = BpmGroup, Summary = "Stop taking packages from a working tree",
            Usage = new[] { "remove-working-tree <name>" },
            Details = "Takes the checkout out of bpm-manifest.json, points its packages back at the default checkout, locks and mounts again. The folder stays on disk, since it can hold commits that were never pushed; delete it yourself.",
            SeeAlso = new[] { "add-working-tree" },
            Run = RemoveWorkingTreeAsync,
        },
        new()
        {
            Name = "add-source", Group = BpmGroup, Summary = "Pin packages from another repository",
            Usage = new[] { "add-source <name> --url <git-url> --packages <id>[,<id>] [--at <commit|branch|tag>]" },
            Details = "Adds a sparse, pinned checkout of another Basis-compatible repository without moving the main Basis pin. The named packages must not already be embedded or listed. The selected engine validates package contents and mounts them using its project format.",
            Options = new[]
            {
                new CliOption("--url", "Repository that contains the packages", "<git-url>"),
                new CliOption("--packages", "Packages to take from this source", "<ids>"),
                new CliOption("--at", "Commit, branch or tag to pin (HEAD by default)", "<rev>"),
            },
            SeeAlso = new[] { "lock", "restore", "add-working-tree", "manifest" },
            Run = AddSourceAsync,
        },
        new()
        {
            Name = "lock", Group = BpmGroup, Summary = "Write bpm-lock.json from bpm-manifest.json",
            Usage = new[] { "lock [--refresh]" },
            Details = "Resolves every enabled package in bpm-manifest.json, the packages its presets add, and the packages they need into bpm-lock.json: checkouts by commit, git sources by commit hash, with their depth and dependencies. "
                + "Dependencies come from bpmDependencies in each package.json (vpmDependencies is still read while packages move over), plus gitDependencies. A dependency that isn't listed comes from the "
                + "default checkout. Git sources keep their locked commit until --refresh, so a lock only moves when you ask.",
            Options = new[] { new CliOption("--refresh", "Look up branches and tags again instead of keeping locked commits") },
            SeeAlso = new[] { "restore", "mount", "manifest" },
            Run = LockAsync,
        },
        new()
        {
            Name = "presets", Group = BpmGroup, Json = true, Aliases = new[] { "list-presets" }, Summary = "List the presets the project can add",
            Usage = new[] { "presets" },
            Details = "A preset is a package list a project keeps in the presets of bpm-manifest.json, so its packages are locked as if the manifest listed them and follow the preset when it changes. "
                + "Presets come from the project's bpm-presets folder, the bpm-presets folder of the Basis checkout, and the package registry's lists marked as presets. Basis Labs comes first.",
            SeeAlso = new[] { "add-preset", "remove-preset", "manifest" },
            Run = ListPresetsAsync,
        },
        new()
        {
            Name = "add-preset", Group = BpmGroup, Summary = "Take a preset's packages into the project",
            Usage = new[] { "add-preset <id|file.json>" },
            Details = "Adds the preset to the presets of bpm-manifest.json, then locks, restores and mounts. An id is looked for in the project's bpm-presets folder, then the Basis checkout's, then the package registry; "
                + "a .json file is kept as a path relative to the project. A package the manifest lists itself wins over the preset, so give it a version there to override the preset's, "
                + "or \"enabled\": \"no\" to leave it out. file: paths in a preset start at the preset's folder. When two presets list one package, the first one wins.",
            Args = new[] { ArgKind.Preset },
            Examples = new[] { new CliExample("add-preset basis-labs", "Add the Basis Labs packages"), new CliExample("add-preset ../presets/team.json", "Add a preset file your team shares") },
            SeeAlso = new[] { "presets", "remove-preset", "disable-package" },
            Run = AddPresetAsync,
        },
        new()
        {
            Name = "remove-preset", Group = BpmGroup, Summary = "Stop taking a preset's packages",
            Usage = new[] { "remove-preset <id|file.json>" },
            Details = "Takes the preset out of bpm-manifest.json, then locks and mounts again, which removes the mount lines of the packages only that preset brought in. Packages the manifest lists itself stay.",
            Args = new[] { ArgKind.Preset },
            SeeAlso = new[] { "presets", "add-preset" },
            Run = RemovePresetAsync,
        },
        new()
        {
            Name = "mount", Group = BpmGroup, Summary = "Apply the engine's mount plan",
            Usage = new[] { "mount" },
            Details = "Applies every package in bpm-lock.json using the selected engine's project format. Unity writes file: entries in Packages/manifest.json. "
                + "Local overrides win on this machine. BPM removes mount entries for packages that are no longer locked and leaves entries it didn't write alone.",
            SeeAlso = new[] { "lock", "override" },
            Run = MountAsync,
        },
        new()
        {
            Name = "pin", Group = BpmGroup, Aliases = new[] { "update-project" }, Summary = "Move a pinned checkout to another commit",
            Usage = new[] { "pin [checkout] <commit|branch|tag> [--yes]" },
            Details = "Fetches the checkout's repository, pins bpm-manifest.json to the commit hash, locks, restores and mounts, and lists which packages changed so you know what to retest. "
                + "For Unity projects whose Assets and ProjectSettings follow the checkout, it shows incoming file changes before applying them and preserves local edits. "
                + "Without a checkout name it moves the default one (Basis). For a fork held as a working tree, rebase each fork branch onto the new pin yourself; 'manifest' says which fork is behind.",
            Options = new[] { Yes },
            Examples = new[] { new CliExample("pin Basis developer", "Move Basis to the newest developer commit"), new CliExample("pin developer", "The same, for the default checkout") },
            SeeAlso = new[] { "manifest", "lock" },
            Run = PinAsync,
        },
        new()
        {
            Name = "override", Group = BpmGroup, Json = true, Summary = "Load a package from a local folder on this machine",
            Usage = new[] { "override", "override <folder>", "override <package-id> <folder>", "override <package-id> --clear" },
            Details = "A local override mounts a package from a folder on this computer, such as your own clone of an add-on, instead of what bpm-lock.json says. It's kept in engine-local state "
                + "and never committed. With only a folder, the package is named by its package.json and mounted even when the project doesn't list it, which is how an add-on you're developing is loaded. "
                + "The engine's local mount state may change, so don't commit machine-specific overrides. Before a release, install the add-on into a clean project from its git URL.",
            Options = new[] { new CliOption("--clear", "Remove the override") },
            Args = new[] { ArgKind.Package, ArgKind.Path },
            SeeAlso = new[] { "mount", "server-link" },
            Run = OverrideAsync,
        },
        new()
        {
            Name = "enable-package", Group = BpmGroup, Summary = "Mount a package bpm-manifest.json turned off",
            Usage = new[] { "enable-package <package-id>" },
            Details = "Sets enabled back to yes in bpm-manifest.json, then locks and mounts again.",
            Args = new[] { ArgKind.Package }, SeeAlso = new[] { "disable-package" }, Run = values => SetEnabledAsync(values, true),
        },
        new()
        {
            Name = "disable-package", Group = BpmGroup, Summary = "Keep a package's checkout but stop mounting it",
            Usage = new[] { "disable-package <package-id>" },
            Details = "Sets enabled to no in bpm-manifest.json, then locks and mounts again. The checkout stays, so turning it back on doesn't download anything; useful while troubleshooting or when two repositories provide the same package. "
                + "A package a preset brings in gets an entry with only \"enabled\": \"no\", which enable-package removes again.",
            Args = new[] { ArgKind.Package }, SeeAlso = new[] { "enable-package" }, Run = values => SetEnabledAsync(values, false),
        },
        new()
        {
            Name = "embed-package", Group = BpmGroup, Aliases = new[] { "patch-package" }, Summary = "Copy a locked package into the project to patch it",
            Usage = new[] { "embed-package <package-id>" },
            Details = "For a short-lived patch to a Basis package in a project that owns its package folder. Copies the package from its checkout into the engine's package folder, where your version control records it, "
                + "points bpm-manifest.json at that folder and notes the commit it was copied from, so the copy can be diffed against upstream later and sent back. Its mount line is removed. "
                + "Edits made in a pinned checkout never reach a teammate, so patch a copy instead. For long-lived patches, use a fork held as a working tree.",
            Args = new[] { ArgKind.Package }, SeeAlso = new[] { "lock", "contribute" }, Run = EmbedAsync,
        },
        new()
        {
            Name = "app-config", Group = BpmGroup, Json = true, Aliases = new[] { "app" }, Summary = "Unity app name, id and Basis features",
            Usage = new[] { "app-config", "app-config init [--name <name>] [--company <name>] [--identifier <id>] [--version <x.y.z>]", "app-config get <key>", "app-config set <key> <value>", "app-config unset <key>", "app-config apply" },
            Details = "basis.config.json sits next to bpm-manifest.json and holds what makes the project its own app: productName, companyName, identifier (one reverse-domain id for every platform) and version, "
                + "plus features (Basis parts to turn on or off, such as \"mainMenu\": false) and settings (the starting value of a Basis setting, by its key). Commit it. "
                + "Without arguments it shows the file and what's wrong with it, such as an identifier still set to Basis's own, which makes two apps install over each other and share saved settings. "
                + "apply writes the name, company, identifier and version into ProjectSettings with Unity closed; with Unity open, Basis applies the file itself when it changes. "
                + "When ProjectSettings follows the Basis template, template updates keep your values instead of Basis's.",
            Options = new[]
            {
                new CliOption("--name", "productName for init", "<name>"), new CliOption("--company", "companyName for init", "<name>"),
                new CliOption("--identifier", "identifier for init", "<id>"), new CliOption("--version", "version for init", "<x.y.z>"),
            },
            Examples = new[]
            {
                new CliExample("app-config init --name MyApp --identifier com.myapp.app", "Give the project its own name and id"),
                new CliExample("app-config set features.mainMenu off", "Ship your own UI instead of the Basis menu"),
                new CliExample("app-config set settings.mainvolume 50", "Start the main volume at 50"),
                new CliExample("app-config apply", "Write the name and id into ProjectSettings"),
            },
            SeeAlso = new[] { "manifest", "init-project" },
            Run = AppConfigAsync,
        },
        new()
        {
            Name = "manifest", Group = BpmGroup, Json = true, Summary = "Show checkouts, mounts and what's out of date",
            Usage = new[] { "manifest" },
            Details = "Lists the checkouts in the engine workspace with how each is held (pinned, working tree or inline) and where it is, the mount each locked package uses and the preset that brought it in, and anything that needs doing: "
                + "a stale lock, a checkout off its pin, edits in a pinned checkout, a fork that isn't rebased onto the pin, a client and Basis Server lock that disagree, or active local overrides.",
            SeeAlso = new[] { "lock", "restore", "mount" },
            Run = ManifestStatusAsync,
        },
    };

    private async Task<string> BpmProjectAsync()
    {
        if (_commandProject is { } raw && Directory.Exists(FullPath(raw))) return ProjectFolderOf(FullPath(raw));
        if (_commandProject is null && _sessionProject is null && Environment.GetEnvironmentVariable("BASISPM_PROJECT") is not { Length: > 0 })
            for (var folder = new DirectoryInfo(Environment.CurrentDirectory); folder is not null; folder = folder.Parent)
                if (File.Exists(Path.Combine(folder.FullName, BpmStore.ManifestFileName))) return folder.FullName;
        return (await LoadInstallAsync()).ProjectPath;
    }

    private string ProjectFolderOf(string folder) => _projects.ResolveProjectFolder(folder);

    private BasisInstall? ListedPackageInstall(string project)
    {
        var engine = _projects.Resolve(project);
        if (engine.Mounts.ReadListedPackages(engine.Layout(project)) is not { } manifest)
            return null;
        var repo = FindRepoRoot(project, project);
        return new BasisInstall
        {
            RepoRoot = repo, ProjectPath = project, Name = Path.GetFileName(project),
            IsGitRepo = _git.IsGitRepo(repo), HasProject = true, Engine = engine, Manifest = manifest,
        };
    }

    private static void Report(BpmResult result)
    {
        foreach (var line in result.Done.Where(d => d.Length > 0)) Out.Success(line);
        Report(result.Issues);
    }

    private static void Report(IEnumerable<BpmIssue> issues)
    {
        foreach (var issue in issues)
        {
            switch (issue.Level)
            {
                case BpmIssueLevel.Error: Out.Error(issue.Message); break;
                case BpmIssueLevel.Warning: Out.Warning(issue.Message); break;
                default: Out.Hint(issue.Message); break;
            }
        }
    }

    private static void ThrowIfFailed(BpmResult result)
    {
        if (!result.Ok) throw new InvalidOperationException("Some steps didn't finish; see the messages above.");
    }

    private async Task InitProjectAsync(List<string> values)
    {
        var options = values.ToList();
        var content = TakeFlag(options, "--content");
        var game = TakeFlag(options, "--game") | TakeFlag(options, "--app");
        var copy = TakeFlag(options, "--copy-template");
        var engineName = TakeValue(options, "--engine");
        var engine = engineName is null ? null : _projects.Find(engineName) ?? throw new UsageException($"Unknown project engine '{engineName}'.");
        var at = TakeValue(options, "--at");
        var url = TakeValue(options, "--basis");
        var packages = TakeValue(options, "--packages")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var contributor = TakeFlag(options, "--contributor") | TakeFlag(options, "--framework-developer");
        var fork = TakeValue(options, "--fork");
        var branch = TakeValue(options, "--branch");
        var edit = TakeValue(options, "--edit")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var preset = TakeValue(options, "--preset");
        Expect(options, 1, 1, "the project folder");
        if (contributor)
        {
            if (content || game || copy || packages is not null || fork is not null || branch is not null || edit is not null) throw new UsageException("--contributor clones all of Basis, so it takes only --engine, --at, --basis and --preset.");
            var existing = _projects.ResolveProjectFolder(FullPath(options[0]));
            if (Bpm.BasisCloneRoot(existing) is not null)
            {
                if (engine != null && _projects.Resolve(existing) != engine) throw new UsageException($"Expected a {engine.Name} project.");
                var written = Bpm.InitContributor(existing);
                Report(written);
                ThrowIfFailed(written);
                if (preset is not null) await ApplyPresetAsync(existing, preset);
                Out.Hint($"Commit {BpmStore.ManifestFileName}. Packages you add go in it, and {_projects.Layout(existing).WorkspaceName} stays ignored.");
                return;
            }
            if (preset is not null) throw new UsageException("--preset needs a manifest to go in. Clone Basis first, then run init-project --contributor --preset in the clone, or add-preset there.");
            var clone = new List<string> { options[0] };
            if (at is not null) clone.Add(at);
            if (url is not null) clone.AddRange(new[] { "--basis", url });
            await CloneBasisAsync(clone, engine);
            return;
        }
        if (content && game) throw new UsageException("Pick --content or --game, not both.");
        if (content && copy) throw new UsageException("--content already copies the template.");
        if (fork is not null && (branch is null || edit is not { Length: > 0 })) throw new UsageException("--fork needs --branch and --edit: which branch of the fork, and which packages it changes.");
        if (edit is not null && branch is null) throw new UsageException("--edit needs --branch, the branch the edits go on.");
        if (fork is null && (branch is not null || edit is not null)) throw new UsageException("--branch and --edit go with --fork.");
        var project = FullPath(options[0]);
        BpmResult result = null!;
        var initialization = ProjectInitialization.Create(project, engine, url, at, packages, content, copy,
            fork: fork is null ? null : new ProjectFork(fork, branch, edit!));
        await RunOperationAsync(async ct => result = await Bpm.InitAsync(initialization, Out.Progress, ct), "Setting up the project" + Out.Ellipsis);
        Report(result);
        ThrowIfFailed(result);
        if (preset is not null) await ApplyPresetAsync(project, preset);
        var selectedEngine = _projects.Resolve(project);
        var layout = selectedEngine.Layout(project);
        var projectManifest = Path.GetRelativePath(project, Path.Combine(project, selectedEngine.ManifestRelativePath));
        Out.Hint($"Commit {BpmStore.ManifestFileName}, {BpmStore.LockFileName}{(BasisConfigService.Exists(project) ? ", " + BasisConfigService.FileName : "")} and {projectManifest}. Never commit {layout.WorkspaceName}.");
    }

    private async Task LockAsync(List<string> values)
    {
        var options = values.ToList();
        var refresh = TakeFlag(options, "--refresh");
        Expect(options, 0, 0, "");
        var project = await BpmProjectAsync();
        var catalog = await LoadCatalogAsync();
        BpmResult result = null!;
        await RunOperationAsync(async ct => result = await Bpm.ResolveAsync(project, catalog, refresh, Out.Progress, ct), "Locking" + Out.Ellipsis);
        Report(result);
        ThrowIfFailed(result);
    }

    private async Task MountAsync(List<string> values)
    {
        Expect(values, 0, 0, "");
        var project = await BpmProjectAsync();
        BpmResult result = null!;
        await RunOperationAsync(async ct => result = await Bpm.MountAsync(project, ct));
        Report(result);
        ThrowIfFailed(result);
    }

    private async Task RestoreProjectAsync(bool noSwitch, bool assumeYes)
    {
        var project = await BpmProjectAsync();
        var layout = _projects.Layout(project);
        var hasManifest = BpmStore.Exists(layout);
        var steps = new List<BpmResult>();
        if (hasManifest)
        {
            BpmResult checkouts = null!;
            await RunOperationAsync(async ct => checkouts = await Bpm.RestoreAsync(project, Out.Progress, ct), "Restoring the checkouts" + Out.Ellipsis);
            Report(checkouts);
            steps.Add(checkouts);
        }
        if (ListedPackageInstall(project) is { } install)
        {
            var catalog = await LoadCatalogAsync();
            BasisDevResult clones = null!;
            _basisDev.ApproveUpdate = ListedReview(catalog, assumeYes);
            try { await RunOperationAsync(async ct => clones = await _basisDev.RestoreAllAsync(install, !noSwitch, Out.Progress, ct), "Restoring the listed packages" + Out.Ellipsis); }
            finally { _basisDev.ApproveUpdate = null; }
            if (clones.Ok) Out.Success(clones.Message);
            else Out.Error(clones.Message);
            steps.Add(new BpmResult(clones.Ok, Array.Empty<BpmIssue>(), Array.Empty<string>()));
        }
        if (hasManifest && Bpm.CanMount(project))
        {
            BpmResult mounted = null!;
            await RunOperationAsync(async ct => mounted = await Bpm.MountAsync(project, ct));
            Report(mounted);
            steps.Add(mounted);
        }
        if (steps.Any(s => !s.Ok)) throw new InvalidOperationException("Some packages couldn't be restored; see the messages above.");
    }

    private async Task PinAsync(List<string> values)
    {
        var options = values.ToList();
        var assumeYes = TakeFlag(options, "--yes") | TakeFlag(options, "-y");
        Expect(options, 1, 2, "a commit, branch or tag");
        var project = await BpmProjectAsync();
        var layout = _projects.Layout(project);
        var (name, rev) = options.Count == 2 ? (options[0], options[1])
            : (BpmService.DefaultCheckout(BpmStore.ReadManifest(layout)) ?? throw new UsageException($"{BpmStore.ManifestFileName} has no default checkout; name the checkout to move."), options[0]);
        if (!GitUrlPolicy.IsSafeRef(rev)) throw new UsageException($"'{rev}' isn't a valid git ref.");
        var before = BpmStore.ReadManifest(layout).Checkouts?.GetValueOrDefault(name)?.Commit;
        BpmResult moved = null!;
        await RunOperationAsync(async ct => moved = await Bpm.MovePinAsync(project, name, rev, Out.Progress, ct), $"Moving {name}" + Out.Ellipsis);
        Report(moved);
        ThrowIfFailed(moved);
        var after = BpmStore.ReadManifest(layout).Checkouts![name].Commit!;
        BpmTemplatePlan plan = BpmTemplatePlan.None;
        await RunOperationAsync(async ct => plan = await Bpm.PlanTemplateAsync(project, name, after, ct), "Comparing the template" + Out.Ellipsis);
        if (!plan.IsEmpty)
        {
            Out.Heading($"Assets and ProjectSettings follow {name}. Moving the pin changes:");
            Out.Table(plan.Changes.Select(c => new[] { new Span(c.Kind.ToString(), c.Kind == BpmTemplateChangeKind.Conflict ? Tone.Warn : Tone.Dim), new Span(c.Path), new Span(c.Reason, Tone.Dim) }).ToList());
            bool apply;
            try { apply = assumeYes || Confirm("Apply these changes?"); }
            catch
            {
                BpmStore.Update(layout, (manifest, _) => manifest.Checkouts![name].Commit = before);
                throw;
            }
            if (!apply)
            {
                BpmStore.Update(layout, (manifest, _) => manifest.Checkouts![name].Commit = before);
                Out.Hint($"Nothing changed; {name} stays at {BpmService.Short(before)}.");
                return;
            }
        }
        var catalog = await LoadCatalogAsync();
        BpmResult locked = null!, restored = null!, mounted = null!;
        await RunOperationAsync(async ct => locked = await Bpm.ResolveAsync(project, catalog, false, Out.Progress, ct), "Locking" + Out.Ellipsis);
        Report(locked);
        ThrowIfFailed(locked);
        await RunOperationAsync(async ct => restored = await Bpm.RestoreAsync(project, Out.Progress, ct), "Restoring" + Out.Ellipsis);
        Report(restored);
        ThrowIfFailed(restored);
        if (!plan.IsEmpty)
        {
            var applied = Bpm.ApplyTemplate(project, plan);
            Report(applied);
        }
        await RunOperationAsync(async ct => mounted = await Bpm.MountAsync(project, ct));
        Report(mounted);
        ThrowIfFailed(mounted);
    }

    private async Task OverrideAsync(List<string> values)
    {
        var options = values.ToList();
        var clear = TakeFlag(options, "--clear");
        var project = await BpmProjectAsync();
        var layout = _projects.Layout(project);
        if (options.Count == 0 && !clear)
        {
            var overrides = BpmStore.ReadLocal(layout).Overrides ?? new Dictionary<string, string>();
            if (Out.JsonMode) { Out.Json(overrides); return; }
            if (overrides.Count == 0) { Out.Say(new Span("No local overrides.", Tone.Dim)); return; }
            Out.Table(overrides.Select(o => new[] { new Span(o.Key, Tone.Bold), new Span(o.Value) }).ToList());
            return;
        }
        if (!clear && options.Count == 1 && File.Exists(Path.Combine(FullPath(options[0]), "package.json")))
        {
            var added = Bpm.AddLocalPackage(project, FullPath(options[0]));
            Out.Success($"{added} loads from {FullPath(options[0])} on this machine.");
            BpmResult mountedLocal = null!;
            await RunOperationAsync(async ct => mountedLocal = await Bpm.MountAsync(project, ct));
            Report(mountedLocal);
            ThrowIfFailed(mountedLocal);
            return;
        }
        Expect(options, clear ? 1 : 2, clear ? 1 : 2, clear ? "a package id" : "a package id and a folder");
        Bpm.SetOverride(project, options[0], clear ? null : FullPath(options[1]));
        Out.Success(clear ? $"{options[0]} is mounted from the lock again." : $"{options[0]} loads from {FullPath(options[1])} on this machine.");
        BpmResult mounted = null!;
        await RunOperationAsync(async ct => mounted = await Bpm.MountAsync(project, ct));
        Report(mounted);
        ThrowIfFailed(mounted);
    }

    private async Task AddWorkingTreeAsync(List<string> values)
    {
        var options = values.ToList();
        var branch = TakeValue(options, "--branch");
        var url = TakeValue(options, "--url");
        var path = TakeValue(options, "--path");
        var packages = TakeValue(options, "--packages")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? throw new UsageException("Name the packages with --packages.");
        Expect(options, 1, 1, "a checkout name");
        if (path is not null && url is not null)
        {
            throw new UsageException("--path mounts a checkout you already have, so it takes no --url.");
        }
        var project = await BpmProjectAsync();
        BpmResult result = null!;
        await RunOperationAsync(async ct => result = await Bpm.AddWorkingTreeAsync(project, options[0], url, branch, packages, path is null ? null : FullPath(path), Out.Progress, ct), $"Adding {options[0]}" + Out.Ellipsis);
        Report(result);
        ThrowIfFailed(result);
    }

    private async Task RemoveWorkingTreeAsync(List<string> values)
    {
        Expect(values, 1, 1, "a checkout name");
        var project = await BpmProjectAsync();
        BpmResult result = null!;
        await RunOperationAsync(async ct => result = await Bpm.RemoveWorkingTreeAsync(project, values[0], Out.Progress, ct), $"Removing {values[0]}" + Out.Ellipsis);
        Report(result);
        ThrowIfFailed(result);
    }

    private async Task AddSourceAsync(List<string> values)
    {
        var options = values.ToList();
        var url = TakeValue(options, "--url") ?? throw new UsageException("Name the source repository with --url.");
        var revision = TakeValue(options, "--at");
        var packages = TakeValue(options, "--packages")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ?? throw new UsageException("Name the packages with --packages.");
        Expect(options, 1, 1, "a checkout name");
        var project = await BpmProjectAsync();
        BpmResult result = null!;
        await RunOperationAsync(async ct => result = await Bpm.AddPinnedSourceAsync(project, options[0], url, revision, packages, Out.Progress, ct), $"Adding {options[0]}" + Out.Ellipsis);
        Report(result);
        ThrowIfFailed(result);
    }

    private async Task SetEnabledAsync(List<string> values, bool enabled)
    {
        Expect(values, 1, 1, "a package id");
        var project = await BpmProjectAsync();
        var catalog = await LoadCatalogAsync();
        BpmResult result = null!;
        await RunOperationAsync(async ct => result = await Bpm.ApplyEnabledAsync(project, values[0], enabled, catalog, Out.Progress, ct),
            "Locking" + Out.Ellipsis);
        Report(result);
        ThrowIfFailed(result);
        Out.Success($"{values[0]} is turned {(enabled ? "on" : "off")} in {BpmStore.ManifestFileName}.");
    }

    private async Task EmbedAsync(List<string> values)
    {
        Expect(values, 1, 1, "a package id");
        var project = await BpmProjectAsync();
        var embedded = Bpm.Embed(project, values[0]);
        Report(embedded);
        ThrowIfFailed(embedded);
        var catalog = await LoadCatalogAsync();
        BpmResult locked = null!, restored = null!, mounted = null!;
        await RunOperationAsync(async ct => locked = await Bpm.ResolveAsync(project, catalog, false, Out.Progress, ct), "Locking" + Out.Ellipsis);
        Report(locked);
        ThrowIfFailed(locked);
        await RunOperationAsync(async ct => restored = await Bpm.RestoreAsync(project, Out.Progress, ct), "Restoring" + Out.Ellipsis);
        Report(restored);
        ThrowIfFailed(restored);
        await RunOperationAsync(async ct => mounted = await Bpm.MountAsync(project, ct));
        Report(mounted);
        ThrowIfFailed(mounted);
    }

    private async Task ListPresetsAsync(List<string> values)
    {
        Expect(values, 0, 0, "");
        var project = await BpmProjectAsync();
        var layout = _projects.Layout(project);
        IReadOnlyList<BpmPreset> presets = null!;
        await RunOperationAsync(async ct => presets = await Bpm.ListPresetsAsync(project, true, ct), "Looking for presets" + Out.Ellipsis);
        var manifest = BpmStore.Exists(layout) ? BpmStore.ReadManifest(layout) : new BpmManifest();
        bool InUse(BpmPreset preset) => BpmService.FindPresetEntry(project, manifest, preset.Reference) is not null;
        if (Out.JsonMode)
        {
            Out.Json(presets.Select(p => new { id = p.Reference, name = p.Name, description = p.List.Description, source = p.Source.ToString().ToLowerInvariant(), path = p.FilePath, packages = p.List.Packages.Count, inUse = InUse(p) }));
            return;
        }
        if (presets.Count == 0)
        {
            Out.Say($"No presets found. Put one in {Path.Combine(project, BpmService.PresetsFolderName)}, or name a .json file with add-preset.");
            return;
        }
        Out.Table(presets.Select(p => new[]
        {
            new Span(p.Reference, Tone.Accent), new Span(p.Name), new Span(Plural(p.List.Packages.Count, "package"), Tone.Dim),
            new Span(p.Source.ToString().ToLowerInvariant(), Tone.Dim), new Span(InUse(p) ? "in use" : "", Tone.Bold),
            new Span(Out.Piped ? p.List.Description ?? "" : Out.Truncate(p.List.Description ?? "", 50), Tone.Dim),
        }).ToList(), indent: 0);
        if (!Out.Piped) Out.Hint($"Add one with '{Prefix}add-preset <id>'.");
    }

    private async Task AddPresetAsync(List<string> values)
    {
        Expect(values, 1, 1, "a preset id or .json file");
        await ApplyPresetAsync(await BpmProjectAsync(), values[0]);
    }

    private async Task ApplyPresetAsync(string project, string reference)
    {
        if (BpmService.IsPresetFile(reference)) reference = FullPath(reference);
        BpmResult added = null!;
        await RunOperationAsync(async ct => added = await Bpm.AddPresetAsync(project, reference, ct), "Adding the preset" + Out.Ellipsis);
        Report(added);
        ThrowIfFailed(added);
        await RelockAsync(project, true);
    }

    private async Task RemovePresetAsync(List<string> values)
    {
        Expect(values, 1, 1, "a preset id or .json file");
        var project = await BpmProjectAsync();
        var removed = Bpm.RemovePresetForEngine(project, BpmService.IsPresetFile(values[0]) ? FullPath(values[0]) : values[0]);
        Report(removed);
        ThrowIfFailed(removed);
        await RelockAsync(project, false);
    }

    private async Task RelockAsync(string project, bool restore)
    {
        var catalog = await LoadCatalogAsync();
        var bpm = Bpm;
        BpmResult locked = null!, mounted = null!;
        await RunOperationAsync(async ct => locked = await bpm.ResolveAsync(project, catalog, false, Out.Progress, ct), "Locking" + Out.Ellipsis);
        Report(locked);
        ThrowIfFailed(locked);
        if (restore)
        {
            BpmResult restored = null!;
            await RunOperationAsync(async ct => restored = await bpm.RestoreAsync(project, Out.Progress, ct), "Restoring" + Out.Ellipsis);
            Report(restored);
            ThrowIfFailed(restored);
        }
        await RunOperationAsync(async ct => mounted = await bpm.MountAsync(project, ct));
        Report(mounted);
        ThrowIfFailed(mounted);
    }

    private async Task ManifestStatusAsync(List<string> values)
    {
        Expect(values, 0, 0, "");
        var project = await BpmProjectAsync();
        BpmReport report = null!;
        await RunOperationAsync(async ct => report = await Bpm.StatusAsync(project, ct), "Checking" + Out.Ellipsis);
        if (Out.JsonMode)
        {
            Out.Json(new
            {
                project = report.ProjectPath,
                basisdev = report.BasisDevRoot,
                checkouts = report.Checkouts.Select(c => new { name = c.Name, held = c.Held.ToString(), folder = c.Folder, exists = c.Exists, head = c.Head, branch = c.Branch, locked = c.Locked, changes = c.Changes }),
                mounts = report.Mounts.Select(m => new { id = m.Id, line = m.Line, source = m.Source, @override = m.Override, preset = m.Preset }),
                issues = report.Issues.Select(i => new { level = i.Level.ToString(), subject = i.Subject, message = i.Message }),
            });
            return;
        }
        Out.Heading($"{report.ProjectPath}  ({_projects.Layout(report.ProjectPath).WorkspaceName}: {report.BasisDevRoot})");
        if (report.Checkouts.Count > 0)
        {
            Out.Heading("Checkouts");
            Out.Table(report.Checkouts.Select(c => new[]
            {
                new Span(c.Name, Tone.Bold),
                new Span(c.Held switch { BpmHeld.Pinned => "pinned", BpmHeld.WorkingTree => "working tree", _ => "inline" }, Tone.Dim),
                new Span(!c.Exists ? "missing" : c.Branch is { } b ? $"{b} @ {BpmService.Short(c.Head)}" : BpmService.Short(c.Head), c.Exists ? Tone.Plain : Tone.Warn),
                new Span(c.Changes > 0 ? $"{c.Changes} changed" : "", Tone.Warn),
                new Span(c.Folder, Tone.Dim),
            }).ToList());
        }
        if (report.Mounts.Count > 0)
        {
            Out.Heading("Mounted packages");
            Out.Table(report.Mounts.Select(m => new[] { new Span(m.Id, Tone.Bold), new Span(m.Line ?? "(embedded)"), new Span(m.Source, m.Override ? Tone.Warn : Tone.Dim), new Span(m.Preset is null ? "" : "preset " + m.Preset, Tone.Dim) }).ToList());
        }
        if (report.Issues.Count == 0) Out.Success("Everything matches bpm-lock.json.");
        Report(report.Issues);
    }

    private async Task AppConfigAsync(List<string> values)
    {
        var options = values.ToList();
        var name = TakeValue(options, "--name");
        var company = TakeValue(options, "--company");
        var identifier = TakeValue(options, "--identifier");
        var version = TakeValue(options, "--version");
        var verb = options.Count == 0 ? "show" : options[0].ToLowerInvariant();
        if (verb != "init" && (name ?? company ?? identifier ?? version) is not null) throw new UsageException("--name, --company, --identifier and --version go with 'app-config init'; use 'app-config set' to change one value.");
        var project = await BpmProjectAsync();
        var engine = _projects.Resolve(project);
        if (!engine.SupportsUnityProjectSettings)
            throw new UsageException($"app-config applies Unity ProjectSettings and isn't supported for {engine.Name} projects.");
        switch (verb)
        {
            case "show":
                Expect(options, 0, 0, "");
                ShowAppConfig(project);
                return;
            case "init":
            {
                Expect(options, 1, 1, "");
                if (BasisConfigService.Exists(project)) throw new UsageException($"{BasisConfigService.FileName} already exists; change it with 'app-config set'.");
                var config = BasisConfigService.Starter(project, name);
                if (company is not null) config.CompanyName = company.Trim();
                config.Identifier = identifier?.Trim() ?? (company is not null ? BasisConfigService.SuggestIdentifier(company, config.ProductName ?? "app") : config.Identifier);
                if (version is not null) config.Version = version.Trim();
                BasisConfigService.Write(project, config);
                Out.Success($"Wrote {BasisConfigService.ConfigPath(project)}.");
                ShowAppConfig(project);
                return;
            }
            case "get":
            {
                Expect(options, 2, 2, "a key");
                var config = BasisConfigService.Read(project) ?? throw new UsageException($"{project} has no {BasisConfigService.FileName}. Run 'app-config init' first.");
                string? value;
                try { value = BasisConfigService.Get(config, options[1]); }
                catch (ArgumentException ex) { throw new UsageException(ex.Message); }
                if (Out.JsonMode) Out.Json(new { key = options[1], value });
                else if (value is null) Out.Hint($"{options[1]} isn't set.");
                else Console.WriteLine(value);
                return;
            }
            case "set" or "unset":
            {
                var unset = verb == "unset";
                Expect(options, unset ? 2 : 3, unset ? 2 : 3, unset ? "a key" : "a key and a value");
                try { BasisConfigService.Update(project, c => BasisConfigService.Set(c, options[1], unset ? null : options[2])); }
                catch (ArgumentException ex) { throw new UsageException(ex.Message); }
                Out.Success(unset ? $"Removed {options[1]} from {BasisConfigService.FileName}." : $"Set {options[1]} to {options[2]} in {BasisConfigService.FileName}.");
                Report(BasisConfigService.Check(project).Where(i => i.Subject != "server"));
                return;
            }
            case "apply":
            {
                Expect(options, 1, 1, "");
                var result = BasisConfigService.ApplyToProject(project, UnityOpenProbe.IsOpen(project));
                Report(result);
                ThrowIfFailed(result);
                Report(BasisConfigService.Check(project).Where(i => i.Level != BpmIssueLevel.Info));
                return;
            }
            default: throw new UsageException($"\"{options[0]}\" isn't an app-config action. Use init, get, set, unset or apply, or nothing to show the file.");
        }
    }

    private static void ShowAppConfig(string project)
    {
        var config = BasisConfigService.Read(project);
        var issues = BasisConfigService.Check(project);
        if (Out.JsonMode)
        {
            Out.Json(new
            {
                path = BasisConfigService.ConfigPath(project),
                exists = config is not null,
                productName = config?.ProductName, companyName = config?.CompanyName, identifier = config?.Identifier, version = config?.Version,
                features = config?.Features, settings = config?.Settings,
                issues = issues.Select(i => new { level = i.Level.ToString(), subject = i.Subject, message = i.Message }),
            });
            return;
        }
        if (config is null)
        {
            Out.Hint($"{project} has no {BasisConfigService.FileName}. 'app-config init' writes one from ProjectSettings.");
            return;
        }
        Out.Heading(BasisConfigService.ConfigPath(project));
        Out.Table(new List<Span[]>
        {
            new[] { new Span("productName", Tone.Bold), new Span(config.ProductName ?? "(not set)") },
            new[] { new Span("companyName", Tone.Bold), new Span(config.CompanyName ?? "(not set)") },
            new[] { new Span("identifier", Tone.Bold), new Span(config.Identifier ?? "(not set)") },
            new[] { new Span("version", Tone.Bold), new Span(config.Version ?? "(not set)") },
        });
        if (config.Features is { Count: > 0 } features)
        {
            Out.Heading("Features");
            Out.Table(features.Select(f => new[] { new Span(f.Key, Tone.Bold), new Span(f.Value ? "on" : "off", f.Value ? Tone.Plain : Tone.Warn) }).ToList());
        }
        if (config.Settings is { Count: > 0 } settings)
        {
            Out.Heading("Setting defaults");
            Out.Table(settings.Select(s => new[] { new Span(s.Key, Tone.Bold), new Span(s.Value.ValueKind == System.Text.Json.JsonValueKind.String ? s.Value.GetString() ?? "" : s.Value.GetRawText()) }).ToList());
        }
        if (issues.Count == 0) Out.Success("Nothing to fix.");
        Report(issues);
    }
}
