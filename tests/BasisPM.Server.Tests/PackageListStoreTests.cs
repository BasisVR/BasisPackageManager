using BasisPM.Server.Services;
using BasisPM.Server.Tests.Infrastructure;
using Xunit;

namespace BasisPM.Server.Tests;

public sealed class PackageListStoreTests
{
    private const string ListsJson = """
    [
      { "id": "starter", "name": "Starter Pack",
        "packages": [ { "id": "com.x", "gitUrl": "https://github.com/x/x.git" } ] },
      { "id": "pro", "name": "Pro Pack", "packages": [] }
    ]
    """;

    [Fact]
    public void LoadRegistry_returns_empty_for_missing_or_null()
    {
        Assert.Empty(PackageListStore.LoadRegistry(null));
        Assert.Empty(PackageListStore.LoadRegistry(@"C:\nope\bundles.json"));
    }

    [Fact]
    public void All_returns_the_registry_package_lists()
    {
        using var t = new TempDir();
        var store = new PackageListStore(t.WriteFile("bundles.json", ListsJson));
        Assert.Equal(2, store.All().Count);
    }

    [Fact]
    public void Get_is_case_insensitive_and_null_when_absent()
    {
        using var t = new TempDir();
        var store = new PackageListStore(t.WriteFile("bundles.json", ListsJson));

        Assert.Equal("Starter Pack", store.Get("STARTER")!.Name);
        Assert.Null(store.Get("missing"));
    }

    [Fact]
    public void Corrupt_file_yields_empty()
    {
        using var t = new TempDir();
        var store = new PackageListStore(t.WriteFile("bundles.json", "{ not json"));
        Assert.Empty(store.All());
    }
}
