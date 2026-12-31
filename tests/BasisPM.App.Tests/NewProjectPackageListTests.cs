using Avalonia.Controls;
using BasisPM.App.Views;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using Avalonia.Headless.XUnit;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class NewProjectPackageListTests
{


    private static PackageList List(string id, string name, bool preset, int count) => new()
    {
        Id = id,
        Name = name,
        Preset = preset,
        Packages = Enumerable.Range(0, count).Select(i => new PackageListEntry { Id = $"com.example.{id}.{i}" }).ToList(),
    };

    [Fact]
    public void Package_lists_are_offered_presets_first_and_only_for_projects_that_use_bpm()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null);
        model.ApplyPackageLists(new[] { List("zoo", "A community list", false, 2), List("empty", "Empty", false, 0), List("basis-labs", "Basis Labs", true, 42) });

        Assert.Equal(new[] { "basis-labs", "zoo" }, model.PackageListOptions.Select(o => o.List.Id));
        model.Kind = BpmSetupKind.Content;
        Assert.True(model.ShowPackageLists);
        model.Kind = BpmSetupKind.Contributor;
        Assert.False(model.ShowPackageLists);
    }

    [Fact]
    public void Chosen_package_lists_go_into_the_choice_and_the_plan()
    {
        Localizer.Instance.SetLanguage("en");
        var model = new CloneBasisViewModel("C:/Projects/New", null) { Kind = BpmSetupKind.Content };
        model.ApplyPackageLists(new[] { List("basis-labs", "Basis Labs", true, 42), List("zoo", "Zoo", false, 2) });
        Assert.Empty(model.Choice.PackageLists!);

        model.PackageListOptions[0].IsChosen = true;

        Assert.Equal(new[] { "basis-labs" }, model.Choice.PackageLists);
        Assert.Contains(model.Plan, line => line.Contains("Basis Labs") || line == "dialog.newProject.plan.packageList");
        model.Kind = BpmSetupKind.Contributor;
        Assert.Empty(model.Choice.PackageLists!);
    }
}
