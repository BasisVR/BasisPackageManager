using System.Text.Json;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Core.Tests.TestSupport;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class ProjectEngineTests
{
    [GitFact]
    public async Task Clone_build_failure_keeps_the_completed_checkout_and_reports_build_separately()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("test Basis", ("test.project", "1"));
        using var temp = new TempDir();
        var engine = new TestProjectEngine(buildClient: (_, _) => throw new IOException("deliberate build failure"));
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var destination = temp.Combine("checkout");

        var outcome = await projects.CloneBasisWithBuildAsync(box.Git, destination, box.Upstream, null, [], selected: engine);

        Assert.True(outcome.CheckoutCompleted);
        Assert.Same(engine, outcome.Engine);
        Assert.Equal("deliberate build failure", outcome.BuildError);
        Assert.False(outcome.BuildCancelled);
        Assert.True(File.Exists(Path.Combine(destination, "test.project")));
        Assert.True(Directory.Exists(Path.Combine(destination, ".git")));
    }

    [GitFact]
    public async Task Clone_build_cancellation_keeps_the_completed_checkout_and_can_be_retried_without_cloning()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("test Basis", ("test.project", "1"));
        using var temp = new TempDir();
        using var cancellation = new CancellationTokenSource();
        var engine = new TestProjectEngine(buildClient: (_, _) =>
        {
            cancellation.Cancel();
            return Task.FromCanceled(cancellation.Token);
        });
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var destination = temp.Combine("checkout");

        var cancelled = await projects.CloneBasisWithBuildAsync(box.Git, destination, box.Upstream, null, [], ct: cancellation.Token, selected: engine);

        Assert.True(cancelled.CheckoutCompleted);
        Assert.True(cancelled.BuildCancelled);
        Assert.Null(cancelled.BuildError);
        Assert.True(File.Exists(Path.Combine(destination, "test.project")));

        var retriedEngine = new TestProjectEngine(buildClient: (_, _) => Task.CompletedTask);
        var retriedProjects = new ProjectService(new UnityProjectEngine(), retriedEngine);
        await retriedEngine.BuildClientAsync(destination, CancellationToken.None);
        Assert.True(retriedProjects.IsProject(destination));
        Assert.Equal("1", File.ReadAllText(Path.Combine(destination, "test.project")));
    }

    [Fact]
    public void Detection_returns_the_engine_that_matched_the_resolved_project_path()
    {
        using var temp = new TempDir();
        var project = temp.Combine("nested-game");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "test.project"), "1");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);

        var result = projects.Detect(temp.Path, out var detected);

        Assert.True(result.IsValid);
        Assert.Equal(project, result.ResolvedPath);
        Assert.Same(engine, detected);
    }

    [Fact]
    public async Task Single_engine_registry_skips_remote_tree_probes()
    {
        var engine = new UnityProjectEngine();
        var projects = new ProjectService(engine);
        var git = new GitService();
        using var temp = new TempDir();
        var stagedRepository = temp.Combine("staged-source");

        Assert.Same(engine, await projects.DetectBasisEngineAsync(git, "not a remote", "unresolvable-revision"));

        var staged = await projects.DetectBasisEngineWithSourceAsync(git, "not a remote", "unresolvable-revision", stagedRepository);

        Assert.Same(engine, staged.Engine);
        Assert.Null(staged.Source);
        Assert.False(Directory.Exists(stagedRepository));
    }

    [GitFact]
    public async Task Basis_engine_detection_uses_the_requested_branch_tag_or_commit()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("Unity Basis", ("Basis/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 2022.3.1f1"));
        GitSandbox.Run(box.Upstream, "checkout", "-q", "-b", "test-engine");
        var testCommit = box.CommitUpstream("Test Basis", ("Basis/ProjectSettings/ProjectVersion.txt", null), ("test.project", "1"));
        GitSandbox.Run(box.Upstream, "tag", "test-release");
        GitSandbox.Run(box.Upstream, "checkout", "-q", "developer");
        var projects = new ProjectService(new UnityProjectEngine(), new TestProjectEngine());

        Assert.Equal("Unity", (await projects.DetectBasisEngineAsync(box.Git, box.Upstream))?.Name);
        Assert.Equal("Test", (await projects.DetectBasisEngineAsync(box.Git, box.Upstream, "test-engine"))?.Name);
        Assert.Equal("Test", (await projects.DetectBasisEngineAsync(box.Git, box.Upstream, "test-release"))?.Name);
        Assert.Equal("Test", (await projects.DetectBasisEngineAsync(box.Git, box.Upstream, testCommit))?.Name);
    }


    [GitFact]
    public async Task Init_detects_and_reuses_the_requested_revision_repository()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("Unity Basis", ("Basis/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 2022.3.1f1"));
        GitSandbox.Run(box.Upstream, "checkout", "-q", "-b", "test-engine");
        var testCommit = box.CommitUpstream("Test Basis", ("Basis/ProjectSettings/ProjectVersion.txt", null),
            ("test.project", "1"), ("Modules/com.feature/package.json", "{\"name\":\"com.feature\"}"));
        GitSandbox.Run(box.Upstream, "checkout", "-q", "developer");
        using var temp = new TempDir();
        var project = temp.Combine("new-project");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var bpm = new BpmService(box.Git, projects);

        var result = await bpm.InitAsync(new ProjectInitialization(project, Url: box.Upstream, Revision: "test-engine", Packages: ["com.feature"]));

        Assert.True(result.Ok, result.Summary);
        Assert.Same(engine, projects.Identify(project));
        var checkout = BpmStore.ReadManifest(project).Checkouts![BpmService.DefaultCheckoutName];
        Assert.Equal(testCommit, checkout.Commit);
        Assert.Equal("test-engine", checkout.Branch);
        Assert.DoesNotContain(Directory.EnumerateDirectories(temp.Path), path => Path.GetFileName(path).StartsWith(".basispm-source-stage-", StringComparison.Ordinal));
    }

    [GitFact]
    public async Task Mount_records_and_reactivates_a_clone_in_the_selected_engine_metadata()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("package", ("test.project", "1"), ("Modules/com.mounted/package.json", "{\"name\":\"com.mounted\"}"));
        using var temp = new TempDir();
        var project = temp.Path;
        File.WriteAllText(Path.Combine(project, "test.project"), "1");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var install = new BasisInstall { Engine = engine, RepoRoot = project, ProjectPath = project, Name = "Test" };
        var mounts = new MountService(box.Git, projects, new MountRegistry(temp.Combine("registry")));
        var folder = install.Layout.Clone("com.mounted");
        GitSandbox.Run(temp.Path, "clone", "-q", "-b", "developer", box.Upstream, folder);
        var mountedLine = "file:../../Sources/com.mounted/Modules/com.mounted";

        await mounts.RecordAsync(install, "com.mounted", folder, "https://github.com/example/repository.git?path=Modules/com.mounted#v1", mountedLine);
        Assert.Equal(temp.Combine("Sources", ".private", "com.mounted.json"), BasisDevStore.SidecarPath(install.Layout, "com.mounted"));
        Assert.True(File.Exists(BasisDevStore.SidecarPath(install.Layout, "com.mounted")));
        Assert.False(Directory.Exists(temp.Combine(".basisdev")));
        Assert.Equal(mountedLine, BasisDevStore.Read(install.Layout, "com.mounted")?.Manifest.Mounted);
        Assert.Equal(folder, mounts.FindMount(install, "com.mounted")?.FolderPath);
        engine.Current.Dependencies.Clear();

        Assert.True(await mounts.ActivateCloneAsync(install, "com.mounted"));
        Assert.Equal(mountedLine, engine.Current.Dependencies["com.mounted"]);
        Assert.Single(mounts.ListMounts(install));

        var unmounted = await mounts.UnmountAsync(install, "com.mounted", restoreManifest: true);

        Assert.True(unmounted.Ok, unmounted.Error);
        Assert.Equal("https://github.com/example/repository.git?path=Modules/com.mounted#v1", engine.Current.Dependencies["com.mounted"]);
        Assert.False(File.Exists(BasisDevStore.SidecarPath(install.Layout, "com.mounted")));
        Assert.False(Directory.Exists(temp.Combine(".basisdev")));
    }

    [Fact]
    public void Mount_lookup_uses_the_install_engine_when_project_detection_prefers_another_engine()
    {
        using var temp = new TempDir();
        temp.WriteFile("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.0f1\n");
        temp.WriteFile("Packages/manifest.json", "{\"dependencies\":{}}");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var install = new BasisInstall { Engine = engine, RepoRoot = temp.Path, ProjectPath = temp.Path, Name = "Test" };
        var folder = install.Layout.Clone("com.mounted");
        Directory.CreateDirectory(folder);
        BasisDevStore.Write(install.Layout, new BasisDevSidecar
        {
            Package = "com.mounted",
            Folder = Path.GetRelativePath(install.Layout.Root, folder).Replace('\\', '/'),
            Manifest = new BasisDevManifestLine { Original = "https://github.com/example/repo.git" },
        });
        var mounts = new MountService(new GitService(), projects, new MountRegistry(temp.Combine("registry")));

        Assert.Same(projects.Find("Unity"), projects.Resolve(temp.Path));
        Assert.Null(mounts.FindMount(temp.Path, "com.mounted"));
        Assert.Equal(folder, mounts.FindMount(install, "com.mounted")?.FolderPath);
        Assert.Single(mounts.ListMounts(install));
    }

    [Fact]
    public void BasisDev_scan_uses_the_install_layout_when_project_detection_prefers_another_engine()
    {
        using var temp = new TempDir();
        temp.WriteFile("Assets/Scene.tscn", "scene\n");
        temp.WriteFile("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.0f1\n");
        temp.WriteFile("Packages/manifest.json", "{\"dependencies\":{}}\n");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var install = new BasisInstall { Engine = engine, RepoRoot = temp.Path, ProjectPath = temp.Path, Name = "Test" };
        var unityLayout = projects.Find("Unity")!.Layout(temp.Path);
        var selectedFolder = install.Layout.Clone("com.test");
        var unityFolder = unityLayout.Clone("com.test");
        Directory.CreateDirectory(Path.Combine(selectedFolder, ".git"));
        Directory.CreateDirectory(Path.Combine(unityFolder, ".git"));
        File.WriteAllText(Path.Combine(selectedFolder, "package.json"), "{\"name\":\"com.test\"}");
        File.WriteAllText(Path.Combine(unityFolder, "package.json"), "{\"name\":\"com.test\"}");
        BasisDevStore.Write(install.Layout, new BasisDevSidecar { Package = "com.test", Folder = Path.GetRelativePath(install.Layout.Root, selectedFolder).Replace('\\', '/') });
        BasisDevStore.Write(unityLayout, new BasisDevSidecar { Package = "com.test", Folder = Path.GetRelativePath(unityLayout.Root, unityFolder).Replace('\\', '/') });
        var git = new GitService();
        var registry = new MountRegistry(temp.Combine("registry"));
        var mounts = new MountService(git, projects, registry);
        var service = new BasisDevService(git, projects, registry, mounts);

        Assert.Same(projects.Find("Unity"), projects.Resolve(temp.Path));
        Assert.Equal(selectedFolder, service.Scan(install).Find("com.test")?.CloneFolder);
    }

    [Fact]
    public async Task BasisDev_activation_reads_and_writes_the_selected_engine_manifest()
    {
        using var temp = new TempDir();
        temp.WriteFile("test.project", "1\n");
        temp.WriteFile("Assets/Scene.tscn", "scene\n");
        temp.WriteFile("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.0f1\n");
        temp.WriteFile("Packages/manifest.json", "{\"dependencies\":{\"com.test\":\"registry:1.0.0\"}}\n");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var install = new BasisInstall { Engine = engine, RepoRoot = temp.Path, ProjectPath = temp.Path, Name = "Test" };
        var clone = install.Layout.Clone("com.test");
        Directory.CreateDirectory(Path.Combine(clone, ".git"));
        File.WriteAllText(Path.Combine(clone, "package.json"), "{\"name\":\"com.test\"}");
        BasisDevStore.Write(install.Layout, new BasisDevSidecar
        {
            Package = "com.test",
            Folder = Path.GetRelativePath(install.Layout.Root, clone).Replace('\\', '/'),
            Upstream = new BasisDevUpstream { Url = "https://github.com/example/com.test.git" },
        });
        var git = new GitService();
        var registry = new MountRegistry(temp.Combine("registry"));
        var mounts = new MountService(git, projects, registry);
        var service = new BasisDevService(git, projects, registry, mounts);

        var result = await service.ApplyAsync(install, "com.test", BasisDevAction.UseClone, force: true);

        Assert.True(result.Ok, result.Message);
        Assert.StartsWith("file:", engine.Current.Dependencies["com.test"]);
        Assert.Equal("registry:1.0.0", JsonDocument.Parse(File.ReadAllText(temp.Combine("Packages", "manifest.json"))).RootElement
            .GetProperty("dependencies").GetProperty("com.test").GetString());
    }







    [Fact]
    public void Package_analyzer_uses_the_registered_engine_package_layout()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        t.WriteFile("Source/Modules/com.test/package.json", """{"name":"com.test"}""");
        var projects = new ProjectService(new UnityProjectEngine(), new TestProjectEngine());

        var inventory = new PackageAnalyzer(projects).ScanProject(t.Path);

        Assert.Contains(inventory.Packages, package => package.Id == "com.test" && package.Root == t.Combine("Source/Modules/com.test"));
    }

    [Fact]
    public void Repository_project_folder_resolution_uses_registered_engine_roots()
    {
        using var t = new TempDir();
        t.WriteFile("Framework/Basis/test.project", "1\n");
        var engine = new TestProjectEngine(basisProjectFolder: "Basis");
        var projects = new ProjectService(new UnityProjectEngine(), engine);

        Assert.Equal(t.Combine("Framework", "Basis"), projects.ResolveProjectFolder(t.Combine("Framework")));
        Assert.Equal(t.Combine("Framework", "Basis"), projects.ResolveProjectFolder(t.Combine("Framework", "Basis")));
    }

    [Fact]
    public void Package_dependency_and_replacement_queries_use_the_selected_engine_map()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        t.WriteFile("Source/Modules/com.basis.core/package.json", """{"name":"com.basis.core","legacyPackages":["com.old"]}""");
        t.WriteFile("Source/Modules/com.client/package.json", """{"name":"com.client","dependencies":{"com.basis.core":"*"}}""");
        var engine = new TestProjectEngine();
        engine.Current.Dependencies["com.listed"] = "1.0.0";

        var present = PackageDependencies.PresentIds(engine, t.Path);

        Assert.Contains("com.listed", present);
        Assert.Contains("com.basis.core", present);
        Assert.Contains("com.old", present);
        Assert.Equal("com.basis.core", PackageReplacements.InProject(engine, t.Path)["com.old"]);
        Assert.Equal("com.client", Assert.Single(PackageDependencies.FindDependents(engine, t.Path, "com.basis.core")).Id);
    }

    [Fact]
    public void Legacy_package_lists_are_read_and_migrated_in_the_selected_engine_layout()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        var engine = new TestProjectEngine();
        var layout = engine.Layout(t.Path);
        var legacy = t.WriteFile("Source/Modules/basispackages.json", """{"format":1,"packages":{"com.test":{"url":"https://example.com/test.git","ref":"v1","commit":"abc1234"}}}""");

        Assert.True(BpmStore.Exists(layout));
        Assert.Equal("https://example.com/test.git#v1", BpmStore.ReadManifest(layout).Packages["com.test"].Version);
        Assert.Equal("https://example.com/test.git#abc1234", BpmStore.ReadLock(layout).Packages["com.test"].Version);
        BpmStore.Update(layout, (manifest, _) => manifest.Packages["com.test"].Enabled = "no");

        Assert.False(File.Exists(legacy));
        Assert.Equal("no", BpmStore.ReadManifest(layout).Packages["com.test"].Enabled);
        Assert.True(File.Exists(Path.Combine(t.Path, BpmStore.ManifestFileName)));
    }

    [Fact]
    public async Task Install_loading_finds_legacy_BPM_state_in_the_selected_engine_layout()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        t.WriteFile("Source/Modules/basispackages.json", "{\"format\":1,\"packages\":{}}");
        var projects = new ProjectService(new UnityProjectEngine(), new TestProjectEngine());

        var install = await new BasisInstallService(projects, new GitService()).LoadAsync(t.Path);

        Assert.True(install.TakesBasisFromBpm);
        Assert.False(BpmStore.Exists(t.Path));
    }

    [Fact]
    public async Task Templates_are_optional_and_unsupported_setup_stops_before_downloading()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        var bpm = new BpmService(new GitService(), new ProjectService(new UnityProjectEngine(), new TestProjectEngine()));
        var init = await bpm.InitAsync(t.Path, true, "unused", null, null, false);
        Assert.False(init.Ok);
        Assert.Contains("template", init.Summary);
        Assert.False(Directory.Exists(t.Combine("Sources")));
        Assert.False(BpmStore.Exists(t.Path));
        Assert.True((await bpm.PlanTemplateAsync(t.Path, "Basis", "unused")).IsEmpty);
    }

    [Fact]
    public async Task Mount_and_status_use_the_same_engine_and_lock_without_writing_a_Unity_manifest()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        var other = new TestProjectEngine();
        var bpm = new BpmService(new GitService(), new ProjectService(new UnityProjectEngine(), other));
        BpmStore.Update(t.Path, (manifest, locked) =>
        {
            manifest.Packages["com.extra"] = new() { Version = "file:Local" };
            locked.Packages["com.extra"] = new() { Version = "file:Local" };
        });
        t.WriteFile("Local/package.json", """{"name":"com.extra"}""");
        Assert.True(bpm.CanMount(t.Path));
        Assert.Contains((await bpm.StatusAsync(t.Path)).Issues, issue => issue.Message == "Test mount differs");
        var result = await bpm.MountAsync(t.Path);
        Assert.True(result.Ok, result.Summary);
        Assert.Equal("file:../../Local", other.Current.Dependencies["com.extra"]);
        Assert.DoesNotContain((await bpm.StatusAsync(t.Path)).Issues, issue => issue.Message == "Test mount differs");
        Assert.False(Directory.Exists(t.Combine("Packages")));
    }

    [Fact]
    public async Task Lock_uses_the_host_build_graph_for_a_checkout_with_no_editor_marker()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        t.WriteFile("Repo/Modules/com.feature/package.json", """{"name":"com.feature"}""");
        t.WriteFile("Repo/Modules/com.feature/requires.txt", "com.library");
        t.WriteFile("Repo/Modules/com.feature/Feature.asmdef", """{"name":"Feature","references":["Other"]}""");
        t.WriteFile("Repo/Modules/com.other/package.json", """{"name":"com.other"}""");
        t.WriteFile("Repo/Modules/com.other/Other.asmdef", """{"name":"Other"}""");
        t.WriteFile("Repo/Modules/com.library/package.json", """{"name":"com.library"}""");
        BpmStore.Update(t.Path, (manifest, _) =>
        {
            manifest.Checkouts = new() { ["Basis"] = new() { Held = "inline", Path = "Repo", Packages = "Modules" } };
            manifest.Packages["com.feature"] = new() { Version = "checkout:Basis" };
        });
        var bpm = new BpmService(new GitService(), new ProjectService(new UnityProjectEngine(), new TestProjectEngine()));
        var result = await bpm.ResolveAsync(t.Path);
        Assert.True(result.Ok, result.Summary);
        var packages = BpmStore.ReadLock(t.Path).Packages;
        Assert.Contains("com.library", packages.Keys);
        Assert.DoesNotContain("com.other", packages.Keys);
    }

    [GitFact]
    public async Task A_repository_update_cannot_discard_an_ignored_file_the_engine_does_not_generate()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("first", ("test.project", "1"));
        var project = box.CloneProject();
        File.AppendAllText(Path.Combine(project, ".git", "info", "exclude"), "\nuser.meta\n");
        GitSandbox.Write(project, "user.meta", "mine");
        box.CommitUpstream("second", ("user.meta", "theirs"));
        var updates = new BasisUpdateService(box.Git, projects: new ProjectService(new UnityProjectEngine(), new TestProjectEngine()));
        var plan = await updates.PlanAsync(project);
        Assert.Equal("user.meta", Assert.Single(plan.BlockingPaths));
        Assert.Empty(plan.ReplacedMetaPaths);
        Assert.Equal(BasisUpdateFailure.IgnoredFilesInTheWay, (await updates.ApplyAsync(project, plan)).Failure);
        Assert.Equal("mine", GitSandbox.Read(project, "user.meta"));
    }

    [GitFact]
    public async Task Update_checks_follow_the_engine_and_cache_each_upstream_separately()
    {
        using var box = new GitSandbox();
        var first = box.CommitUpstream("first", ("test.project", "1"));
        var project = box.CloneProject();
        var other = new TestProjectEngine();
        var updates = new BasisUpdateService(box.Git, projects: new ProjectService(new UnityProjectEngine(), other));
        var origin = await updates.UpstreamForAsync(project);
        Assert.Equal(box.Upstream, origin.Url);
        Assert.Same(other, origin.Engine);
        var check = await updates.CheckAsync(project);
        Assert.Equal(BasisUpdateStatus.UpToDate, check.Status);
        Assert.Equal(first, check.RemoteSha);

        var alternate = box.Combine("alternate");
        Directory.CreateDirectory(alternate);
        GitSandbox.Run(alternate, "init", "-q", "-b", "main");
        var second = GitSandbox.Commit(alternate, "second", ("package.txt", "2"));
        GitSandbox.Run(project, "remote", "set-url", "origin", alternate);
        var next = await updates.UpstreamForAsync(project);
        Assert.Equal(alternate, next.Url);
        Assert.Equal(second, (await next.GetHeadsAsync())["main"]);
        Assert.Equal(first, (await origin.GetHeadsAsync())["developer"]);
        Assert.Equal(BasisInstallService.BasisRepoUrl, (await updates.UpstreamForAsync(box.Combine("other"))).Url);
    }

    [GitFact]
    public async Task Explicit_engine_upstream_does_not_follow_a_different_repository_root_detection()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("test basis", ("test.project", "1"));
        var project = box.CloneProject();
        Directory.CreateDirectory(Path.Combine(project, "Assets"));
        GitSandbox.Write(project, "ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.0f1\n");
        var selected = new TestProjectEngine();
        var updates = new BasisUpdateService(box.Git, projects: new ProjectService(new UnityProjectEngine(), selected));

        var rootDetected = await updates.UpstreamForAsync(project);
        var selectedUpstream = await updates.UpstreamForAsync(selected, project);

        Assert.IsType<UnityProjectEngine>(rootDetected.Engine);
        Assert.Same(selected, selectedUpstream.Engine);
        Assert.Equal(box.Upstream, selectedUpstream.Url);
        Assert.NotEqual(rootDetected.Url, selectedUpstream.Url);
    }

    [GitFact]
    public async Task Basis_package_discovery_reads_the_selected_engines_manifest_path()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("test basis",
            ("test.project", "1"),
            ("project.json", """{"dependencies":{"com.selected":"file:Modules/com.selected"}}"""),
            ("Source/Modules/com.embedded/package.json", """{"name":"com.embedded"}"""));
        var project = box.CloneProject();
        var updates = new BasisUpdateService(box.Git, projects: new ProjectService(new UnityProjectEngine(), new TestProjectEngine(rootManifest: true)));

        var packages = await updates.GetBasisPackagesAsync(project);

        Assert.Contains("com.selected", packages.Dependencies);
        Assert.NotNull(packages.EmbeddedFolders);
        Assert.Contains("com.embedded", packages.EmbeddedFolders);
        Assert.DoesNotContain("Modules", packages.EmbeddedFolders);
    }

    [GitFact]
    public async Task Basis_package_discovery_resolves_a_root_manifest_in_a_nested_engine_project()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("nested test basis",
            ("Basis/test.project", "1"),
            ("Basis/project.json", """{"dependencies":{"com.selected":"file:Source/Modules/com.selected"}}"""),
            ("Basis/Source/Modules/com.embedded/package.json", """{"name":"com.embedded"}"""));
        var project = box.CloneProject();
        var engine = new TestProjectEngine(rootManifest: true, basisProjectFolder: "Basis");
        var updates = new BasisUpdateService(box.Git, projects: new ProjectService(new UnityProjectEngine(), engine));

        var packages = await updates.GetBasisPackagesAsync(Path.Combine(project, "Basis"));

        Assert.Contains("com.selected", packages.Dependencies);
        Assert.NotNull(packages.EmbeddedFolders);
        Assert.Contains("com.embedded", packages.EmbeddedFolders);
        Assert.DoesNotContain("Modules", packages.EmbeddedFolders);
    }

    [GitFact]
    public async Task A_new_project_uses_the_selected_engine_and_verifies_the_revision_before_writing()
    {
        using var box = new GitSandbox();
        var project = box.Combine("game");
        var first = box.CommitUpstream("a distribution", ("test.project", "23"),
            ("Modules/com.feature/package.json", """{"name":"com.feature"}"""));
        var other = new TestProjectEngine();
        var unity = new UnityProjectEngine();
        var projects = new ProjectService(unity, other);
        var bpm = new BpmService(box.Git, projects);
        var request = new ProjectInitialization(project, other, box.Upstream, Packages: ["com.feature"]);

        var wrong = await bpm.InitAsync(request with { Engine = unity });
        Assert.False(wrong.Ok);
        Assert.Contains("targets Test", wrong.Summary);
        Assert.False(BpmStore.Exists(project));
        Assert.False(Directory.Exists(unity.Layout(project).Workspace));

        var missing = await bpm.InitAsync(request with { Packages = ["com.missing"] });
        Assert.False(missing.Ok);
        Assert.Contains("com.missing", missing.Summary);
        Assert.False(Directory.Exists(other.Layout(project).Workspace));
        Assert.False(File.Exists(Path.Combine(project, "test.project")));

        var created = await bpm.InitAsync(request);
        Assert.True(created.Ok, created.Summary);
        Assert.Same(other, projects.Identify(project));
        Assert.Equal("23", other.ReadVersion(project).Trim());
        Assert.Equal("file:../../Sources/Basis/Modules/com.feature", other.Current.Dependencies["com.feature"]);
        Assert.False(Directory.Exists(Path.Combine(project, "Packages")));
        Assert.False(BasisConfigService.Exists(project));
        Assert.False(File.Exists(Path.Combine(project, ".gitignore")));

        var incompatible = box.CommitUpstream("changed engine", ("test.project", null));
        var move = await bpm.MovePinAsync(project, "Basis", incompatible);
        Assert.False(move.Ok);
        Assert.Contains("no recognized project marker", move.Summary);
        Assert.Equal(first, BpmStore.ReadManifest(project).Checkouts!["Basis"].Commit);
        Assert.Equal(first, BpmStore.ReadLock(project).Checkouts!["Basis"].Commit);
    }

    [GitFact]
    public async Task Engine_default_template_mode_lets_a_template_free_engine_create_its_game()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("test basis", ("test.project", "23"),
            ("Modules/com.feature/package.json", "{\"name\":\"com.feature\"}"));
        var project = box.Combine("game-without-template");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var bpm = new BpmService(box.Git, projects);
        var request = new ProjectInitialization(project, engine, box.Upstream, "developer", ["com.feature"], ProjectTemplateMode.EngineDefault);

        var created = await bpm.InitAsync(request);

        Assert.True(created.Ok, created.Summary);
        Assert.Same(engine, projects.Identify(project));
        Assert.True(File.Exists(Path.Combine(project, "test.project")));
        Assert.False(Directory.Exists(Path.Combine(project, "Assets")));
        Assert.False(Directory.Exists(Path.Combine(project, "ProjectSettings")));
        Assert.Null(BpmStore.ReadManifest(engine.Layout(project)).Settings?.Template);
    }

    [GitFact]
    public async Task Init_overload_uses_the_engine_selected_by_a_front_end()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("test basis", ("test.project", "1"), ("Modules/com.feature/package.json", """{"name":"com.feature"}"""));
        var project = box.Combine("new-project");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var bpm = new BpmService(box.Git, projects);

        var result = await bpm.InitAsync(project, followsTemplate: false, url: box.Upstream, rev: null, packages: new[] { "com.feature" }, copyTemplate: false, engine: engine);

        Assert.True(result.Ok, result.Summary);
        Assert.Same(engine, projects.Identify(project));
        Assert.Equal("file:../../Sources/Basis/Modules/com.feature", engine.Current.Dependencies["com.feature"]);
        Assert.False(Directory.Exists(Path.Combine(project, "Packages")));
    }

    [GitFact]
    public async Task Init_detects_the_engine_from_the_remote_basis_tree_when_no_override_is_selected()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("test basis", ("test.project", "1"), ("Modules/com.feature/package.json", """{"name":"com.feature"}"""));
        var project = box.Combine("new-project");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var bpm = new BpmService(box.Git, projects);

        var result = await bpm.InitAsync(project, followsTemplate: false, url: box.Upstream, rev: null, packages: new[] { "com.feature" }, copyTemplate: false);

        Assert.True(result.Ok, result.Summary);
        Assert.Same(engine, projects.Identify(project));
        Assert.Equal("file:../../Sources/Basis/Modules/com.feature", engine.Current.Dependencies["com.feature"]);
    }

    [GitFact]
    public async Task A_framework_project_keeps_embedded_packages_inline_and_only_materializes_requested_sources()
    {
        using var box = new GitSandbox();
        var first = box.CommitUpstream("extra packages",
            ("Modules/com.basis.core/package.json", """{"name":"com.basis.core"}"""),
            ("Modules/com.extra/tool.txt", "first"),
            ("Modules/com.extra/package.json", """{"name":"com.extra","bpmDependencies":{"com.basis.core":"*"}}"""),
            ("Modules/com.unused/package.json", """{"name":"com.unused"}"""));
        var project = box.Combine("framework");
        GitSandbox.Write(project, "test.project", "1");
        GitSandbox.Write(project, "Source/Modules/core/package.json", """{"name":"com.basis.core"}""");
        GitSandbox.Run(project, "init", "-q");
        var head = GitSandbox.Commit(project, "embedded");
        var engine = new TestProjectEngine();
        var bpm = new BpmService(box.Git, new ProjectService(new UnityProjectEngine(), engine));
        var layout = engine.Layout(project);
        var result = bpm.InitContributor(project);
        Assert.True(result.Ok, result.Summary);
        var main = BpmStore.ReadManifest(project).Checkouts!["Basis"];
        Assert.Equal((BpmHeld.Inline, ".", "Source/Modules"), (main.Kind, main.Path, main.PackagesFolder));
        Assert.False(Directory.Exists(layout.Workspace));

        var duplicate = await bpm.AddPinnedSourceAsync(project, "Extra", box.Upstream, null, ["com.basis.core"]);
        Assert.False(duplicate.Ok);
        Assert.Contains("Source/Modules", duplicate.Summary);
        Assert.False(Directory.Exists(layout.Workspace));

        var added = await bpm.AddPinnedSourceAsync(project, "Extra", box.Upstream, null, ["com.extra"]);
        Assert.True(added.Ok, added.Summary);
        Assert.Equal("com.extra", Assert.Single(BpmStore.ReadLock(project).Packages).Key);
        Assert.Equal(first, BpmStore.ReadManifest(project).Checkouts!["Extra"].Commit);
        Assert.Equal("file:../../Sources/Extra/Modules/com.extra", engine.Current.Dependencies["com.extra"]);
        Assert.False(Directory.Exists(layout.Clone("Basis")));
        Assert.False(Directory.Exists(Path.Combine(layout.Clone("Extra"), "Modules", "com.unused")));
        Assert.False(Directory.Exists(Path.Combine(layout.Clone("Extra"), "Modules", "com.basis.core")));
        Assert.False(Directory.Exists(Path.Combine(project, ".basisdev")));
        Assert.True(File.Exists(Path.Combine(layout.Package("core"), "package.json")));

        var next = box.CommitUpstream("package update", ("Modules/com.extra/tool.txt", "next"));
        var updated = await bpm.SwitchCheckoutAsync(project, "Extra", next, null);
        Assert.True(updated.Ok, updated.Summary);
        Assert.Equal("next", GitSandbox.Read(layout.Clone("Extra"), "Modules/com.extra/tool.txt"));
        Assert.Equal(head, GitSandbox.Run(project, "rev-parse", "HEAD"));
    }

    [GitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_pinned_source_addition_restores_manifest_lock_and_workspace(bool cached)
    {
        using var box = new GitSandbox();
        box.CommitUpstream("extra package", ("Modules/com.extra/package.json", """{"name":"com.extra","version":"1.0.0"}"""));
        var project = box.Combine("framework-with-failing-mount");
        Directory.CreateDirectory(project);
        GitSandbox.Write(project, "test.project", "1");
        GitSandbox.Write(project, "Source/Modules/core/package.json", """{"name":"com.basis.core"}""");
        GitSandbox.Run(project, "init", "-q", "-b", "main");
        GitSandbox.Commit(project, "framework");
        var engine = new TestProjectEngine(failMountPackage: "com.extra");
        var bpm = new BpmService(box.Git, new ProjectService(new UnityProjectEngine(), engine));
        var initialized = bpm.InitContributor(project);
        Assert.True(initialized.Ok, initialized.Summary);
        var layout = engine.Layout(project);
        var manifestPath = BpmStore.ManifestPath(project);
        var lockPath = BpmStore.LockPath(project);
        var beforeManifest = File.ReadAllText(manifestPath);
        var beforeLock = File.Exists(lockPath) ? File.ReadAllText(lockPath) : null;

        var bare = layout.BareRepository("Extra");
        if (cached) GitSandbox.Run(project, "clone", "--bare", box.Upstream, bare);
        var result = await bpm.AddPinnedSourceAsync(project, "Extra", box.Upstream, null, ["com.extra"]);

        Assert.False(result.Ok);
        Assert.Contains(result.Issues, issue => issue.Message.Contains("Deliberate mount failure", StringComparison.Ordinal));
        Assert.Equal(beforeManifest, File.ReadAllText(manifestPath));
        Assert.Equal(beforeLock, File.Exists(lockPath) ? File.ReadAllText(lockPath) : null);
        Assert.False(Directory.Exists(layout.Clone("Extra")));
        Assert.DoesNotContain("com.extra", engine.Current.Dependencies.Keys);
        Assert.Equal(cached, Directory.Exists(bare));
        if (cached)
        {
            Assert.Equal(box.Upstream, GitSandbox.Run(bare, "remote", "get-url", "origin"));
            return;
        }
        using var corrected = new GitSandbox();
        corrected.CommitUpstream("correct source", ("Modules/com.extra/package.json", """{"name":"com.extra","version":"2.0.0"}"""));
        var retry = new BpmService(box.Git, new ProjectService(new TestProjectEngine()));
        var added = await retry.AddPinnedSourceAsync(project, "Extra", corrected.Upstream, null, ["com.extra"]);
        Assert.True(added.Ok, string.Join("\n", added.Issues));
        Assert.Equal(corrected.Upstream, GitSandbox.Run(bare, "remote", "get-url", "origin"));
    }

    [GitFact]
    public async Task Pinned_restores_use_engine_patterns_and_treat_meta_as_a_user_file_by_default()
    {
        using var box = new GitSandbox();
        const string edited = "Modules/com.extra/user.meta";
        var first = box.CommitUpstream("modules",
            ("test.project", "1"), ("unrelated", "root file"), ("Modules/com.extra/package.json", """{"name":"com.extra"}"""),
            (edited, "original"), ("Modules/com.off/package.json", """{"name":"com.off"}"""));
        var project = box.Combine("project");
        GitSandbox.Write(project, "test.project", "1");
        BpmStore.Update(project, (manifest, _) =>
        {
            manifest.Checkouts = new() { ["Basis"] = new() { Url = box.Upstream, Commit = first, Packages = "Modules" } };
            manifest.Packages["com.extra"] = new() { Version = "checkout:Basis" };
            manifest.Packages["com.off"] = new() { Version = "checkout:Basis", Enabled = "no" };
        });
        var other = new TestProjectEngine();
        var bpm = new BpmService(box.Git, new ProjectService(new UnityProjectEngine(), other));
        var resolved = await bpm.ResolveAsync(project);
        Assert.True(resolved.Ok, resolved.Summary);
        var restored = await bpm.RestoreAsync(project);
        Assert.True(restored.Ok, restored.Summary);
        var layout = other.Layout(project);
        var folder = layout.Clone("Basis");
        Assert.True(Directory.Exists(layout.BareRepository("Basis")));
        Assert.False(Directory.Exists(Path.Combine(project, ".basisdev")));
        Assert.False(Directory.Exists(Path.Combine(folder, "Modules/com.off")));
        Assert.False(File.Exists(Path.Combine(folder, "unrelated")));
        Assert.Equal(folder, Assert.Single((await bpm.StatusAsync(project)).Checkouts).Folder);
        Assert.Contains((await bpm.RestoreAsync(project)).Done, line => line.Contains("already at", StringComparison.Ordinal));

        GitSandbox.Write(folder, edited, "mine");
        var second = box.CommitUpstream("conflict", (edited, "theirs"));
        var refused = await bpm.MovePinAsync(project, "Basis", second);
        Assert.False(refused.Ok);
        Assert.Contains(edited, refused.Summary);
        Assert.Equal("mine", GitSandbox.Read(folder, edited));
        Assert.Equal(first, BpmStore.ReadManifest(project).Checkouts!["Basis"].Commit);
    }

    [Fact]
    public void The_engine_controls_precedence_and_which_editor_cache_is_visible()
    {
        using var t = new TempDir();
        var other = new TestProjectEngine();
        var unity = new UnityProjectEngine();
        t.WriteFile("Source/Modules/com.extra/package.json", """{"name":"com.extra"}""");
        t.WriteFile("Packages/com.extra/package.json", """{"name":"com.extra"}""");
        t.WriteFile("Packages/manifest.json", """{"dependencies":{"com.extra":"file:../Linked"}}""");
        t.WriteFile("Packages/packages-lock.json", """{"dependencies":{"com.cached":{"source":"git","hash":"abc"}}}""");
        t.WriteFile("Library/PackageCache/com.cached@abc/package.json", """{"name":"com.cached"}""");
        t.WriteFile("Linked/package.json", """{"name":"com.extra"}""");
        other.Current.Dependencies["com.extra"] = "file:../../Linked";

        var map = other.PackageMap(t.Path);
        var linked = Assert.Single(map.List());
        Assert.Equal(PackageOrigin.Local, linked.Origin);
        Assert.Equal(t.Combine("Linked"), linked.Root);
        Assert.Empty(map.LockedIds);
        Assert.Null(map.CachedPackage("com.cached"));
        map.ForgetLocked("com.cached");

        var upm = unity.PackageMap(t.Path);
        Assert.Equal(PackageOrigin.Embedded, upm.List().Single(p => p.Id == "com.extra").Origin);
        Assert.Equal(PackageOrigin.Cache, upm.List().Single(p => p.Id == "com.cached").Origin);
        Assert.Equal("abc", upm.LockedCommit("com.cached"));
    }

    [Fact]
    public void Package_links_and_metadata_follow_the_selected_workspace()
    {
        using var t = new TempDir();
        var layout = new TestProjectEngine().Layout(t.Path);
        t.WriteFile("Sources/Extras/package.json", "{}");
        var clone = layout.Clone("Extras");
        Assert.Equal(t.Combine("Sources/Extras"), clone);
        Assert.Equal(t.Combine("Sources/.private/extras.git"), layout.BareRepository("Extras"));
        var line = layout.ManifestLine(clone);
        Assert.Equal("file:../../Sources/Extras", line);
        Assert.Equal(clone, layout.LocalFolder(line));

        BpmStore.UpdateLocal(layout, state => state.Mounted = new() { ["com.extra"] = line });
        Assert.Equal(line, BpmStore.ReadLocal(layout).Mounted!["com.extra"]);
        Assert.True(File.Exists(t.Combine("Sources/.private/bpm-local.json")));
        Assert.False(File.Exists(t.Combine("Sources/bpm-local.json")));
        Assert.False(Directory.Exists(t.Combine(".basisdev")));
    }

    [Fact]
    public void Basis_dev_classification_reads_listed_packages_from_the_selected_layout()
    {
        using var t = new TempDir("basisdev-selected-layout");
        t.WriteFile("test.project", "test-version");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(engine);
        var layout = engine.Layout(t.Path);
        var entry = new BasisPackageEntry { Url = "https://example.test/com.listed.git", Ref = "v1.2.3" };
        BasisPackagesStore.Set(layout, "com.listed", entry);
        var git = new GitService(allowLocalRemotes: true);
        var registry = new MountRegistry(t.Combine("state"));
        var mounts = new MountService(git, projects, registry);
        var install = new BasisInstall
        {
            Engine = engine,
            RepoRoot = t.Path,
            ProjectPath = t.Path,
            Name = "Test project",
            HasProject = true,
        };

        var package = Assert.Single(new BasisDevService(git, projects, registry, mounts).Scan(install).Packages);

        Assert.Equal("com.listed", package.Id);
        Assert.Equal(entry.Url, package.Listed?.Url);
        Assert.Equal("Sources/com.listed", package.Sidecar?.Folder);
    }

    [Fact]
    public void Package_dependency_bookkeeping_stays_in_the_selected_metadata_directory()
    {
        using var t = new TempDir("package-dependency-selected-layout");
        var layout = new TestProjectEngine().Layout(t.Path);
        t.WriteFile("Source/Modules/basispackages.json", "{\"packages\":{\"com.dependency\":{\"url\":\"https://example.test/dependency.git\"}}}");

        BasisPackagesStore.MarkNeededBy(layout, "com.dependency", "com.consumer", installedForIt: true);
        Assert.Equal(new[] { "com.consumer" }, BpmStore.ReadManifest(layout).Packages["com.dependency"].NeededBy);

        BasisPackagesStore.MarkDirect(layout, "com.dependency");
        Assert.Null(BpmStore.ReadManifest(layout).Packages["com.dependency"].NeededBy);

        BasisPackagesStore.MarkNeededBy(layout, "com.dependency", "com.consumer", installedForIt: true);
        Assert.Equal(new[] { "com.dependency" }, BasisPackagesStore.ReleaseNeededBy(layout, "com.consumer"));
        Assert.True(File.Exists(t.Combine("bpm-manifest.json")));
        Assert.False(File.Exists(t.Combine("Source/Modules/basispackages.json")));
    }

    [Fact]
    public void Basis_dev_sidecars_use_the_selected_engine_layout()
    {
        using var t = new TempDir();
        var layout = new TestProjectEngine().Layout(t.Path);
        var clone = layout.Clone("com.test");
        Directory.CreateDirectory(clone);
        var sidecar = new BasisDevSidecar
        {
            Package = "com.test",
            Folder = BasisDevStore.RelativeFolder(t.Path, clone),
            Tool = BasisDevStore.ToolName,
        };

        BasisDevStore.Write(layout, sidecar);

        Assert.True(File.Exists(Path.Combine(layout.Metadata, "com.test.json")));
        Assert.Equal(clone, BasisDevStore.ResolveFolder(layout, BasisDevStore.Read(layout, "com.test")!.Folder));
        Assert.Single(BasisDevStore.List(layout));
        Assert.Empty(BasisDevStore.List(t.Path));
    }

    [Fact]
    public void Package_scaffolding_discovers_basis_assemblies_through_the_selected_engine()
    {
        using var t = new TempDir();
        t.WriteFile("test.project", "1");
        t.WriteFile("Source/Modules/com.basis.core/package.json", """{"name":"com.basis.core"}""");
        t.WriteFile("Source/Modules/com.basis.core/Basis.Core.asmdef", """{"name":"Basis.Core","includePlatforms":[]}""");
        var engine = new TestProjectEngine();

        var assembly = Assert.Single(PackageScaffoldService.FindBasisAssemblies(engine, t.Path));

        Assert.Equal("Basis.Core", assembly.Name);
        Assert.Equal("com.basis.core", assembly.PackageId);
    }

    [Fact]
    public async Task A_mixed_search_loads_and_saves_each_project_through_its_engine()
    {
        using var t = new TempDir();
        var unity = t.CreateDir("One");
        t.CreateDir("One/Assets");
        t.WriteFile("One/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.1.0f1");
        t.WriteFile("One/Packages/com.basis.framework/package.json", "{}");
        var other = t.CreateDir("Two");
        t.WriteFile("Two/test.project", "23.1");
        t.WriteFile("Two/open", "");
        t.WriteFile("Two/Source/Modules/com.basis.framework/package.json", "{}");
        var engine = new TestProjectEngine();
        var projects = new ProjectService(new UnityProjectEngine(), engine);
        var installs = new BasisInstallService(projects, new GitService());

        Assert.Equal(other, projects.Detect(t.Combine("Two/Source/Modules")).ResolvedPath);
        Assert.False(projects.IsProject(t.Path));
        Assert.True(projects.IsEditorOpen(other));
        Assert.False(projects.IsEditorOpen(unity));
        var found = installs.FindProjects(t.Path).ToList();
        Assert.Equal(2, found.Count);
        Assert.Contains(found, p => p.Engine == engine);
        Assert.Contains(found, p => p.Engine is UnityProjectEngine);
        Assert.Equal("com.basis.framework", Assert.Single(projects.ListEmbeddedPackages(other)).Id);

        var package = new PackageManifest { Dependencies = new() { ["com.example"] = "1.2.3" } };
        await projects.SaveManifestAsync(other, package);
        var install = await installs.LoadAsync(other);
        Assert.Same(engine, install.Engine);
        Assert.True(install.IsBasisCheckout);
        Assert.Equal("23.1", installs.ToProjectInfo(install).EditorVersion);
        Assert.Same(package, install.Manifest);
        Assert.False(Directory.Exists(t.Combine("Two/Packages")));
        Assert.Empty((await projects.LoadAsync(unity)).Manifest.Dependencies);
    }
}
