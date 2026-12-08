using System.Text.Json;
using BasisPM.Server.Services;
using BasisPM.Server.Tests.Infrastructure;
using Xunit;

namespace BasisPM.Server.Tests;

public sealed class LtsRegistryTests
{
    private const string Branch = "long-term-support-20261208";

    private static TempDir Registry()
    {
        var t = new TempDir();
        t.WriteFile("packages.json", JsonSerializer.Serialize(new object[]
        {
            new { id = "com.basis.a", name = "A", description = "d", author = "a", gitUrl = "https://github.com/BasisVR/a.git", version = "1.1.0",
                versions = new object[] { new { version = "1.1.0", @ref = "v1.1.0" }, new { version = "1.0.0", @ref = "v1.0.0" } } },
            new { id = "com.basis.b", name = "B", description = "d", author = "a", gitUrl = "https://github.com/BasisVR/b.git", version = "0.2.0",
                versions = new object[] { new { version = "0.2.0", @ref = "v0.2.0" } } },
            new { id = "com.other.untagged", name = "U", description = "d", author = "a", gitUrl = "https://github.com/other/u.git", version = "0.1.0",
                versions = new object[] { new { version = "0.1.0" } } },
        }));
        t.WriteFile("packagelists.json", JsonSerializer.Serialize(new object[]
        {
            new { id = "basis-labs", name = "Basis Labs", preset = true, packages = new object[]
            {
                new { id = "com.basis.a", version = "1.0.0" },
                new { id = "com.basis.b", gitUrl = "https://github.com/BasisVR/b.git" },
                new { id = "com.other.untagged", version = "https://github.com/other/u.git" },
            } },
            new { id = "not-a-preset", name = "Other", packages = new object[] { new { id = "com.basis.b", version = "0.2.0" } } },
        }));
        return t;
    }

    [Fact]
    public void Cutting_records_each_preset_package_at_its_asked_or_newest_tagged_version()
    {
        using var t = Registry();
        var cut = LtsRegistry.Cut(t.Path, Branch, new DateOnly(2026, 12, 8), replace: false);

        Assert.True(cut.Ok, cut.Message);
        Assert.Equal("1.0.0", cut.Packages["com.basis.a"]);
        Assert.Equal("0.2.0", cut.Packages["com.basis.b"]);
        Assert.Contains(cut.Skipped, s => s.StartsWith("com.other.untagged", StringComparison.Ordinal));
        var written = LtsRegistry.Read(t.Path)[Branch];
        Assert.Equal("2026-12-08", written.Cut);
        Assert.Equal(2, written.Packages.Count);
        Assert.Empty(LtsRegistry.Check(t.Path, BasisPM.Server.Services.PackageStore.LoadRegistry(t.Path)));
    }

    [Fact]
    public void Cutting_again_needs_replace_and_other_branch_names_are_refused()
    {
        using var t = Registry();
        Assert.True(LtsRegistry.Cut(t.Path, Branch, new DateOnly(2026, 12, 8), replace: false).Ok);
        Assert.False(LtsRegistry.Cut(t.Path, Branch, new DateOnly(2026, 12, 9), replace: false).Ok);
        Assert.True(LtsRegistry.Cut(t.Path, Branch, new DateOnly(2026, 12, 9), replace: true).Ok);
        Assert.False(LtsRegistry.Cut(t.Path, "developer", new DateOnly(2026, 12, 9), replace: false).Ok);
    }

    [Fact]
    public void Check_flags_bad_branches_dates_and_unknown_packages()
    {
        using var t = Registry();
        t.WriteFile("lts.json", """
        {
          "developer": { "cut": "2026-12-08", "packages": {} },
          "long-term-support-20261208": { "cut": "8/12/2026", "packages": { "com.basis.a": "9.9.9", "com.missing": "1.0.0", "com.basis.b": "soon" } }
        }
        """);
        var issues = LtsRegistry.Check(t.Path, BasisPM.Server.Services.PackageStore.LoadRegistry(t.Path)).ToList();

        Assert.Contains(issues, i => i.Error && i.Message.Contains("isn't a long-term-support branch name"));
        Assert.Contains(issues, i => i.Error && i.Message.Contains("cut date"));
        Assert.Contains(issues, i => i.Error && i.Package == "com.missing");
        Assert.Contains(issues, i => i.Error && i.Package == "com.basis.b");
        Assert.Contains(issues, i => !i.Error && i.Package == "com.basis.a");
    }
}
