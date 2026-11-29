using Avalonia.Headless.XUnit;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class SortingTests
{
    private static InstallRow Row(string name, int addedDay, int? openedDay = null)
    {
        var root = Path.Combine(Path.GetTempPath(), name);
        return new InstallRow(new BasisInstall { RepoRoot = root, UnityProjectPath = Path.Combine(root, "Basis"), Name = name, HasUnityProject = true })
        {
            Added = new DateTimeOffset(2026, 1, addedDay, 0, 0, 0, TimeSpan.Zero),
            LastOpened = openedDay is { } day ? new DateTimeOffset(2026, 2, day, 0, 0, 0, TimeSpan.Zero) : null,
        };
    }

    [AvaloniaFact]
    public void Projects_sort_by_date_added_name_and_last_opened_in_both_directions()
    {
        var rows = new[] { Row("Bravo", 2, 5), Row("Alpha", 3), Row("Charlie", 1, 9) };
        string Names(string key, bool descending) => string.Join(",", InstallsViewModel.SortRows(rows, key, descending).Select(r => r.Name));

        Assert.Equal("Charlie,Bravo,Alpha", Names("added", false));
        Assert.Equal("Alpha,Bravo,Charlie", Names("added", true));
        Assert.Equal("Alpha,Bravo,Charlie", Names("name", false));
        Assert.Equal("Charlie,Bravo,Alpha", Names("name", true));
        Assert.Equal("Charlie,Bravo,Alpha", Names("opened", true));
        Assert.Equal("Bravo,Charlie,Alpha", Names("opened", false));
    }

    [Fact]
    public void Packages_sort_by_update_date_with_undated_packages_last()
    {
        var packages = new[]
        {
            new CatalogPackageVersion { Name = "a", DisplayName = "A", Updated = "2026-03-01T00:00:00Z", Stars = 1 },
            new CatalogPackageVersion { Name = "b", DisplayName = "B", Updated = null, Stars = 3 },
            new CatalogPackageVersion { Name = "c", DisplayName = "C", Updated = "2026-05-01T00:00:00Z", Stars = 2 },
        };
        string Names(string key, bool descending) => string.Join(",", PackagesViewModel.SortEntries(packages, key, descending).Select(p => p.Name));

        Assert.Equal("c,a,b", Names("updated", true));
        Assert.Equal("a,c,b", Names("updated", false));
        Assert.Equal("b,c,a", Names("stars", true));
        Assert.Equal("a,c,b", Names("stars", false));
        Assert.Equal("c,b,a", Names("name", true));
    }

    [AvaloniaFact]
    public async Task Project_sort_choice_and_dates_are_saved()
    {
        Localizer.Instance.SetLanguage("en");
        var settingsPath = Path.Combine(Path.GetTempPath(), $"basispm-sort-{Guid.NewGuid():N}.json");
        try
        {
            var shell = new MainWindowViewModel();
            var git = new GitService();
            var settings = new UserSettingsService(settingsPath);
            var vm = new InstallsViewModel(settings, new BasisInstallService(new UnityProjectService(), git), git, new BasisUpdateService(git), shell);
            var row = Row("Basis", 4);
            vm.Installs.Add(row);

            vm.SelectedSort = vm.SortOptions.Single(o => o.Key == "opened");
            Assert.True(vm.SortDescending);
            vm.ToggleSortOrderCommand.Execute(null);
            Assert.False(vm.SortDescending);
            Assert.Equal("Ascending", vm.SortOrderLabel);

            await vm.MarkOpenedAsync(row.Install);
            var saved = await settings.LoadAsync();
            Assert.Equal("opened", saved.ProjectSort);
            Assert.False(saved.ProjectSortDescending);
            Assert.Equal(row.Added, saved.InstallAdded[row.RepoRoot]);
            Assert.True(saved.InstallOpened.ContainsKey(row.RepoRoot));
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }
}
