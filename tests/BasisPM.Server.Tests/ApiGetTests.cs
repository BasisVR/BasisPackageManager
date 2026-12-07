using System.Net;
using System.Net.Http.Json;
using BasisPM.Core.Models;
using BasisPM.Server.Models;
using BasisPM.Server.Tests.Infrastructure;
using Xunit;

namespace BasisPM.Server.Tests;

public sealed class ApiGetTests : IClassFixture<DisabledSubmissionsFactory>
{
    private const string RegistryPackageId = "com.basis.pooltable";
    private const string RegistryPackageListId = "basis-recommended";
    private readonly HttpClient _client;

    public ApiGetTests(DisabledSubmissionsFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Packages_feed_lists_the_registry_package()
    {
        var packages = await _client.GetFromJsonAsync<List<RegistryPackage>>("/packages.json");
        Assert.NotNull(packages);
        Assert.Contains(packages!, p => p.Id == RegistryPackageId);
    }

    [Fact]
    public async Task Api_packages_returns_the_registry()
    {
        var packages = await _client.GetFromJsonAsync<List<RegistryPackage>>("/api/packages");
        Assert.Contains(packages!, p => p.Id == RegistryPackageId);
    }

    [Fact]
    public async Task Api_package_by_id_found_and_not_found()
    {
        var found = await _client.GetAsync($"/api/packages/{RegistryPackageId}");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        var pkg = await found.Content.ReadFromJsonAsync<RegistryPackage>();
        Assert.Equal(RegistryPackageId, pkg!.Id);

        var missing = await _client.GetAsync("/api/packages/com.nope.nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Api_packages_search_filters_results()
    {
        var hit = await _client.GetFromJsonAsync<List<RegistryPackage>>("/api/packages?search=pool");
        Assert.Contains(hit!, p => p.Id == RegistryPackageId);

        var miss = await _client.GetFromJsonAsync<List<RegistryPackage>>("/api/packages?search=zzz-no-match-zzz");
        Assert.Empty(miss!);
    }

    [Fact]
    public async Task Api_packages_category_filter()
    {
        var worlds = await _client.GetFromJsonAsync<List<RegistryPackage>>("/api/packages?category=Worlds");
        Assert.Contains(worlds!, p => p.Id == RegistryPackageId);

        var none = await _client.GetFromJsonAsync<List<RegistryPackage>>("/api/packages?category=NoSuchCategory");
        Assert.Empty(none!);
    }

    [Fact]
    public async Task Api_categories_includes_the_registry_category()
    {
        var categories = await _client.GetFromJsonAsync<List<string>>("/api/categories");
        Assert.Contains("Worlds", categories!);
    }

    [Fact]
    public async Task Catalog_feeds_are_app_compatible()
    {
        foreach (var url in new[] { "/catalog.json", "/api/catalog" })
        {
            var catalog = await _client.GetFromJsonAsync<Catalog>(url);
            Assert.NotNull(catalog);
            Assert.Contains(RegistryPackageId, catalog!.Packages.Keys);
        }
    }

    [Fact]
    public async Task PackageList_feeds_list_the_registry_package_list()
    {
        foreach (var url in new[] { "/packagelists.json", "/api/packagelists", "/bundles.json", "/api/bundles" })
        {
            var packageLists = await _client.GetFromJsonAsync<List<PackageList>>(url);
            Assert.Contains(packageLists!, pl => pl.Id == RegistryPackageListId);
        }
    }

    [Fact]
    public async Task Api_package_list_by_id_found_and_not_found()
    {
        var found = await _client.GetAsync($"/api/packagelists/{RegistryPackageListId}");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);

        var legacy = await _client.GetAsync($"/api/bundles/{RegistryPackageListId}");
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);

        var missing = await _client.GetAsync("/api/packagelists/no-such-id");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task The_server_has_no_browse_page()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/some/unknown/spa/route")).StatusCode);
    }

    [Fact]
    public async Task Advisories_come_from_the_registry_folder()
    {
        var res = await _client.GetAsync("/advisories.json");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("[]", await res.Content.ReadAsStringAsync());
    }
}
