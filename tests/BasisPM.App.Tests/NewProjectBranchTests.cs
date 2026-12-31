using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using BasisPM.Tests;
using BasisPM.App.Localization;
using BasisPM.Core.Models;
using BasisPM.App.ViewModels;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class NewProjectBranchTests
{
    private sealed class WizardEngine(Func<CancellationToken, Task>? build = null) : ProjectEngine, IProjectManifest, IProjectMounts
    {
        private sealed class WizardProjectLayout(string root) : ProjectLayout(root)
        {
            public override string PackagesRelative => "Basis/Packages";
            public override string WorkspaceName => "BasisDev";
            public override string Metadata => Path.Combine(Workspace, ".cache");
            public override bool CanBackUp => File.Exists(Path.Combine(Root, "test.project"));
            public override IReadOnlyList<string> BackupFolders => ["."];
        }

        private sealed class Rules : ProjectPackageRules
        {
            public override bool IsBuildFile(string path) => false;
            public override void IndexBuildFiles(Dictionary<string, BpmPackageInfo> index, string packagesFolder,
                IReadOnlyDictionary<string, string> files, IReadOnlyCollection<string> folders) { }
        }

        private sealed class WizardProjectSetup : ProjectSetup { }

        public override Task BuildClientAsync(string project, CancellationToken ct) => build?.Invoke(ct) ?? Task.CompletedTask;
        public override string Name => "TestEngine";
        public override BasisRepository Basis { get; } = new("", "main", "test.project", "Basis/Packages");
        public override ProjectSetup Setup { get; } = new WizardProjectSetup();
        public override ProjectPackageRules PackageRules { get; } = new Rules();
        public override IProjectManifest Manifest => this;
        public override string ManifestRelativePath => "bpm-manifest.json";
        public override IProjectMounts Mounts => this;
        public override ProjectLayout Layout(string project) => new WizardProjectLayout(project);
        public override bool IsRoot(string path) => File.Exists(Path.Combine(path, "test.project"));
        public override string ExplainMissingRoot(string path) => "Missing test.project";
        public override string ReadVersion(string path) => "main";
        public override bool IsEditorOpen(string path) => false;
        public IReadOnlyDictionary<string, string> ReadDependencies(string project) => new Dictionary<string, string>();
        public Task<PackageManifest> ReadAsync(string project, CancellationToken ct) => Task.FromResult(new PackageManifest());
        public Task SaveAsync(string project, PackageManifest manifest, CancellationToken ct) => Task.CompletedTask;
        public bool CanMount(ProjectLayout layout) => true;
        public PackageManifest? ReadListedPackages(ProjectLayout layout) => null;
        public Task<BpmResult> ApplySelectionAsync(ProjectLayout layout, PackageManifest previous, PackageManifest proposed,
            BpmSettings? settings, CancellationToken ct) => Task.FromResult(new BpmResult(true, [], []));
        public Task<BpmResult> ApplyAsync(BpmMountPlan plan, CancellationToken ct) => Task.FromResult(new BpmResult(true, [], []));
        public IEnumerable<BpmIssue> Inspect(ProjectLayout layout, IReadOnlyList<BpmMountLine> mounts) => [];
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contributor_retry_only_rebuilds_the_saved_custom_checkout(bool cancel)
    {
        await using var fixture = new UnitySetupFixture(existing: false);
        LocalGit.Commit(fixture.Source, "custom engine", ("test.project", "1"),
            ("Basis/Packages/com.basis.framework/package.json", "{}"));
        var shell = new MainWindowViewModel();
        var attempts = 0;
        var engine = new WizardEngine(async ct =>
        {
            attempts++;
            if (cancel && attempts == 1)
            {
                await Dispatcher.UIThread.InvokeAsync(() => shell.CurrentActivity!.CancelCommand.Execute(null));
                ct.ThrowIfCancellationRequested();
            }
            if (attempts < 3) throw new IOException($"failure {attempts}");
        });
        var projects = new ProjectService(engine);
        var git = new GitService(allowLocalRemotes: true);
        var settings = new UserSettingsService(Path.Combine(fixture.Root, "settings.json"));
        var vm = new InstallsViewModel(settings, new BasisInstallService(projects, git), git,
            new BasisUpdateService(git, projects: projects), shell, projects);
        var path = fixture.Project;
        await vm.CloneNewProjectAsync(path, [], fixture.Source, UnitySetupFixture.Revision, "Custom", engine);
        Assert.Contains(cancel ? "cancelled" : "failure 1", shell.StatusMessage);
        Assert.Equal(path, Assert.Single(settings.Load().Installs));

        async Task Retry(string expected)
        {
            Assert.True(shell.CanRetryStatus, shell.StatusMessage);
            shell.RetryStatusCommand.Execute(null);
            for (var i = 0; i < 250 && !shell.StatusMessage.Contains(expected); i++) await Task.Delay(20);
            Assert.Contains(expected, shell.StatusMessage);
        }

        var saved = path + "-saved";
        Directory.Move(path, saved);
        Directory.CreateDirectory(path);
        LocalGit.Git(path, "init", "-q", "-b", UnitySetupFixture.Revision);
        LocalGit.Commit(path, "unrelated", ("test.project", "unrelated"));
        await Retry("checkout has changed");
        Assert.Equal(1, attempts);
        Directory.Delete(path, true);
        Directory.Move(saved, path);
        LocalGit.Git(path, "switch", "-qc", "other");
        await Retry("checkout has changed");
        LocalGit.Git(path, "switch", "-q", UnitySetupFixture.Revision);
        await Retry("failure 2");
        await Retry("build completed");
        Assert.Equal(3, attempts);
        Assert.Equal("Custom", Assert.Single(vm.Installs).Install.Alias);
        Assert.Equal(fixture.Source, await git.GetRemoteUrlAsync(path));

        await vm.CloneNewProjectAsync(path, [], fixture.Source, UnitySetupFixture.Revision, selected: engine);
        Assert.Equal(StatusKind.Error, shell.StatusKind);
        Assert.Equal(3, attempts);
        Assert.Single(vm.Installs);
    }

    [Fact]
    public void Branch_dropdown_starts_on_the_default_branch_before_the_list_loads()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        Assert.Equal(new[] { BasisInstallService.DefaultBranch }, model.AtOptions);
        Assert.Equal(BasisInstallService.DefaultBranch, model.At);
    }

    [Fact]
    public void Loaded_branches_put_the_default_first_and_keep_it_selected()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        model.ApplyBranches(new[] { "zeta", BasisInstallService.DefaultBranch, "alpha", "bad ref..", "alpha" });
        Assert.Equal(new[] { BasisInstallService.DefaultBranch, "alpha", "zeta" }, model.AtOptions);
        Assert.Equal(BasisInstallService.DefaultBranch, model.At);
    }

    [Fact]
    public void A_picked_branch_survives_a_reload_and_a_missing_default_falls_back_to_the_first()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        model.ApplyBranches(new[] { BasisInstallService.DefaultBranch, "alpha" });
        model.At = "alpha";
        model.ApplyBranches(new[] { "alpha", BasisInstallService.DefaultBranch, "beta" });
        Assert.Equal("alpha", model.At);

        model.ApplyBranches(new[] { "main", "beta" });
        Assert.Equal("beta", model.At);
    }

    [Fact]
    public void Selection_cleared_by_the_dropdown_does_not_blank_the_branch()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        model.At = null!;
        Assert.Equal(BasisInstallService.DefaultBranch, model.At);
    }

    [Fact]
    public async Task Contributor_url_reloads_the_branch_list_from_that_repo()
    {
        Localizer.Instance.SetLanguage("en");
        var asked = new List<string>();
        var model = new CloneBasisViewModel("C:/Projects/New", null, (url, _) =>
        {
            asked.Add(url);
            return Task.FromResult<IReadOnlyList<string>>(url == BasisInstallService.BasisRepoUrl ? new[] { BasisInstallService.DefaultBranch } : new[] { "my-work" });
        });
        Assert.Equal(new[] { BasisInstallService.BasisRepoUrl }, asked);

        model.Kind = BpmSetupKind.Contributor;
        model.Url = "https://github.com/someone/Basis.git";
        for (var i = 0; i < 100 && model.At != "my-work"; i++)
        {
            await Task.Delay(25);
        }
        Assert.Equal("https://github.com/someone/Basis.git", asked[^1]);
        Assert.Equal(new[] { "my-work" }, model.AtOptions);
        Assert.Equal("my-work", model.At);
    }


    private static ProjectInitialization Review(CloneBasisViewModel wizard)
    {
        Assert.True(wizard.NextCommand.CanExecute(null), wizard.NameProblem);
        wizard.NextCommand.Execute(null);
        Assert.True(wizard.NextCommand.CanExecute(null), wizard.Problem);
        wizard.NextCommand.Execute(null);
        Assert.True(wizard.CanCreate);
        return wizard.Choice.Initialization;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unity_wizard_copies_or_tracks_the_template(bool content)
    {
        await using var fixture = new UnitySetupFixture(existing: false);
        var git = new GitService(allowLocalRemotes: true);
        var wizard = new CloneBasisViewModel(fixture.Root, null, git: git)
        {
            ProjectName = "Game",
            Kind = content ? BpmSetupKind.Content : BpmSetupKind.Game,
            BasisSource = fixture.Source,
            At = UnitySetupFixture.Revision,
            PackagesText = UnitySetupFixture.Package,
        };
        var result = await new BpmService(git).InitAsync(Review(wizard));
        Assert.True(result.Ok, result.Summary);
        fixture.Verify(existing: false, content);
    }


    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task An_inconclusive_probe_keeps_the_selected_content_workflow()
    {
        var probe = new TaskCompletionSource<ProjectEngine?>();
        var model = new CloneBasisViewModel(Path.GetTempPath(), null, projects: new ProjectService(new UnityProjectEngine(), new WizardEngine()),
            detectEngine: (_, _, _) => probe.Task)
        {
            Kind = BpmSetupKind.Content,
            BasisSource = "https://example.com/Unknown.git",
        };
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.DetectedEngine)) refreshed.TrySetResult();
        };
        probe.SetResult(null);
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(model.BasicKinds, kind => kind.IsContent);
        Assert.True(model.IsContent, "An inconclusive probe cleared Content even though the fallback supports it.");
    }

    [Fact]
    public void Auto_detection_uses_remote_HEAD_until_the_user_selects_a_branch()
    {
        var model = new CloneBasisViewModel("C:/Projects/New", null)
        {
            Kind = BpmSetupKind.Game,
            BasisSource = "https://example.com/custom.git",
        };
        Assert.Null(model.Choice.Initialization.Revision);
        model.ApplyMainBranch("developer");
        model.ApplyBranches(["developer", "game", "main"]);
        Assert.Equal("developer", model.Choice.Initialization.Revision);
        model.At = "game";
        model.ApplyBranches(["developer", "game", "main"]);
        var request = model.Choice.Initialization;
        Assert.Null(request.Engine);
        Assert.Equal(model.BasisSource, request.Url);
        Assert.Equal("game", request.Revision);
        model.HideAdvanced();
        Assert.Equal(BasisInstallService.BasisRepoUrl, model.Choice.Initialization.Url);
        Assert.Equal(BasisInstallService.DefaultBranch, model.Choice.Initialization.Revision);
    }


    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Project_name_is_checked_against_the_location_as_it_is_typed()
    {
        Localizer.Instance.SetLanguage("en");
        var location = Path.Combine(Path.GetTempPath(), "basispm-newproject-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(location, "My Basis Project"));
        try
        {
            var model = new CloneBasisViewModel(location, null);
            Assert.Equal("My Basis Project 2", model.ProjectName);
            Assert.Equal(Path.Combine(location, "My Basis Project 2"), model.Folder);
            model.Kind = BpmSetupKind.Content;
            Assert.True(model.NextCommand.CanExecute(null));

            model.ProjectName = "My Basis Project";
            Assert.True(model.HasNameProblem);
            Assert.False(model.NextCommand.CanExecute(null));
            Assert.Equal("", model.Folder);

            foreach (var bad in new[] { "", "  ", "a/b", "a:b", "ends.", "CON", "com1.txt" })
            {
                model.ProjectName = bad;
                Assert.True(model.HasNameProblem, bad);
            }

            model.ProjectName = "Fresh";
            Assert.False(model.HasNameProblem);
            model.Location = "relative/path";
            Assert.True(model.HasNameProblem);
            model.Location = location;
            Assert.True(model.NextCommand.CanExecute(null));
            model.NextCommand.Execute(null);
            model.NextCommand.Execute(null);
            Assert.Equal(Path.Combine(location, "Fresh"), model.Choice.Folder);
        }
        finally
        {
            Directory.Delete(location, recursive: true);
        }
    }
}
