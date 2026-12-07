using System.Text.Json;
using BasisPM.Core.Services;
using BasisPM.Server.Models;
using BasisPM.Server.Services;
using BasisPM.Server.Tests.Infrastructure;
using Xunit;

namespace BasisPM.Server.Tests;

public sealed class RegistryFolderTests
{
    private static object Package(string id, string name, string gitUrl = "https://github.com/someone/repo.git") =>
        new { id, name, description = "d", author = "a", gitUrl };

    [Fact]
    public void Loads_packages_json_from_the_folder_in_file_order_and_derives_sources()
    {
        using var t = new TempDir();
        t.WriteFile("packages.json", JsonSerializer.Serialize(new[] { Package("com.b.two", "Two"), Package("com.a.one", "One", "https://github.com/BasisVR/one.git") }));

        var packages = PackageStore.LoadRegistry(t.Path);

        Assert.Equal(new[] { "com.b.two", "com.a.one" }, packages.Select(p => p.Id).ToArray());
        Assert.Equal("community", packages[0].Source);
        Assert.Equal("official", packages[1].Source);
        Assert.Equal(2, PackageStore.LoadRegistry(t.Combine("packages.json")).Count);
    }

    [Fact]
    public void The_first_entry_for_an_id_wins_and_entries_without_an_id_are_skipped()
    {
        using var t = new TempDir();
        t.WriteFile("packages.json", JsonSerializer.Serialize(new object[] { Package("com.a.one", "First"), Package("COM.A.ONE", "Second"), new { name = "No id" } }));

        Assert.Equal("First", PackageStore.LoadRegistry(t.Path).Single().Name);
    }

    [Fact]
    public void A_missing_or_broken_packages_json_loads_nothing()
    {
        using var t = new TempDir();
        Assert.Empty(PackageStore.LoadRegistry(t.Path));

        t.WriteFile("packages.json", "{ not json");
        Assert.Empty(PackageStore.LoadRegistry(t.Path));
    }

    [Fact]
    public void The_store_reads_a_registry_folder()
    {
        using var t = new TempDir();
        t.WriteFile("registry/packages.json", JsonSerializer.Serialize(new[] { Package("com.a.one", "One") }));

        var store = new PackageStore(t.Combine("data"), t.Combine("registry"));

        Assert.NotNull(store.Get("com.a.one"));
    }

    [Fact]
    public void The_registry_folder_comes_from_the_argument_then_the_environment()
    {
        using var t = new TempDir();
        var previous = Environment.GetEnvironmentVariable(RegistrySite.RegistryFolderEnvironment);
        try
        {
            Environment.SetEnvironmentVariable(RegistrySite.RegistryFolderEnvironment, null);
            Assert.Null(RegistrySite.RegistryFolder());
            Assert.Null(RegistrySite.RegistryFolder(" "));

            Environment.SetEnvironmentVariable(RegistrySite.RegistryFolderEnvironment, t.Combine("from-env"));
            Assert.Equal(t.Combine("from-env"), RegistrySite.RegistryFolder());
            Assert.Equal(t.Combine("given"), RegistrySite.RegistryFolder(t.Combine("given")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(RegistrySite.RegistryFolderEnvironment, previous);
        }
    }

    [Fact]
    public void Package_lists_fall_back_to_the_legacy_bundles_file()
    {
        using var t = new TempDir();
        t.WriteFile("bundles.json", "[]");
        Assert.EndsWith("bundles.json", RegistrySite.PackageListsFile(t.Path));

        t.WriteFile("packagelists.json", "[]");
        Assert.EndsWith("packagelists.json", RegistrySite.PackageListsFile(t.Path));
    }

    [Fact]
    public void Json_is_only_rewritten_when_it_changes_and_keeps_the_files_layout()
    {
        using var t = new TempDir();
        var value = new[] { new { id = "a", icon = "🎱" } };

        Assert.True(RegistrySite.WriteJsonIfChanged(t.Combine("new.json"), value));
        Assert.Equal("[\n  {\n    \"id\": \"a\",\n    \"icon\": \"🎱\"\n  }\n]\n", File.ReadAllText(t.Combine("new.json")));
        Assert.False(RegistrySite.WriteJsonIfChanged(t.Combine("new.json"), value));

        t.WriteFile("crlf.json", "[\r\n  {\r\n    \"id\": \"b\"\r\n  }\r\n]\r\n");
        Assert.True(RegistrySite.WriteJsonIfChanged(t.Combine("crlf.json"), value));
        Assert.Equal("[\r\n  {\r\n    \"id\": \"a\",\r\n    \"icon\": \"🎱\"\r\n  }\r\n]\r\n", File.ReadAllText(t.Combine("crlf.json")));
        Assert.False(RegistrySite.WriteJsonIfChanged(t.Combine("crlf.json"), value));

        t.WriteFile("compact.json", "[{\"id\":\"b\"}]");
        Assert.True(RegistrySite.WriteJsonIfChanged(t.Combine("compact.json"), value));
        Assert.Equal("[{\"id\":\"a\",\"icon\":\"🎱\"}]", File.ReadAllText(t.Combine("compact.json")));
    }

    [Fact]
    public void Only_real_surrogate_escapes_become_literal_characters()
    {
        Assert.Equal("\"🎱\"", JsonLiterals.UnescapeSurrogatePairs("\"\\uD83C\\uDFB1\""));
        Assert.Equal("\"\\\\uD83C\\uDFB1\"", JsonLiterals.UnescapeSurrogatePairs("\"\\\\uD83C\\uDFB1\""));
        Assert.Equal("\"\\\\\\\\🎱\"", JsonLiterals.UnescapeSurrogatePairs("\"\\\\\\\\\\uD83C\\uDFB1\""));
    }

    [Fact]
    public async Task Refresh_rewrites_the_four_feeds_in_place_and_leaves_everything_else_alone()
    {
        using var t = new TempDir();
        t.WriteFile("packages.json", JsonSerializer.Serialize(new object[]
        {
            new { id = "com.basis.labs", name = "Labs", description = "d", author = "BasisVR", gitUrl = "https://github.com/BasisVR/labs.git", stars = 7, version = "1.2.0",
                versions = new[] { new { version = "1.2.0", @ref = "v1.2.0" } } },
            new { id = "com.basis.core", name = "Core", description = "d", author = "BasisVR", gitUrl = "https://github.com/BasisVR/core.git", source = "built-in" },
            new { id = "com.someone.thing", name = "Thing", description = "d", author = "someone", gitUrl = "https://github.com/someone/thing.git", image = "https://evil.example.com/x.png" },
        }));
        t.WriteFile("packagelists.json", JsonSerializer.Serialize(new object[]
        {
            new { id = "basis-labs", name = "Basis Labs", preset = true, packages = new[] { new { id = "com.basis.labs", version = "https://github.com/BasisVR/labs.git" } } },
            new { id = "basis-recommended", name = "Basis Recommended", packages = Array.Empty<object>() },
        }));
        t.WriteFile("icons/com.someone.thing.png", "png");
        var untouched = new Dictionary<string, byte[]>
        {
            ["index.html"] = "<!DOCTYPE html>\r\n<title>Packages</title>\r\n"u8.ToArray(),
            ["registry.js"] = "window.x = 1;\n"u8.ToArray(),
            ["advisories.json"] = "[ ]\r\n"u8.ToArray(),
            ["checks.json"] = "{ \"format\": 1 }"u8.ToArray(),
        };
        foreach (var (name, bytes) in untouched)
        {
            File.WriteAllBytes(t.Combine(name), bytes);
        }

        var result = await new RegistryRefresher(null, null, null, crawlVersions: false).RefreshAsync(t.Path);

        Assert.Equal(new[] { "packages.json", "catalog.json", "packagelists.json", "bundles.json" }, result.Written);
        foreach (var (name, bytes) in untouched)
        {
            Assert.Equal(bytes, File.ReadAllBytes(t.Combine(name)));
        }
        Assert.Equal(new[] { "advisories.json", "bundles.json", "catalog.json", "checks.json", "index.html", "packagelists.json", "packages.json", "registry.js" },
            Directory.GetFiles(t.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());

        var packages = JsonSerializer.Deserialize<List<RegistryPackage>>(File.ReadAllText(t.Combine("packages.json")))!;
        Assert.Equal(new[] { "com.basis.labs", "com.basis.core", "com.someone.thing" }, packages.Select(p => p.Id).ToArray());
        Assert.Equal(new[] { "basis-labs", "built-in", "community" }, packages.Select(p => p.Source).ToArray());
        Assert.Equal(7, packages[0].Stars);
        Assert.Equal("v1.2.0", Assert.Single(packages[0].Versions!).Ref);
        Assert.Equal("icons/com.someone.thing.png", packages[2].Image);

        using var catalog = JsonDocument.Parse(File.ReadAllText(t.Combine("catalog.json")));
        Assert.Equal(3, catalog.RootElement.GetProperty("packages").EnumerateObject().Count());
        Assert.Equal(File.ReadAllText(t.Combine("packagelists.json")), File.ReadAllText(t.Combine("bundles.json")));
        using var lists = JsonDocument.Parse(File.ReadAllText(t.Combine("packagelists.json")));
        Assert.Equal(3, lists.RootElement[1].GetProperty("packages").GetArrayLength());

        var again = await new RegistryRefresher(null, null, null, crawlVersions: false).RefreshAsync(t.Path);
        Assert.Empty(again.Written);
    }

    [Fact]
    public async Task Refresh_tags_a_package_with_every_source_it_belongs_to()
    {
        using var t = new TempDir();
        t.WriteFile("packages.json", JsonSerializer.Serialize(new[]
        {
            Package("com.basis.labs", "Labs", "https://github.com/BasisVR/labs.git"),
            Package("com.other.labs", "Other labs"),
            Package("com.basis.alone", "Alone", "https://github.com/BasisVR/alone.git"),
            Package("com.other.alone", "Other"),
        }));
        t.WriteFile("packagelists.json", JsonSerializer.Serialize(new[]
        {
            new { id = "basis-labs", name = "Basis Labs", preset = true, packages = new[] { new { id = "com.basis.labs", version = "1.0.0" }, new { id = "com.other.labs", version = "1.0.0" } } },
        }));

        await new RegistryRefresher(null, null, null, crawlVersions: false).RefreshAsync(t.Path);

        var written = JsonSerializer.Deserialize<List<RegistryPackage>>(File.ReadAllText(t.Combine("packages.json")))!.ToDictionary(p => p.Id);
        Assert.Equal(new[] { "official", "basis-labs" }, written["com.basis.labs"].Sources);
        Assert.Equal(new[] { "community", "basis-labs" }, written["com.other.labs"].Sources);
        Assert.Equal(new[] { "official" }, written["com.basis.alone"].Sources);
        Assert.Equal(new[] { "community" }, written["com.other.alone"].Sources);
        Assert.Equal("basis-labs", written["com.basis.labs"].Source);
        Assert.Contains("\"sources\"", File.ReadAllText(t.Combine("catalog.json")));
    }

    [Fact]
    public async Task Refresh_needs_a_packages_json()
    {
        using var t = new TempDir();
        await Assert.ThrowsAsync<FileNotFoundException>(() => new RegistryRefresher(null, null, null, crawlVersions: false).RefreshAsync(t.Path));
    }
}
