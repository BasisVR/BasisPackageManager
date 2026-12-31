using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Core.Tests.TestSupport;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class BasisLeftoverServiceTests
{
    private const string Recorder = "Basis/Packages/com.basis.framework/Avatar/BasisAvatarRecorder.cs";
    private const string RecorderText = "public class BasisAvatarRecorder { }\n";
    private const string RecorderMeta = "fileFormatVersion: 2\nguid: 82a6d8c8e65868b4ea0caa5e24c63885\n";
    private const string Comms = "Basis/Packages/dev.hai-vr.basis.comms";
    private const string FolderMeta = "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nfolderAsset: yes\n";

    private static (GitSandbox Box, string Project) StartWithMovedOutFiles()
    {
        var box = new GitSandbox();
        box.CommitUpstream("base",
            (Recorder, RecorderText), (Recorder + ".meta", RecorderMeta),
            ("Basis/Packages/com.basis.framework/Avatar/BasisAvatar.cs", "public class BasisAvatar { }\n"),
            ("Basis/Packages/com.basis.framework/Avatar/Edited.cs", "original\n"),
            ("Basis/Packages/com.basis.framework/Avatar/Ignored.cs", "ignored\n"),
            (Comms + ".meta", FolderMeta),
            (Comms + "/package.json", "{ \"name\": \"dev.hai-vr.basis.comms\" }\n"),
            (Comms + "/Runtime.meta", FolderMeta),
            (Comms + "/Runtime/Comms.cs", "class Comms { }\n"),
            (Comms + "/Runtime/Comms.cs.meta", "guid: aaaa\n"));
        box.CommitUpstream("move recorder and comms into their own packages",
            (Recorder, null), (Recorder + ".meta", null),
            ("Basis/Packages/com.basis.framework/Avatar/Edited.cs", null),
            ("Basis/Packages/com.basis.framework/Avatar/Ignored.cs", null),
            (".gitignore", "Basis/Packages/com.basis.framework/Avatar/Ignored.cs\n"),
            (Comms + ".meta", null), (Comms + "/package.json", null), (Comms + "/Runtime.meta", null),
            (Comms + "/Runtime/Comms.cs", null), (Comms + "/Runtime/Comms.cs.meta", null));
        var project = box.CloneProject();
        GitSandbox.Write(project, Recorder, RecorderText);
        GitSandbox.Write(project, Recorder + ".meta", RecorderMeta);
        GitSandbox.Write(project, "Basis/Packages/com.basis.framework/Avatar/Edited.cs", "my own edit\n");
        GitSandbox.Write(project, "Basis/Packages/com.basis.framework/Avatar/Ignored.cs", "ignored\n");
        GitSandbox.Write(project, "Basis/Packages/com.basis.framework/Avatar/MyNew.cs", "class MyNew { }\n");
        GitSandbox.Write(project, Comms + ".meta", FolderMeta);
        GitSandbox.Write(project, Comms + "/package.json", "{ \"name\": \"dev.hai-vr.basis.comms\" }\n");
        GitSandbox.Write(project, Comms + "/Runtime.meta", FolderMeta.Replace("0123", "4567"));
        GitSandbox.Write(project, Comms + "/Runtime/Comms.cs", "class Comms { }\n");
        GitSandbox.Write(project, Comms + "/Runtime/Comms.cs.meta", "guid: aaaa\n");
        return (box, project);
    }

    [GitFact]
    public async Task Finds_only_untracked_files_identical_to_a_version_basis_once_tracked()
    {
        var (box, project) = StartWithMovedOutFiles();
        using var _ = box;

        var found = await new BasisLeftoverService(box.Git).FindAsync(project);

        Assert.Equal(new[]
        {
            Recorder, Recorder + ".meta",
            Comms + ".meta", Comms + "/Runtime.meta", Comms + "/Runtime/Comms.cs", Comms + "/Runtime/Comms.cs.meta", Comms + "/package.json",
        }.Order(StringComparer.Ordinal), found.Files);
        Assert.Equal(new[] { Comms, Comms + "/Runtime" }, found.Folders);
    }

    [GitFact]
    public async Task Cleaning_moves_leftovers_into_a_backup_and_keeps_everything_else()
    {
        var (box, project) = StartWithMovedOutFiles();
        using var _ = box;

        var cleaned = await new BasisLeftoverService(box.Git).CleanAsync(project);

        Assert.Equal(7, cleaned.Count);
        Assert.Empty(cleaned.Failed);
        Assert.NotNull(cleaned.BackupFolder);
        Assert.StartsWith(BasisLeftoverService.BackupRoot(project), cleaned.BackupFolder);
        Assert.False(File.Exists(Path.Combine(project, Recorder)));
        Assert.False(Directory.Exists(Path.Combine(project, Comms)));
        Assert.False(File.Exists(Path.Combine(project, Comms + ".meta")));
        Assert.Equal(RecorderText, File.ReadAllText(Path.Combine(cleaned.BackupFolder!, Recorder)));
        Assert.Equal("guid: aaaa\n", File.ReadAllText(Path.Combine(cleaned.BackupFolder!, Comms, "Runtime", "Comms.cs.meta")));
        Assert.Contains(Recorder, File.ReadAllText(Path.Combine(cleaned.BackupFolder!, BasisLeftoverService.ListFileName)));
        Assert.Equal("my own edit\n", GitSandbox.Read(project, "Basis/Packages/com.basis.framework/Avatar/Edited.cs"));
        Assert.Equal("ignored\n", GitSandbox.Read(project, "Basis/Packages/com.basis.framework/Avatar/Ignored.cs"));
        Assert.Equal("class MyNew { }\n", GitSandbox.Read(project, "Basis/Packages/com.basis.framework/Avatar/MyNew.cs"));
        Assert.True(File.Exists(Path.Combine(project, "Basis/Packages/com.basis.framework/Avatar/BasisAvatar.cs")));
        Assert.DoesNotContain(".basisdev", GitSandbox.Status(project));

        var again = await new BasisLeftoverService(box.Git).FindAsync(project);
        Assert.True(again.IsEmpty);
    }

    [GitFact]
    public async Task An_asset_and_its_meta_stay_together_when_either_was_edited()
    {
        var (box, project) = StartWithMovedOutFiles();
        using var _ = box;
        GitSandbox.Write(project, Recorder + ".meta", RecorderMeta + "# edited\n");
        GitSandbox.Write(project, Comms + "/Runtime/Mine.cs", "class Mine { }\n");

        var found = await new BasisLeftoverService(box.Git).FindAsync(project);

        Assert.DoesNotContain(Recorder, found.Files);
        Assert.DoesNotContain(Recorder + ".meta", found.Files);
        Assert.Equal(new[] { Comms + "/Runtime/Comms.cs", Comms + "/Runtime/Comms.cs.meta", Comms + "/package.json" }, found.Files);
        Assert.Empty(found.Folders);
    }

    [GitFact]
    public async Task A_basis_update_moves_leftovers_out_of_the_way()
    {
        var (box, project) = StartWithMovedOutFiles();
        using var _ = box;
        box.CommitUpstream("more", ("Basis/Packages/com.basis.framework/Avatar/New.cs", "class New { }\n"));

        var plan = await box.Updates.PlanAsync(project);
        var result = await box.Updates.ApplyAsync(project, plan);

        Assert.Equal(BasisUpdateResultKind.Updated, result.Kind);
        Assert.Equal(7, result.Leftovers.Count);
        Assert.False(File.Exists(Path.Combine(project, Recorder)));
        Assert.Equal("my own edit\n", GitSandbox.Read(project, "Basis/Packages/com.basis.framework/Avatar/Edited.cs"));
    }

    [GitFact]
    public async Task A_project_without_leftovers_reports_nothing()
    {
        using var box = new GitSandbox();
        box.CommitUpstream("base", ("Basis/Packages/com.a/A.cs", "a\n"));
        var project = box.CloneProject();
        GitSandbox.Write(project, "Basis/Packages/com.a/B.cs", "b\n");

        var cleaned = await new BasisLeftoverService(box.Git).CleanAsync(project);

        Assert.Equal(0, cleaned.Count);
        Assert.Null(cleaned.BackupFolder);
        Assert.False(Directory.Exists(BasisLeftoverService.BackupRoot(project)));
    }

}
