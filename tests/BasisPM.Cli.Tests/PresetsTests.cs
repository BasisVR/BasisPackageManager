using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.Cli.Tests;

public sealed class PresetsTests
{
    [Fact]
    public async Task Add_preset_locks_and_mounts_and_remove_preset_unmounts()
    {
        using var cli = new CliHarness("{ \"name\": \"Test registry\", \"packages\": { } }");
        var project = Environment.CurrentDirectory;
        cli.Temp.WriteFile("work/Packages/manifest.json", "{ \"dependencies\": { } }");
        cli.Temp.WriteFile("work/bpm-manifest.json", "{ \"format\": 1 }");
        cli.Temp.WriteFile("Shared/com.p.a/package.json", "{ \"name\": \"com.p.a\", \"version\": \"1.0.0\" }");
        cli.Temp.WriteFile("work/bpm-presets/labs.json", "{ \"id\": \"labs\", \"name\": \"Labs\", \"packages\": [ { \"id\": \"com.p.a\", \"version\": \"file:../../Shared/com.p.a\" } ] }");

        Assert.Equal(0, await cli.RunAsync("presets", "--json"));
        Assert.Contains("\"id\": \"labs\"", cli.Stdout);

        Assert.Equal(0, await cli.RunAsync("add-preset", "labs"));
        Assert.Equal(new[] { "labs" }, BpmStore.ReadManifest(project).Presets);
        Assert.Equal("labs", BpmStore.ReadLock(project).Packages["com.p.a"].Preset);
        Assert.Contains("\"com.p.a\": \"file:../../Shared/com.p.a\"", File.ReadAllText(Path.Combine(project, "Packages", "manifest.json")));

        Assert.Equal(0, await cli.RunAsync("manifest"));
        Assert.Contains("preset labs", cli.Stdout);

        Assert.Equal(0, await cli.RunAsync("remove-preset", "labs"));
        Assert.Null(BpmStore.ReadManifest(project).Presets);
        Assert.DoesNotContain("com.p.a", File.ReadAllText(Path.Combine(project, "Packages", "manifest.json")));
    }
}
