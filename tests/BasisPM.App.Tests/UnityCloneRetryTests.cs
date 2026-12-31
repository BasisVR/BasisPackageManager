using Avalonia.Headless.XUnit;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Services;
using BasisPM.Tests;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class UnityCloneRetryTests
{
    [AvaloniaFact]
    public async Task Clone_retry_rejects_an_unrelated_Unity_project_at_the_destination()
    {
        await using var fixture = new UnitySetupFixture(existing: false);
        var projects = new ProjectService(new UnityProjectEngine());
        var git = new GitService(allowLocalRemotes: true);
        var settings = new UserSettingsService(Path.Combine(fixture.Root, "settings.json"));
        var shell = new MainWindowViewModel();
        var vm = new InstallsViewModel(settings, new BasisInstallService(projects, git), git,
            new BasisUpdateService(git, projects: projects), shell, projects);

        await vm.CloneNewProjectAsync(fixture.Project, [], fixture.Source, "missing-branch");
        Assert.True(shell.CanRetryStatus, shell.StatusMessage);

        Directory.CreateDirectory(fixture.Project);
        LocalGit.Git(fixture.Project, "init", "-q", "-b", "developer");
        var head = LocalGit.Commit(fixture.Project, "Existing Unity project",
            ("Assets/mine.txt", "preserve"),
            ("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.0f1\n"),
            ("Packages/manifest.json", """{"dependencies":{}}"""),
            ("Packages/com.basis.framework/package.json", """{"name":"com.basis.framework"}"""));
        Assert.True(projects.IsProject(fixture.Project));

        shell.RetryStatusCommand.Execute(null);

        Assert.Equal(L.Tr("installs.status.cloneFolderNotEmpty"), shell.StatusMessage);
        Assert.Empty(vm.Installs);
        Assert.Empty(settings.Load().Installs);
        Assert.Equal(head, LocalGit.Git(fixture.Project, "rev-parse", "HEAD"));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(fixture.Project, "Assets", "mine.txt")));
    }
}
