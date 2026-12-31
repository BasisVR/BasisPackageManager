using BasisPM.Core.Services;
using BasisPM.Tests;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class ForkRetryReviewTests
{
    [Fact]
    public async Task Review54_retry_with_a_different_source_and_no_revision_is_rejected()
    {
        await using var fixture = new UnitySetupFixture(existing: true);
        var service = new BpmService(new GitService(allowLocalRemotes: true));
        var request = ProjectInitialization.Create(fixture.Project, null, fixture.Source, null,
            [UnitySetupFixture.Package], false, fork: new ProjectFork(fixture.Source, "edits", [UnitySetupFixture.Package]));
        var first = await service.InitAsync(request);
        Assert.True(first.Ok, first.Summary);
        await using var other = new UnitySetupFixture(existing: false);
        var retry = await service.InitAsync(request with { Url = other.Source });
        Assert.False(retry.Ok, "Setup reported success while ignoring the changed Basis URL.");
    }

    [Fact]
    public async Task Fork_retry_rejects_a_different_primary_revision()
    {
        await using var fixture = new UnitySetupFixture(existing: true);
        var service = new BpmService(new GitService(allowLocalRemotes: true));
        var request = ProjectInitialization.Create(fixture.Project, null, fixture.Source, UnitySetupFixture.Revision,
            [UnitySetupFixture.Package], false, fork: new ProjectFork(fixture.Source, "edits", [UnitySetupFixture.Package]));
        var first = await service.InitAsync(request);
        Assert.True(first.Ok, first.Summary);
        var retry = await service.InitAsync(request with { Revision = "nonexistent-revision" });
        Assert.False(retry.Ok, "Setup reported success while ignoring the requested primary revision.");
        await using var other = new UnitySetupFixture(existing: true);
        var changedSource = await service.InitAsync(request with { Url = other.Source });
        Assert.False(changedSource.Ok, "Setup ignored the changed primary source.");
        fixture.Verify(existing: true, content: false, fork: true);
    }
}
