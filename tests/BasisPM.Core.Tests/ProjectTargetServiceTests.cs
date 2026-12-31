using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Core.Tests.TestSupport;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class ProjectTargetServiceTests
{

    [Fact]
    public async Task Unity_compatibility_target_reads_version_from_the_selected_engine()
    {
        using var t = new TempDir("unity-package-target");
        t.WriteFile("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 2022.3.1f1\n");
        var unity = new UnityProjectEngine();
        var projects = new ProjectService(unity);
        var git = new GitService();
        var install = new BasisInstall
        {
            Engine = unity,
            RepoRoot = t.Path,
            ProjectPath = t.Path,
            Name = "Unity game",
            EditorVersion = "unknown",
            HasProject = true,
        };

        var target = await new ProjectTargetService(git, new BasisUpdateService(git, projects: projects))
            .ResolveAsync(install);

        Assert.Equal(UnityVersion.Parse("2022.3.1f1"), target.Unity);
    }
}
