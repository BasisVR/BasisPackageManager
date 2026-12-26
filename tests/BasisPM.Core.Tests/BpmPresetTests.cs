using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Core.Tests.TestSupport;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class BpmPresetTests
{
    private sealed class World : IDisposable
    {
        private readonly TempDir _temp = new("bpm-preset");

        public World()
        {
            Project = _temp.CreateDir("Repo/Proj");
            _temp.WriteFile("Repo/Proj/Packages/manifest.json", """{ "dependencies": { "com.unity.ugui": "2.0.0" } }""");
            foreach (var id in new[] { "com.p.a", "com.p.b", "com.p.c" })
            {
                _temp.WriteFile($"Shared/{id}/package.json", $$"""{ "name": "{{id}}", "version": "1.0.0" }""");
            }
            _temp.WriteFile("Other/com.p.b/package.json", """{ "name": "com.p.b", "version": "2.0.0" }""");
        }

        public string Project { get; }
        public BpmService Bpm { get; } = new(new GitService(allowLocalRemotes: true)) { PackageLists = _ => Task.FromResult<IReadOnlyList<PackageList>?>(Array.Empty<PackageList>()), Catalogs = _ => Task.FromResult<Catalog?>(null) };

        public string WriteFile(string path, string content) => _temp.WriteFile(path, content);

        public void Manifest(string json) => _temp.WriteFile("Repo/Proj/bpm-manifest.json", json);

        public Dictionary<string, string> Mounts() =>
            System.Text.Json.JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(Path.Combine(Project, "Packages", "manifest.json")))!.Dependencies;

        public void Dispose() => _temp.Dispose();
    }

    private static string Preset(string id, params (string Id, string Version)[] packages) =>
        System.Text.Json.JsonSerializer.Serialize(new { id, name = id, packages = packages.Select(p => new { id = p.Id, version = p.Version }) });

    [Fact]
    public async Task A_preset_is_locked_as_if_listed_with_file_paths_moved_to_the_project()
    {
        using var w = new World();
        w.WriteFile("Repo/Proj/bpm-presets/labs.json", Preset("labs", ("com.p.a", "file:../../../Shared/com.p.a"), ("com.p.c", "file:../../../Shared/com.p.c")));
        w.Manifest("""{ "format": 1, "presets": [ "labs" ] }""");

        var locked = await w.Bpm.ResolveAsync(w.Project);

        Assert.True(locked.Ok, locked.Summary);
        var lockFile = BpmStore.ReadLock(w.Project);
        Assert.Equal("file:../../Shared/com.p.a", lockFile.Packages["com.p.a"].Version);
        Assert.Equal("labs", lockFile.Packages["com.p.a"].Preset);
        Assert.Equal("labs", lockFile.Packages["com.p.c"].Preset);
        Assert.Empty(BpmStore.ReadManifest(w.Project).Packages);
        Assert.Contains("came from preset(s) labs", locked.Summary);

        var mounted = await w.Bpm.MountAsync(w.Project);

        Assert.True(mounted.Ok, mounted.Summary);
        Assert.Equal("file:../../../Shared/com.p.a", w.Mounts()["com.p.a"]);
        var report = await w.Bpm.StatusAsync(w.Project);
        Assert.Equal("labs", report.Mounts.Single(m => m.Id == "com.p.a").Preset);
        Assert.DoesNotContain(report.Issues, i => i.Level != BpmIssueLevel.Info);
    }

    [Fact]
    public async Task The_manifest_wins_over_a_preset_and_can_turn_one_of_its_packages_off()
    {
        using var w = new World();
        w.WriteFile("Repo/Proj/bpm-presets/labs.json", Preset("labs", ("com.p.a", "file:../../../Shared/com.p.a"), ("com.p.b", "file:../../../Shared/com.p.b"), ("com.p.c", "file:../../../Shared/com.p.c")));
        w.Manifest("""
            { "presets": [ "labs" ], "packages": {
                "com.p.b": { "version": "file:../../Other/com.p.b" },
                "com.p.c": { "enabled": "no" } } }
            """);

        var locked = await w.Bpm.ResolveAsync(w.Project);

        Assert.True(locked.Ok, locked.Summary);
        var lockFile = BpmStore.ReadLock(w.Project);
        Assert.Equal("file:../../Other/com.p.b", lockFile.Packages["com.p.b"].Version);
        Assert.Equal("2.0.0", lockFile.Packages["com.p.b"].PackageVersion);
        Assert.Null(lockFile.Packages["com.p.b"].Preset);
        Assert.False(lockFile.Packages.ContainsKey("com.p.c"));
        Assert.Equal("labs", lockFile.Packages["com.p.a"].Preset);
        var written = File.ReadAllText(BpmStore.ManifestPath(w.Project));
        Assert.Contains("\"com.p.c\": {\n      \"enabled\": \"no\"\n    }", written);
    }

    [Fact]
    public async Task Turning_a_preset_package_off_and_on_writes_and_removes_a_switch_only_entry()
    {
        using var w = new World();
        w.WriteFile("Repo/Proj/bpm-presets/labs.json", Preset("labs", ("com.p.a", "file:../../../Shared/com.p.a")));
        w.Manifest("""{ "presets": [ "labs" ] }""");
        Assert.True((await w.Bpm.ResolveAsync(w.Project)).Ok);

        BpmService.SetEnabled(w.Project, "com.p.a", false);
        Assert.Equal("", BpmStore.ReadManifest(w.Project).Packages["com.p.a"].Version);
        Assert.True((await w.Bpm.ResolveAsync(w.Project)).Ok);
        Assert.False(BpmStore.ReadLock(w.Project).Packages.ContainsKey("com.p.a"));

        BpmService.SetEnabled(w.Project, "com.p.a", true);
        Assert.Empty(BpmStore.ReadManifest(w.Project).Packages);
        Assert.True((await w.Bpm.ResolveAsync(w.Project)).Ok);
        Assert.Equal("labs", BpmStore.ReadLock(w.Project).Packages["com.p.a"].Preset);
    }

    [Fact]
    public async Task Two_presets_with_one_package_use_the_first_and_warn()
    {
        using var w = new World();
        w.WriteFile("Repo/first.json", Preset("first", ("com.p.b", "file:../Shared/com.p.b")));
        w.WriteFile("Repo/second.json", Preset("second", ("com.p.b", "file:../Other/com.p.b"), ("com.p.a", "file:../Shared/com.p.a")));
        w.Manifest("""{ "presets": [ "../first.json", "../second.json" ] }""");

        var locked = await w.Bpm.ResolveAsync(w.Project);

        Assert.True(locked.Ok, locked.Summary);
        var lockFile = BpmStore.ReadLock(w.Project);
        Assert.Equal("file:../../Shared/com.p.b", lockFile.Packages["com.p.b"].Version);
        Assert.Equal("../first.json", lockFile.Packages["com.p.b"].Preset);
        Assert.Equal("../second.json", lockFile.Packages["com.p.a"].Preset);
        Assert.Contains(locked.Issues, i => i.Level == BpmIssueLevel.Warning && i.Subject == "com.p.b" && i.Message.Contains("../first.json comes first"));
    }

    [Fact]
    public async Task Removing_a_preset_unmounts_only_the_packages_it_brought_in()
    {
        using var w = new World();
        w.WriteFile("Repo/Proj/bpm-presets/labs.json", Preset("labs", ("com.p.a", "file:../../../Shared/com.p.a"), ("com.p.b", "file:../../../Shared/com.p.b")));
        w.Manifest("""{ "packages": { "com.p.b": { "version": "file:../../Shared/com.p.b" } } }""");

        var added = await w.Bpm.AddPresetAsync(w.Project, "labs");
        Assert.True(added.Ok, added.Summary);
        Assert.Equal(new[] { "labs" }, BpmStore.ReadManifest(w.Project).Presets);
        Assert.True((await w.Bpm.ResolveAsync(w.Project)).Ok);
        Assert.True((await w.Bpm.MountAsync(w.Project)).Ok);
        Assert.True(w.Mounts().ContainsKey("com.p.a"));
        Assert.True(w.Mounts().ContainsKey("com.p.b"));

        var removed = BpmService.RemovePreset(w.Project, "labs");
        Assert.True(removed.Ok, removed.Summary);
        Assert.Null(BpmStore.ReadManifest(w.Project).Presets);
        Assert.Contains(BpmStore.ReadLock(w.Project).Packages, p => p.Value.Preset == "labs");
        Assert.Contains((await w.Bpm.StatusAsync(w.Project)).Issues, i => i.Subject == "com.p.a" && i.Message.Contains("doesn't use any more"));
        Assert.True((await w.Bpm.ResolveAsync(w.Project)).Ok);
        var mounted = await w.Bpm.MountAsync(w.Project);

        Assert.True(mounted.Ok, mounted.Summary);
        Assert.Contains("Unmounted com.p.a.", mounted.Done);
        Assert.False(w.Mounts().ContainsKey("com.p.a"));
        Assert.Equal("file:../../../Shared/com.p.b", w.Mounts()["com.p.b"]);
        Assert.Equal("2.0.0", w.Mounts()["com.unity.ugui"]);
        Assert.False(BpmService.RemovePreset(w.Project, "labs").Ok);
    }

    [Fact]
    public async Task A_preset_file_named_by_path_is_found_by_its_id_when_removed()
    {
        using var w = new World();
        var file = w.WriteFile("Repo/team.json", Preset("team", ("com.p.a", "file:../Shared/com.p.a")));
        w.Manifest("""{ "format": 1 }""");

        var added = await w.Bpm.AddPresetAsync(w.Project, file);

        Assert.True(added.Ok, added.Summary);
        Assert.Equal(new[] { "../team.json" }, BpmStore.ReadManifest(w.Project).Presets);
        Assert.Contains("already uses", (await w.Bpm.AddPresetAsync(w.Project, "../team.json")).Summary);
        Assert.True(BpmService.RemovePreset(w.Project, "team").Ok);
    }

    [Fact]
    public async Task An_unknown_preset_is_not_added()
    {
        using var w = new World();
        w.Manifest("""{ "format": 1 }""");

        var added = await w.Bpm.AddPresetAsync(w.Project, "nothing-here");

        Assert.False(added.Ok);
        Assert.Null(BpmStore.ReadManifest(w.Project).Presets);
    }

    [GitFact]
    public async Task A_registry_preset_locks_its_releases_when_the_caller_passes_no_catalog()
    {
        using var w = new World();
        var commit = new string('a', 40);
        var list = new PackageList { Id = "remote", Name = "Remote", Preset = true, Packages = { new PackageListEntry { Id = "com.p.z", GitUrl = "https://example.com/z.git", Version = "1.0.0" } } };
        var catalog = new Catalog();
        catalog.Packages["com.p.z"] = new CatalogPackage { Versions = { ["1.0.0"] = new CatalogPackageVersion { Name = "com.p.z", Version = "1.0.0", Url = "https://github.com/p/z.git", Commit = commit } } };
        var bpm = new BpmService(new GitService()) { PackageLists = _ => Task.FromResult<IReadOnlyList<PackageList>?>(new[] { list }), Catalogs = _ => Task.FromResult<Catalog?>(catalog) };
        w.Manifest("""{ "presets": [ "remote" ] }""");

        var locked = await bpm.ResolveAsync(w.Project);

        Assert.True(locked.Ok, locked.Summary);
        var package = BpmStore.ReadLock(w.Project).Packages["com.p.z"];
        Assert.EndsWith("#" + commit, package.Version);
        Assert.Equal("remote", package.Preset);
    }

    [Fact]
    public async Task A_registry_preset_cannot_use_a_local_folder()
    {
        using var w = new World();
        var list = new PackageList { Id = "remote", Name = "Remote", Preset = true, Packages = { new PackageListEntry { Id = "com.p.a", Version = "file:../Shared/com.p.a" } } };
        var bpm = new BpmService(new GitService()) { PackageLists = _ => Task.FromResult<IReadOnlyList<PackageList>?>(new[] { list }) };
        w.Manifest("""{ "presets": [ "remote" ] }""");

        var locked = await bpm.ResolveAsync(w.Project);

        Assert.False(locked.Ok);
        Assert.Contains(locked.Issues, i => i.Level == BpmIssueLevel.Error && i.Subject == "com.p.a" && i.Message.Contains("registry"));
    }

    [Fact]
    public async Task Presets_list_basis_labs_first_then_the_project_the_checkout_and_registry_presets()
    {
        using var w = new World();
        w.WriteFile("Repo/Proj/bpm-presets/aaa.json", Preset("aaa"));
        w.WriteFile("Repo/clone/Basis/Packages/com.p.x/package.json", """{ "name": "com.p.x", "version": "1.0.0" }""");
        w.WriteFile("Repo/clone/Basis/bpm-presets/basis-labs.json", Preset("basis-labs", ("com.p.a", "file:../../../../Shared/com.p.a")));
        w.Manifest("""{ "checkouts": { "Basis": { "path": "../clone", "held": "inline" } } }""");
        var lists = new[] { new PackageList { Id = "zzz", Name = "zzz", Preset = true }, new PackageList { Id = "plain", Name = "plain" } };
        var bpm = new BpmService(new GitService()) { PackageLists = _ => Task.FromResult<IReadOnlyList<PackageList>?>(lists) };

        var presets = await bpm.ListPresetsAsync(w.Project);

        Assert.Equal(new[] { "basis-labs", "aaa", "zzz" }, presets.Select(p => p.Reference));
        Assert.Equal(new[] { BpmPresetSource.Basis, BpmPresetSource.Project, BpmPresetSource.Registry }, presets.Select(p => p.Source));

        BpmStore.Update(w.Project, (m, _) => m.Presets = new List<string> { "basis-labs" });
        var locked = await bpm.ResolveAsync(w.Project);

        Assert.True(locked.Ok, locked.Summary);
        Assert.Equal("file:../../Shared/com.p.a", BpmStore.ReadLock(w.Project).Packages["com.p.a"].Version);
    }

    [Theory]
    [InlineData("file:../../../BasisPackages/com.x", "file:../../BasisPackages/com.x")]
    [InlineData("https://github.com/o/x.git#v1", "https://github.com/o/x.git#v1")]
    [InlineData("checkout:Basis", "checkout:Basis")]
    [InlineData("^1.2.0", "^1.2.0")]
    public void Preset_versions_are_rebased_only_when_they_are_folders(string version, string expected)
    {
        var project = Path.Combine(Path.GetTempPath(), "Github", "Basis", "Basis");
        Assert.Equal(expected, BpmService.RebaseVersion(version, Path.Combine(project, "bpm-presets"), project));
        Assert.Null(BpmService.RebaseVersion("file:../x", null, project));
    }
}
