using BasisPM.Tests;
using BasisPM.Core.Services;
using static BasisPM.Tests.LocalGit;
using Xunit;

namespace BasisPM.Cli.Tests;

public sealed class MultiEngineBpmTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, false, true)]
    public async Task Unity_setup_matches_the_desktop_workflows(bool existing, bool content, bool fork = false)
    {
        using var cli = new CliHarness(git: new GitService(allowLocalRemotes: true));
        await using var fixture = new UnitySetupFixture(existing);
        var args = new List<string> { "init-project", fixture.Project, "--basis", fixture.Source, "--at", UnitySetupFixture.Revision };
        if (content) args.Add("--content");
        else
        {
            args.AddRange(["--game", "--packages", UnitySetupFixture.Package]);
            if (!existing) args.Add("--copy-template");
        }
        if (fork) args.AddRange(["--fork", fixture.Source, "--branch", "edits", "--edit", UnitySetupFixture.Package]);
        Assert.True(await cli.RunAsync(args.ToArray()) == 0, cli.All);
        fixture.Verify(existing, content, fork);
    }

    [Theory]
    [InlineData("missing-package")]
    [InlineData("invalid-branch")]
    public async Task Failed_fork_setup_can_be_retried_without_manual_project_repair(string failure)
    {
        using var cli = new CliHarness(git: new GitService(allowLocalRemotes: true));
        await using var fixture = new UnitySetupFixture(existing: true);
        string[] Args(string branch, string package) => ["init-project", fixture.Project, "--basis", fixture.Source,
            "--at", UnitySetupFixture.Revision, "--game", "--packages", UnitySetupFixture.Package,
            "--fork", fixture.Source, "--branch", branch, "--edit", package];
        var bad = failure == "missing-package"
            ? Args("edits", UnitySetupFixture.MissingPackage)
            : Args("invalid branch", UnitySetupFixture.Package);
        Assert.NotEqual(0, await cli.RunAsync(bad));
        Assert.True(File.Exists(Path.Combine(fixture.Project, "Assets", "mine.txt")));
        if (failure == "missing-package")
            Assert.False(BpmStore.ReadManifest(fixture.Project).Checkouts!.ContainsKey("Fork"));
        else
            Assert.False(BpmStore.Exists(fixture.Project));
        Assert.Equal(0, await cli.RunAsync(Args("edits", UnitySetupFixture.Package)));
        fixture.Verify(existing: true, content: false, fork: true);
    }





}
