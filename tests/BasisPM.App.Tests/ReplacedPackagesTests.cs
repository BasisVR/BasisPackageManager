using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless.XUnit;
using BasisPM.App.ViewModels;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class ReplacedPackagesTests
{
    private static void Git(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false" }.Concat(args))
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Installing_a_package_removes_the_one_it_replaces_unless_that_has_edits(bool edited)
    {
        if (!new GitService().IsAvailable)
        {
            return;
        }
        var root = Path.Combine(Path.GetTempPath(), "basispm-tests", $"replaced-{Guid.NewGuid():N}");
        var unity = Path.Combine(root, "Proj");
        try
        {
            Directory.CreateDirectory(Path.Combine(unity, "Packages"));
            Directory.CreateDirectory(Path.Combine(unity, "Assets"));
            Directory.CreateDirectory(Path.Combine(unity, "ProjectSettings"));
            File.WriteAllText(Path.Combine(unity, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.7.0f1\n");
            File.WriteAllText(Path.Combine(unity, "Packages", "manifest.json"), """{ "dependencies": { "com.new": "file:../.basisdev/com.new", "com.old": "file:../.basisdev/com.old" } }""");
            foreach (var (id, extra) in new[] { ("com.new", ", \"legacyPackages\": [ \"com.old\" ]"), ("com.old", "") })
            {
                var source = Path.Combine(root, "src", id);
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "package.json"), $$"""{ "name": "{{id}}", "version": "1.0.0"{{extra}} }""");
                Git(source, "init", "-q", "-b", "main");
                Git(source, "add", "-A");
                Git(source, "commit", "-q", "-m", "package");
                Git(root, "clone", "-q", source, Path.Combine(unity, ".basisdev", id));
            }
            var old = Path.Combine(unity, ".basisdev", "com.old");
            if (edited)
            {
                File.WriteAllText(Path.Combine(old, "mine.txt"), "work");
            }
            var git = new GitService();
            var projects = new UnityProjectService();
            var api = new GitHubApiService();
            var registry = new MountRegistry(Path.Combine(root, "data"));
            var vm = new PackagesViewModel(new UserSettingsService(), new CatalogService(), projects, registry, new MountService(git, projects, registry), new ContributeService(git, api),
                new CacheDriftService(git), new GitHubAuthService(), api, git, new BasisUpdateService(git), new MainWindowViewModel());
            var install = new BasisInstall { RepoRoot = root, UnityProjectPath = unity, Name = "Proj", HasUnityProject = true };

            await (Task)typeof(PackagesViewModel).GetMethod("RemoveReplacedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, new object[] { install, new[] { "com.new" } })!;

            var manifest = File.ReadAllText(Path.Combine(unity, "Packages", "manifest.json"));
            Assert.Contains("com.new", manifest);
            Assert.Equal(edited, manifest.Contains("com.old"));
            Assert.Equal(edited, Directory.Exists(old));
            Assert.True(Directory.Exists(Path.Combine(unity, ".basisdev", "com.new")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                await BasisInstallService.DeleteFolderAsync(root);
            }
        }
    }
}
