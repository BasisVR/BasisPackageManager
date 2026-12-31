using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.Tests;

// Both front ends run the same inputs and verify the same on-disk contract.
internal sealed class UnitySetupFixture : IAsyncDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("bpm-unity-setup").FullName;
    public string Source => Path.Combine(Root, "source");
    public string Project => Path.Combine(Root, "Game");
    public const string Package = "com.basis.framework";
    public const string MissingPackage = "com.missing.package";
    public const string Revision = "developer";
    private readonly string _commit;

    public UnitySetupFixture(bool existing)
    {
        Directory.CreateDirectory(Source);
        LocalGit.Git(Source, "init", "-q", "-b", Revision);
        _commit = LocalGit.Commit(Source, "Unity",
            ("Basis/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.0f1\n"),
            ("Basis/Assets/template.txt", "template"),
            ("Basis/Packages/manifest.json", """{"dependencies":{}}"""),
            ("Basis/Packages/com.basis.framework/package.json", """{"name":"com.basis.framework","version":"1.0.0"}"""),
            ("Basis/Packages/com.extra/package.json", """{"name":"com.extra","version":"1.0.0"}"""));
        if (!existing) return;
        Directory.CreateDirectory(Path.Combine(Project, "Assets"));
        Directory.CreateDirectory(Path.Combine(Project, "ProjectSettings"));
        File.WriteAllText(Path.Combine(Project, "Assets", "mine.txt"), "mine");
        File.WriteAllText(Path.Combine(Project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.1.0f1\n");
    }

    public void Verify(bool existing, bool content, bool fork = false)
    {
        var manifest = BpmStore.ReadManifest(Project);
        var pin = manifest.Checkouts![BpmService.DefaultCheckoutName];
        Assert.Equal(Source, pin.Url);
        Assert.Equal(_commit, pin.Commit);
        Assert.Equal(Revision, pin.Branch);
        Assert.Equal(content ? BpmService.DefaultCheckoutName : null, manifest.Settings?.Template);
        Assert.Equal(fork ? "checkout:Fork" : "checkout:Basis", manifest.Packages[Package].Version);
        if (fork)
        {
            var tree = manifest.Checkouts["Fork"];
            Assert.Equal("working-tree", tree.Held);
            Assert.Equal("edits", tree.Branch);
            Assert.Equal(Source, tree.Url);
        }
        Assert.Equal(content, manifest.Packages.ContainsKey("com.extra"));
        Assert.Equal(!existing, File.Exists(Path.Combine(Project, "Assets", "template.txt")));
        if (!existing) return;
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Project, "Assets", "mine.txt")));
        Assert.Equal("m_EditorVersion: 6000.1.0f1\n", File.ReadAllText(Path.Combine(Project, "ProjectSettings", "ProjectVersion.txt")));
    }

    public async ValueTask DisposeAsync() => await BasisInstallService.DeleteFolderAsync(Root);
}
