using BasisPM.Tests;
using Avalonia.Headless.XUnit;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class ProjectFilesTests
{
    private static ProjectFilesViewModel Model(string project) =>
        new(project, "Mine", new GitService(), () => Task.FromResult<Catalog?>(null), _ => Task.FromResult<string?>(null), () => Task.CompletedTask, _ => Task.FromResult<IReadOnlyList<PackageList>?>(Array.Empty<PackageList>()));

    [Fact]
    public async Task Interrupted_fork_setup_can_resume_from_the_saved_fork_checkout()
    {
        await using var fixture = new UnitySetupFixture(existing: true);
        var git = new GitService(allowLocalRemotes: true);
        var service = new BpmService(git);
        var request = ProjectInitialization.Create(fixture.Project, null, fixture.Source, UnitySetupFixture.Revision,
            [UnitySetupFixture.Package], false, fork: new ProjectFork(fixture.Source, "edits", [UnitySetupFixture.Package]));
        using var cancellation = new CancellationTokenSource();
        var interrupted = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.InitAsync(request,
            _ =>
            {
                if (BpmStore.ReadManifest(fixture.Project).Checkouts?.ContainsKey(ProjectFork.CheckoutName) == true)
                    cancellation.Cancel();
            }, cancellation.Token));
        Assert.NotNull(interrupted);
        Assert.Equal("working-tree", BpmStore.ReadManifest(fixture.Project).Checkouts![ProjectFork.CheckoutName].Held);

        var resumed = await service.InitAsync(request);
        Assert.True(resumed.Ok, resumed.Summary);
        fixture.Verify(existing: true, content: false, fork: true);
    }

    [AvaloniaFact]
    public async Task Project_files_allows_correcting_a_failed_fork_setup()
    {
        await using var fixture = new UnitySetupFixture(existing: true);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ProjectFilesViewModel(fixture.Project, "Game", new GitService(allowLocalRemotes: true),
            () => Task.FromResult<Catalog?>(null), _ => Task.FromResult<string?>(null),
            () => { finished.TrySetResult(); return Task.CompletedTask; });
        await model.LoadAsync();
        model.SetupAdvanced = true;
        model.SetupBasisUrl = fixture.Source;
        model.SetupAt = UnitySetupFixture.Revision;
        model.SetupPackages = UnitySetupFixture.Package;
        model.SetupFork = true;
        model.SetupFollowsBasis = false;
        model.SetupForkUrl = fixture.Source;
        model.SetupBranch = "edits";
        model.SetupEdit = UnitySetupFixture.MissingPackage;
        model.SetupCommand.Execute(null);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(BpmStore.ReadManifest(fixture.Project).Checkouts?.ContainsKey("Fork") == true);
        Assert.True(model.ShowSetup, "Project Files hid the setup form after fork creation failed.");
        model.SetupEdit = UnitySetupFixture.Package;
        finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(model.SetupCommand.CanExecute(null));
        model.SetupCommand.Execute(null);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
        fixture.Verify(existing: true, content: false, fork: true);
    }


    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Unity_existing_setup_preserves_local_files(bool content, bool fork)
    {
        await using var fixture = new UnitySetupFixture(existing: true);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ProjectFilesViewModel(fixture.Project, "Game", new GitService(allowLocalRemotes: true),
            () => Task.FromResult<Catalog?>(null), _ => Task.FromResult<string?>(null),
            () => { finished.TrySetResult(); return Task.CompletedTask; });
        await model.LoadAsync();
        Assert.False(model.ShowSetupBasisUrl);
        Assert.True(model.SetupSupportsTemplates);
        model.SetupAdvanced = true;
        Assert.True(model.ShowSetupBasisUrl);
        model.SetupBasisUrl = fixture.Source;
        model.SetupAt = UnitySetupFixture.Revision;
        model.SetupPackages = UnitySetupFixture.Package;
        model.SetupContent = content;
        if (fork)
        {
            model.SetupFork = true;
            model.SetupFollowsBasis = false;
            model.SetupForkUrl = fixture.Source;
            model.SetupBranch = "edits";
            model.SetupEdit = UnitySetupFixture.Package;
        }
        model.SetupCommand.Execute(null);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(BpmStore.Exists(fixture.Project), string.Join("\n", model.Messages.Select(m => m.Text)));
        fixture.Verify(existing: true, content, fork);
    }


    [AvaloniaFact]
    public async Task A_pinned_source_requires_a_valid_name_url_and_package_id()
    {
        Localizer.Instance.SetLanguage("en");
        var project = Directory.CreateTempSubdirectory("bpm-ui").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(project, "Packages"));
            File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
            BpmStore.Save(project, new BpmManifest { Settings = new BpmSettings() }, new BpmLock());
            var model = Model(project);
            await model.LoadAsync();

            Assert.False(model.AddSourceCommand.CanExecute(null));
            model.SourceUrl = "https://github.com/example/packages.git";
            model.SourcePackages = "com.example.package";
            Assert.True(model.CanAddSource);
            Assert.True(model.AddSourceCommand.CanExecute(null));
            model.SourceName = "bad/name";
            Assert.False(model.AddSourceCommand.CanExecute(null));
        }
        finally { Directory.Delete(project, true); }
    }

    [AvaloniaFact]
    public async Task A_project_without_a_manifest_offers_set_up()
    {
        Localizer.Instance.SetLanguage("en");
        var project = Directory.CreateTempSubdirectory("bpm-ui").FullName;
        try
        {
            var model = Model(project);
            await model.LoadAsync();

            Assert.True(model.ShowSetup);
            Assert.False(model.ShowProject);
            Assert.True(model.SetupGame);
            model.SetupContent = true;
            Assert.False(model.SetupGame);
            Assert.True(model.SetupCommand.CanExecute(null));
        }
        finally { Directory.Delete(project, true); }
    }

    [AvaloniaFact]
    public async Task A_manifest_lists_its_packages_with_their_mounts_and_actions()
    {
        Localizer.Instance.SetLanguage("en");
        var root = Directory.CreateTempSubdirectory("bpm-ui").FullName;
        try
        {
            var project = Path.Combine(root, "Game");
            var local = Path.Combine(root, "Local", "com.mine");
            Directory.CreateDirectory(local);
            File.WriteAllText(Path.Combine(local, "package.json"), """{ "name": "com.mine", "version": "2.0.0" }""");
            Directory.CreateDirectory(Path.Combine(project, "Packages"));
            File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), """{ "dependencies": {} }""");
            BpmStore.Save(project, new BpmManifest { Packages = { ["com.mine"] = new BpmManifestPackage { Version = "file:../Local/com.mine" } } }, new BpmLock());
            Assert.True((await new BpmService(new GitService()).ResolveAsync(project)).Ok);

            var model = Model(project);
            await model.LoadAsync();

            Assert.True(model.ShowProject);
            Assert.False(model.HasCheckouts);
            var package = Assert.Single(model.Packages);
            Assert.Equal("com.mine", package.Id);
            Assert.Equal("locked 2.0.0", package.LockedText);
            Assert.Equal("file:../../Local/com.mine", package.MountText);
            Assert.True(package.IsListed);
            Assert.False(package.CanEmbed);
            Assert.Equal("Turn off", package.ToggleText);
            Assert.True(model.LockCommand.CanExecute(null));
            Assert.Contains(model.Messages, m => m.Text.Contains("isn't mounted", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task Presets_are_listed_and_adding_one_mounts_its_packages()
    {
        Localizer.Instance.SetLanguage("en");
        var root = Directory.CreateTempSubdirectory("bpm-ui").FullName;
        try
        {
            var project = Path.Combine(root, "Game");
            var local = Path.Combine(root, "Local", "com.mine");
            Directory.CreateDirectory(local);
            File.WriteAllText(Path.Combine(local, "package.json"), """{ "name": "com.mine", "version": "2.0.0" }""");
            Directory.CreateDirectory(Path.Combine(project, "Packages"));
            Directory.CreateDirectory(Path.Combine(project, "bpm-presets"));
            File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), """{ "dependencies": {} }""");
            File.WriteAllText(Path.Combine(project, "bpm-presets", "basis-labs.json"), """{ "id": "basis-labs", "name": "Basis Labs", "packages": [ { "id": "com.mine", "version": "file:../../Local/com.mine" } ] }""");
            File.WriteAllText(Path.Combine(project, "bpm-presets", "another.json"), """{ "id": "another", "name": "Another", "packages": [] }""");
            BpmStore.Save(project, new BpmManifest { Settings = new BpmSettings() }, new BpmLock());

            var model = Model(project);
            await model.LoadAsync();

            Assert.Equal(new[] { "Basis Labs", "Another" }, model.Presets.Select(p => p.Name));
            var labs = model.Presets[0];
            Assert.False(labs.InUse);
            Assert.Equal("1 package(s)", labs.PackagesText);
            Assert.True(labs.AddCommand.CanExecute(null));

            await model.AddPresetAsync(labs.Reference);

            Assert.True(model.Presets[0].InUse);
            var package = Assert.Single(model.Packages);
            Assert.Equal("From preset basis-labs: file:../Local/com.mine", package.Requested);
            Assert.True(package.CanToggle);
            Assert.Contains("com.mine", File.ReadAllText(Path.Combine(project, "Packages", "manifest.json")));
        }
        finally { Directory.Delete(root, true); }
    }
}
