using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class NewProjectBranchTests
{
    [Fact]
    public void Branch_dropdown_starts_on_the_default_branch_before_the_list_loads()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        Assert.Equal(new[] { BasisInstallService.DefaultBranch }, model.AtOptions);
        Assert.Equal(BasisInstallService.DefaultBranch, model.At);
    }

    [Fact]
    public void Loaded_branches_put_the_default_first_and_keep_it_selected()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        model.ApplyBranches(new[] { "zeta", BasisInstallService.DefaultBranch, "alpha", "bad ref..", "alpha" });
        Assert.Equal(new[] { BasisInstallService.DefaultBranch, "alpha", "zeta" }, model.AtOptions);
        Assert.Equal(BasisInstallService.DefaultBranch, model.At);
    }

    [Fact]
    public void A_picked_branch_survives_a_reload_and_a_missing_default_falls_back_to_the_first()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        model.ApplyBranches(new[] { BasisInstallService.DefaultBranch, "alpha" });
        model.At = "alpha";
        model.ApplyBranches(new[] { "alpha", BasisInstallService.DefaultBranch, "beta" });
        Assert.Equal("alpha", model.At);

        model.ApplyBranches(new[] { "main", "beta" });
        Assert.Equal("beta", model.At);
    }

    [Fact]
    public void Selection_cleared_by_the_dropdown_does_not_blank_the_branch()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        model.At = null!;
        Assert.Equal(BasisInstallService.DefaultBranch, model.At);
    }

    [Fact]
    public async Task Contributor_url_reloads_the_branch_list_from_that_repo()
    {
        Localizer.Instance.SetLanguage("en");
        var asked = new List<string>();
        var model = new CloneBasisViewModel("C:/Projects/New", null, (url, _) =>
        {
            asked.Add(url);
            return Task.FromResult<IReadOnlyList<string>>(url == BasisInstallService.BasisRepoUrl ? new[] { BasisInstallService.DefaultBranch } : new[] { "my-work" });
        });
        Assert.Equal(new[] { BasisInstallService.BasisRepoUrl }, asked);

        model.Kind = BpmSetupKind.Contributor;
        model.Url = "https://github.com/someone/Basis.git";
        for (var i = 0; i < 100 && model.At != "my-work"; i++)
        {
            await Task.Delay(25);
        }
        Assert.Equal("https://github.com/someone/Basis.git", asked[^1]);
        Assert.Equal(new[] { "my-work" }, model.AtOptions);
        Assert.Equal("my-work", model.At);
    }
}
