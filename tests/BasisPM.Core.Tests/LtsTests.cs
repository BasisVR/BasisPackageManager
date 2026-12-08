using System.Text.Json;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class LtsTests
{
    private const string Branch = "long-term-support-20261208";

    private static LtsRelease Release(params (string Id, string Version)[] packages) => new()
    {
        Cut = "2026-12-08",
        Packages = packages.ToDictionary(p => p.Id, p => p.Version, StringComparer.OrdinalIgnoreCase),
    };

    private static CatalogPackage Entry(params (string Version, string[]? Lts)[] versions) => new()
    {
        Versions = versions.ToDictionary(v => v.Version, v => new CatalogPackageVersion
        {
            Version = v.Version,
            Basis = v.Lts is null ? null : new BasisCompatibility { Lts = v.Lts.ToList() },
        }),
    };

    [Fact]
    public void Known_good_is_the_recorded_version_unless_a_newer_release_lists_the_branch()
    {
        var release = Release(("com.example.a", "1.0.0"));
        Assert.Equal("1.0.0", LtsService.KnownGood(release, Branch, "com.example.a", Entry(("1.0.0", null), ("2.0.0", null))));
        Assert.Equal("1.0.2", LtsService.KnownGood(release, Branch, "com.example.a", Entry(("1.0.0", null), ("1.0.2", new[] { Branch }), ("2.0.0", null), ("2.1.0", new[] { "long-term-support-20260916" }))));
        Assert.Null(LtsService.KnownGood(release, Branch, "com.example.other", Entry(("1.0.0", null))));
    }

    [Fact]
    public void Only_a_known_long_term_support_branch_finds_a_record()
    {
        var releases = LtsService.Normalize(new Dictionary<string, LtsRelease> { [Branch] = Release(("com.example.a", "1.0.0")) });
        Assert.NotNull(LtsService.Find(releases, Branch));
        Assert.Null(LtsService.Find(releases, "developer"));
        Assert.Null(LtsService.Find(releases, "long-term-support-20260916"));
    }

    [Fact]
    public void Holding_a_project_to_its_lts_changes_only_registry_versioned_preset_packages()
    {
        var packages = new Dictionary<string, BpmPresetPackage>(StringComparer.OrdinalIgnoreCase)
        {
            ["com.example.a"] = new("com.example.a", "1.3.0", "basis-labs"),
            ["com.example.b"] = new("com.example.b", "2.0.0", "basis-labs"),
            ["com.example.git"] = new("com.example.git", "https://github.com/example/git.git", "basis-labs"),
            ["com.example.new"] = new("com.example.new", "0.1.0", "basis-labs"),
        };
        var release = Release(("com.example.a", "1.0.0"), ("com.example.b", "2.0.0"), ("com.example.git", "1.0.0"));
        var catalog = new Catalog();
        catalog.Packages["com.example.a"] = Entry(("1.0.0", null), ("1.0.1", new[] { Branch }), ("1.3.0", null));

        var (held, count, fixes) = BpmService.HoldToLts(packages, Branch, release, catalog);

        Assert.Equal("1.0.1", held["com.example.a"].Version);
        Assert.Equal("2.0.0", held["com.example.b"].Version);
        Assert.Equal("https://github.com/example/git.git", held["com.example.git"].Version);
        Assert.Equal("0.1.0", held["com.example.new"].Version);
        Assert.Equal(2, count);
        Assert.Equal(new[] { "com.example.a 1.0.1" }, fixes);
    }

    [Fact]
    public void The_lts_list_round_trips_through_package_json()
    {
        var json = """{ "name": "com.example.a", "version": "1.0.1", "basis": { "channels": ["lts"], "lts": ["long-term-support-20261208"] } }""";
        var package = JsonSerializer.Deserialize<UpmPackageJson>(json)!;
        Assert.Equal(new[] { Branch }, package.Basis!.Lts);
        var written = JsonSerializer.Serialize(package);
        Assert.Contains("\"lts\":[\"long-term-support-20261208\"]", written);
    }

    [Fact]
    public void Lts_branch_comes_from_the_default_checkout()
    {
        var manifest = new BpmManifest { Checkouts = new Dictionary<string, BpmCheckout> { ["basis"] = new BpmCheckout { Branch = Branch } } };
        Assert.Equal(Branch, BpmService.LtsBranch(manifest));
        manifest.Checkouts["basis"].Branch = "developer";
        Assert.Null(BpmService.LtsBranch(manifest));
    }
}
