using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class PackageSourcesTests
{
    private sealed class CatalogHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private static CatalogPackageVersion Entry(string id, string source, params string[] sources) => new()
    {
        Name = id,
        DisplayName = id,
        Version = "1.0.0",
        Url = $"https://github.com/someone/{id}.git",
        Source = source,
        Sources = sources.Length == 0 ? null : sources.ToList(),
    };

    [AvaloniaFact]
    public async Task A_package_counts_and_matches_under_every_source_it_lists()
    {
        Localizer.Instance.SetLanguage("en");
        var catalog = new Catalog { Name = "test" };
        foreach (var entry in new[]
        {
            Entry("com.labs.tool", "basis-labs", "official", "basis-labs"),
            Entry("com.community.labs", "community", "community", "basis-labs"),
            Entry("com.community.only", "community"),
        })
        {
            catalog.Packages[entry.Name] = new CatalogPackage { Versions = { [entry.Version] = entry } };
        }
        var root = Path.Combine(Path.GetTempPath(), "basispm-tests", $"sources-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "Packages"));
        try
        {
            var git = new GitService();
            var projects = new UnityProjectService();
            var api = new GitHubApiService();
            var registry = new MountRegistry(root + "-data");
            var vm = new PackagesViewModel(new UserSettingsService(), new CatalogService(new HttpClient(new CatalogHandler(JsonSerializer.Serialize(catalog)))), projects, registry,
                new MountService(git, projects, registry), new ContributeService(git, api), new CacheDriftService(git), new GitHubAuthService(), api, git, new BasisUpdateService(git), new MainWindowViewModel());
            vm.SetActiveInstall(new BasisInstall { RepoRoot = root, UnityProjectPath = root, Name = "Game", HasUnityProject = true });
            await vm.LoadCatalogAsync("https://registry.test/catalog.json");

            Assert.Equal(3, vm.SourceFacets.Single(f => f.Key == "all").Count);
            Assert.Equal(1, vm.SourceFacets.Single(f => f.Key == "official").Count);
            Assert.Equal(2, vm.SourceFacets.Single(f => f.Key == "community").Count);
            var labs = vm.SourceFacets.Single(f => f.Key == "basis-labs");
            Assert.Equal(2, labs.Count);
            Assert.Equal("Basis Labs", labs.Label);

            vm.SelectedSourceFacet = labs;
            Assert.Equal(new[] { "com.community.labs", "com.labs.tool" }, vm.Available.Select(r => r.Name).OrderBy(n => n, StringComparer.Ordinal));
            vm.SelectedSourceFacet = vm.SourceFacets.Single(f => f.Key == "official");
            var row = Assert.Single(vm.Available);
            Assert.Equal(new[] { "Official", "Basis Labs" }, row.SourceLabels);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            try { Directory.Delete(root + "-data", recursive: true); }
            catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void A_row_without_a_source_list_shows_its_primary_source()
    {
        Localizer.Instance.SetLanguage("en");
        Assert.Equal(new[] { "Community" }, new PackageRow(Entry("com.a", "community"), null).SourceLabels);
        Assert.Equal(new[] { "Community", "Basis Labs" }, new PackageRow(Entry("com.b", "community", "community", " basis-labs ", "Community"), null).SourceLabels);
        var none = new PackageRow(Entry("com.c", ""), null);
        Assert.Empty(none.SourceLabels);
        Assert.False(none.HasSources);
    }

    [AvaloniaFact]
    public void A_pending_row_shows_a_disabled_pending_button_until_it_is_cleared()
    {
        Localizer.Instance.SetLanguage("en");
        var row = new PackageRow(Entry("com.a", "community"), null);
        Assert.Equal("Install", row.InstallButtonLabel);
        Assert.True(row.CanClickInstall);

        row.PendingInstall = true;
        Assert.Equal("Pending", row.InstallButtonLabel);
        Assert.False(row.CanClickInstall);

        row.PendingInstall = false;
        Assert.Equal("Install", row.InstallButtonLabel);
        Assert.True(row.CanClickInstall);
    }

    private sealed class RegistryHandler : HttpMessageHandler
    {
        public Dictionary<string, Catalog> Catalogs { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Catalogs.TryGetValue(request.RequestUri!.AbsoluteUri, out var catalog)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(catalog), Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static Catalog CatalogOf(string id, params string[] versions)
    {
        var package = new CatalogPackage();
        foreach (var version in versions)
        {
            var entry = Entry(id, "official");
            entry.Version = version;
            package.Versions[version] = entry;
        }
        return new Catalog { Name = "test", Packages = { [id] = package } };
    }

    [AvaloniaFact]
    public async Task Resolving_a_project_sees_releases_published_after_the_app_started()
    {
        const string official = "https://registry.test/catalog.json", extra = "https://extra.test/catalog.json";
        var root = Path.Combine(Path.GetTempPath(), "basispm-tests", $"fresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var handler = new RegistryHandler { Catalogs = { [official] = CatalogOf("com.labs.tool", "0.0.1"), [extra] = CatalogOf("com.extra.tool", "1.0.0") } };
            var git = new GitService();
            var projects = new UnityProjectService();
            var api = new GitHubApiService();
            var registry = new MountRegistry(root + "-data");
            var vm = new PackagesViewModel(new UserSettingsService(), new CatalogService(new HttpClient(handler)), projects, registry,
                new MountService(git, projects, registry), new ContributeService(git, api), new CacheDriftService(git), new GitHubAuthService(), api, git, new BasisUpdateService(git), new MainWindowViewModel());
            await vm.LoadCatalogAsync(official, new[] { extra });

            handler.Catalogs[official] = CatalogOf("com.labs.tool", "0.0.1", "0.0.2");
            var fresh = await vm.CatalogForSetupAsync();
            Assert.Contains("0.0.2", fresh!.Packages["com.labs.tool"].Versions.Keys);
            Assert.Contains("com.extra.tool", fresh.Packages.Keys);

            handler.Catalogs.Clear();
            var offline = await vm.CatalogForSetupAsync();
            Assert.Contains("0.0.1", offline!.Packages["com.labs.tool"].Versions.Keys);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(root + "-data")) Directory.Delete(root + "-data", true);
        }
    }
}
