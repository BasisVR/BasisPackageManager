using Xunit;

namespace BasisPM.Cli.Tests;

public sealed class AddSourceTests
{
    [Fact]
    public async Task Add_source_requires_package_ids()
    {
        using var cli = new CliHarness();

        var result = await cli.RunAsync("add-source", "Packages", "--url", "https://example.com/basis.git");

        Assert.Equal(2, result);
        Assert.Contains("Name the packages with --packages", cli.All);
    }
}
