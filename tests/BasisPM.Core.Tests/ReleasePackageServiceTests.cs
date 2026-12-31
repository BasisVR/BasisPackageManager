using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Core.Tests.TestSupport;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class ReleasePackageServiceTests
{
    private const string Id = "dev.example.basis.viewer";

    [Theory]
    [InlineData("https://github.com/hai-vr/lightbox-viewer/releases/tag/basis-2.5.0-beta.6", "basis-2.5.0-beta.6")]
    [InlineData("https://github.com/owner/repo/releases/download/v1.0.0/com.x-1.0.0.zip", "v1.0.0")]
    [InlineData("https://github.com/owner/repo/releases/tag/release/2.0", "release/2.0")]
    public void Release_links_parse_to_their_tag(string url, string tag)
    {
        var loc = GitHubService.Parse(url);
        Assert.True(loc.Release);
        Assert.Equal(tag, loc.Branch);
        Assert.Null(loc.Path);

        var upm = UpmGitUrl.Parse(url)!;
        Assert.True(upm.FromReleasePage);
        Assert.Equal(tag, upm.Ref);
        Assert.Equal($"https://github.com/{loc.Owner}/{loc.Repo}.git", upm.CloneUrl);
    }

    [Theory]
    [InlineData("https://github.com/owner/repo")]
    [InlineData("https://github.com/owner/repo/releases")]
    [InlineData("https://github.com/owner/repo/tree/main")]
    public void Other_links_are_not_releases(string url)
    {
        Assert.False(GitHubService.Parse(url).Release);
        Assert.False(UpmGitUrl.Parse(url)!.FromReleasePage);
    }

    [Fact]
    public void Picks_the_zip_named_for_the_package()
    {
        var release = Release("v1", ("other.package-1.0.0.zip", "https://github.com/o/r/releases/download/v1/a.zip"), ($"{Id}-2.5.0-beta.6.zip", "https://github.com/o/r/releases/download/v1/b.zip"));
        Assert.Equal($"{Id}-2.5.0-beta.6.zip", ReleasePackageService.ZipFor(release, Id)!.Name);
        Assert.Null(ReleasePackageService.ZipFor(release, null));
        Assert.Null(ReleasePackageService.ZipFor(release, "dev.example"));
    }

    [Fact]
    public void Ignores_zips_hosted_off_github()
    {
        var release = Release("v1", ($"{Id}-1.0.0.zip", "https://evil.example.com/x.zip"));
        Assert.Null(ReleasePackageService.ZipFor(release, Id));
    }

    [Fact]
    public void Unpack_refuses_entries_outside_the_folder()
    {
        using var t = new TempDir("release-unpack");
        var zip = t.Combine("bad.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            Write(archive, "package.json", "{}");
            Write(archive, "../escaped.txt", "x");
        }
        Assert.Throws<InvalidOperationException>(() => ReleasePackageService.Unpack(zip, t.Combine("out")));
        Assert.False(File.Exists(t.Combine("escaped.txt")));
    }

    [Fact]
    public void Unpack_lifts_a_single_wrapping_folder()
    {
        using var t = new TempDir("release-unpack");
        var zip = t.Combine("wrapped.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            Write(archive, "viewer/package.json", "{}");
            Write(archive, "viewer/Runtime/A.cs", "class A {}");
        }
        ReleasePackageService.Unpack(zip, t.Combine("out"));
        Assert.True(File.Exists(t.Combine("out", "package.json")));
        Assert.True(File.Exists(t.Combine("out", "Runtime", "A.cs")));
    }

    [Fact]
    public async Task Installs_the_release_zip_into_packages_and_replaces_only_its_own_installs()
    {
        using var t = new TempDir("release-install");
        var project = t.Combine("Proj");
        Directory.CreateDirectory(Path.Combine(project, "Packages"));
        Directory.CreateDirectory(Path.Combine(project, "Assets"));
        Directory.CreateDirectory(Path.Combine(project, "ProjectSettings"));
        File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1");
        File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), $$"""{ "dependencies": { "{{Id}}": "https://github.com/o/r.git" } }""");
        var install = new BasisInstall { RepoRoot = project, ProjectPath = project, Name = "Proj", HasProject = true };

        var zipBytes = PackageZip("1.0.0");
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var service = Service(zipBytes, digest);

        var release = await service.FindAsync("o", "r", "basis-1.0.0", null);
        Assert.NotNull(release);
        Assert.Equal(Id, release!.PackageId);

        var staged = await service.StageAsync(project, release);
        var folder = await service.CommitAsync(install, staged);

        Assert.True(File.Exists(Path.Combine(folder, "package.json")));
        Assert.Equal("basis-1.0.0", ReleasePackageService.ReadMarker(project, Id)!.Tag);
        Assert.DoesNotContain(Id, File.ReadAllText(Path.Combine(project, "Packages", "manifest.json")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(project, "Packages"), ".*"));

        // A second release install replaces the first.
        var again = await service.StageAsync(project, release);
        await service.CommitAsync(install, again);
        Assert.Null(ReleasePackageService.Blocker(project, Id));

        // A folder the project keeps itself is never replaced.
        File.Delete(Path.Combine(folder, ReleasePackageService.MarkerName));
        Assert.NotNull(ReleasePackageService.Blocker(project, Id));
        var third = await service.StageAsync(project, release);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitAsync(install, third));
    }

    [Fact]
    public async Task Refuses_a_zip_that_does_not_match_its_digest()
    {
        using var t = new TempDir("release-digest");
        var project = t.Combine("Proj");
        Directory.CreateDirectory(Path.Combine(project, "Packages"));
        var service = Service(PackageZip("1.0.0"), "sha256:" + new string('0', 64));
        var release = await service.FindAsync("o", "r", "basis-1.0.0", Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StageAsync(project, release!));
        Assert.False(Directory.Exists(Path.Combine(project, "Packages", Id)));
    }

    [Fact]
    public async Task Release_install_uses_the_selected_engine_layout_and_manifest()
    {
        using var t = new TempDir("release-selected-engine");
        var project = t.Combine("Proj");
        Directory.CreateDirectory(project);
        var engine = new TestProjectEngine();
        engine.Current.Dependencies[Id] = "https://github.com/o/r.git";
        var install = new BasisInstall
        {
            Engine = engine,
            RepoRoot = project,
            ProjectPath = project,
            Name = "Proj",
            HasProject = true,
        };
        var service = Service(PackageZip("1.0.0"), digest: "");
        var release = new ReleasePackage("o", "r", "basis-1.0.0", Id, $"{Id}-1.0.0.zip", "https://github.com/o/r/releases/download/basis-1.0.0/package.zip", 1, null, null);

        var staged = await service.StageAsync(install, release);
        Assert.StartsWith(Path.Combine(project, "Source", "Modules"), staged.Folder);
        var folder = await service.CommitAsync(install, staged);

        Assert.True(File.Exists(Path.Combine(folder, "package.json")));
        Assert.True(File.Exists(Path.Combine(folder, ReleasePackageService.MarkerName)));
        Assert.False(Directory.Exists(Path.Combine(project, "Packages")));
        Assert.DoesNotContain(Id, engine.Current.Dependencies.Keys);
        Assert.Equal("basis-1.0.0", ReleasePackageService.ReadMarker(install.Layout, Id)!.Tag);
    }

    [Fact]
    public async Task Latest_without_an_id_only_looks_at_the_newest_release()
    {
        var api = new GitHubApiService(StubHttpMessageHandler.Route(new[]
        {
            ("/releases", HttpStatusCode.OK, """
                [
                  { "tag_name": "v2", "draft": false, "prerelease": false, "assets": [] },
                  { "tag_name": "v1", "draft": false, "prerelease": false, "assets": [ { "name": "com.x-1.0.0.zip", "browser_download_url": "https://github.com/o/r/releases/download/v1/com.x-1.0.0.zip" } ] }
                ]
                """),
        }, new Uri("https://api.github.com/")));
        var service = new ReleasePackageService(api, new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        Assert.Null(await service.FindAsync("o", "r", null, null));
        Assert.Equal("v1", (await service.FindAsync("o", "r", null, "com.x"))!.Tag);
    }

    private static ReleasePackageService Service(byte[] zipBytes, string digest)
    {
        var releaseJson = $$"""
            {
              "tag_name": "basis-1.0.0", "draft": false, "prerelease": false,
              "assets": [
                { "name": "package.json", "browser_download_url": "https://github.com/o/r/releases/download/basis-1.0.0/package.json" },
                { "name": "{{Id}}-1.0.0.zip", "size": {{zipBytes.Length}}, "digest": "{{digest}}", "browser_download_url": "https://github.com/o/r/releases/download/basis-1.0.0/{{Id}}-1.0.0.zip" }
              ]
            }
            """;
        var api = new GitHubApiService(StubHttpMessageHandler.Route(new[] { ("/releases/tags/basis-1.0.0", HttpStatusCode.OK, releaseJson) }, new Uri("https://api.github.com/")));
        var downloads = new HttpClient(new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/package.json")) return StubHttpMessageHandler.Json(HttpStatusCode.OK, $$"""{ "name": "{{Id}}", "version": "1.0.0" }""");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
        }));
        return new ReleasePackageService(api, downloads);
    }

    private static byte[] PackageZip(string version)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "package.json", $$"""{ "name": "{{Id}}", "displayName": "Viewer", "version": "{{version}}" }""");
            Write(archive, "package.json.meta", "guid: 0");
            Write(archive, "Editor/Viewer.cs", "class Viewer {}");
        }
        return memory.ToArray();
    }

    private static void Write(ZipArchive archive, string name, string text)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    private static GitHubRelease Release(string tag, params (string Name, string Url)[] assets) => new()
    {
        TagName = tag,
        Assets = assets.Select(a => new GitHubReleaseAsset { Name = a.Name, DownloadUrl = a.Url }).ToList(),
    };
}
