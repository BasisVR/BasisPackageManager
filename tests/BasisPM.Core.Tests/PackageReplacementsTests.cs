using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Core.Tests.TestSupport;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class PackageReplacementsTests
{
    private static CatalogPackageVersion Version(string id, string version, string[]? replaces = null, params string[] needs) => new()
    {
        Name = id,
        DisplayName = id,
        Version = version,
        Url = $"https://github.com/x/{id}.git",
        LegacyPackages = replaces?.ToList(),
        Dependencies = needs.Length == 0 ? null : needs.ToDictionary(n => n, _ => "^1.0.0"),
    };

    private static Catalog CatalogOf(params CatalogPackageVersion[] versions)
    {
        var catalog = new Catalog { Name = "test" };
        foreach (var version in versions)
        {
            if (!catalog.Packages.TryGetValue(version.Name, out var package))
            {
                catalog.Packages[version.Name] = package = new CatalogPackage();
            }
            package.Versions[version.Version] = version;
        }
        return catalog;
    }

    [Theory]
    [InlineData("""["com.old", 3, {"a": [1]}, null, "", "com.older"]""", new[] { "com.old", "com.older" })]
    [InlineData("""{"com.old": "1.0.0"}""", new string[0])]
    [InlineData("\"com.old\"", new string[0])]
    public void The_list_is_read_whatever_else_is_in_it(string json, string[] expected)
    {
        var package = PackageJsonFile.Parse($$"""{ "name": "com.new", "legacyPackages": {{json}}, "version": "1.0.0" }""");
        Assert.Equal("1.0.0", package!.Version);
        Assert.Equal(expected, package.LegacyPackages ?? new List<string>());
    }

    [Fact]
    public void A_package_cannot_replace_itself_unity_or_a_bad_name() =>
        Assert.Equal(new[] { "com.old" }, PackageReplacements.Clean("com.new", new[] { "COM.NEW", "com.unity.ugui", "../x", " com.old ", "com.OLD" }));

    [Fact]
    public void An_installed_package_replaces_what_it_or_the_registry_lists_for_its_version()
    {
        using var temp = new TempDir("replaces");
        temp.WriteFile("P/Packages/manifest.json", """{ "dependencies": { "com.new": "file:../dev/com.new", "com.old": "file:../dev/com.old", "com.byregistry": "1.0.0", "com.later": "1.0.0" } }""");
        temp.WriteFile("P/dev/com.new/package.json", """{ "name": "com.new", "version": "1.0.0", "legacyPackages": [ "com.old", "com.absent", "com.folder" ] }""");
        temp.WriteFile("P/dev/com.old/package.json", """{ "name": "com.old", "version": "1.0.0" }""");
        temp.WriteFile("P/Packages/com.folder/package.json", """{ "name": "com.folder", "version": "1.0.0" }""");
        var catalog = CatalogOf(Version("com.new", "1.0.0", new[] { "com.byregistry" }), Version("com.new", "2.0.0", new[] { "com.later" }));
        var project = temp.Combine("P");

        Assert.Equal(new PackageReplacement[] { new("com.old", "com.new", false), new("com.folder", "com.new", true), new("com.byregistry", "com.new", false) }, PackageReplacements.Find(project, "com.new", catalog));
        Assert.Empty(PackageReplacements.Find(project, "com.old", catalog));
        Assert.Empty(PackageReplacements.Find(project, "com.absent", catalog));

        var present = PackageDependencies.PresentIds(project, catalog);
        Assert.Contains("com.absent", present);
        Assert.DoesNotContain("com.unknown", present);
    }

    [Fact]
    public void A_replaced_dependency_is_not_installed_for_another_package()
    {
        var catalog = CatalogOf(Version("com.pro", "1.0.0", new[] { "com.tool" }), Version("com.app", "1.0.0", null, "com.tool", "com.core"), Version("com.tool", "1.0.0"), Version("com.core", "1.0.0"));
        var catalogs = new CatalogService();
        PackageListEntry[] List(params string[] ids) => ids.Select(id => new PackageListEntry { Id = id }).ToArray();

        var together = PackageBatchInstaller.Plan(catalog, catalogs, List("com.pro", "com.app"), new PackageManifest(), _ => false);
        Assert.Equal(new[] { "com.app", "com.core", "com.pro" }, together.Install.Select(p => p.Id).Order());

        var after = PackageBatchInstaller.Plan(catalog, catalogs, List("com.app"), new PackageManifest(), id => id == "com.pro", isReplaced: id => id == "com.tool");
        Assert.Equal(new[] { "com.core", "com.app" }, after.Install.Select(p => p.Id));

        var asked = PackageBatchInstaller.Plan(catalog, catalogs, List("com.tool"), new PackageManifest(), id => id == "com.pro", isReplaced: id => id == "com.tool");
        Assert.Equal(new[] { "com.tool" }, asked.Install.Select(p => p.Id));
    }

    [GitFact]
    public async Task The_lock_leaves_out_what_a_locked_package_replaces()
    {
        using var temp = new TempDir("replaces-lock");
        string Repo(string id, string rest)
        {
            var source = temp.CreateDir("src/" + id);
            GitSandbox.Run(source, "init", "-q", "-b", "main");
            temp.WriteFile($"src/{id}/package.json", $$"""{ "name": "{{id}}", "version": "1.0.0"{{rest}} }""");
            GitSandbox.Run(source, "add", "-A");
            GitSandbox.Run(source, "commit", "-q", "-m", "package");
            var url = new Uri(source).AbsoluteUri;
            return (url.EndsWith(".git") ? url : url + "/.git") + "#" + GitSandbox.Run(source, "rev-parse", "HEAD").Trim();
        }
        var catalog = CatalogOf(Version("com.pro", "1.0.0", new[] { "com.tool", "com.mine" }), Version("com.tool", "1.0.0", null, "com.core"), Version("com.core", "1.0.0"), Version("com.mine", "1.0.0"));
        foreach (var version in catalog.Packages.Values.SelectMany(p => p.Versions.Values))
        {
            version.Url = $"https://github.com/x/{version.Name}.git";
            version.Commit = Repo(version.Name, "").Split('#')[1];
        }
        var project = temp.CreateDir("Repo/Proj");
        temp.WriteFile("Repo/Proj/Packages/manifest.json", """{ "dependencies": {} }""");
        temp.WriteFile("Repo/Proj/bpm-presets/labs.json", """{ "id": "labs", "name": "labs", "packages": [ { "id": "com.tool", "version": "1.0.0" } ] }""");
        temp.WriteFile("Repo/Proj/bpm-manifest.json", """{ "format": 1, "presets": [ "labs" ], "packages": { "com.mine": { "version": "1.0.0" } } }""");
        var bpm = new BpmService(new GitService(allowLocalRemotes: true)) { PackageLists = _ => Task.FromResult<IReadOnlyList<PackageList>?>(Array.Empty<PackageList>()), Catalogs = _ => Task.FromResult<Catalog?>(catalog) };

        var before = await bpm.ResolveAsync(project, catalog);
        Assert.True(before.Ok, before.Summary);
        Assert.Equal(new[] { "com.core", "com.mine", "com.tool" }, BpmStore.ReadLock(project).Packages.Keys.Order());

        temp.WriteFile("Repo/Proj/bpm-manifest.json", """{ "format": 1, "presets": [ "labs" ], "packages": { "com.mine": { "version": "1.0.0" }, "com.pro": { "version": "1.0.0" } } }""");
        var after = await bpm.ResolveAsync(project, catalog);

        Assert.True(after.Ok, after.Summary);
        Assert.Equal(new[] { "com.mine", "com.pro" }, BpmStore.ReadLock(project).Packages.Keys.Order());
        Assert.Contains("Left out com.tool: com.pro replaces it.", after.Summary);
        Assert.Contains(after.Issues, i => i.Level == BpmIssueLevel.Warning && i.Subject == "com.mine");
    }
}
