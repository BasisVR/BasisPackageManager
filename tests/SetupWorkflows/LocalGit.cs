using System.Diagnostics;
using BasisPM.Core.Services;

namespace BasisPM.Tests;

internal static class LocalGit
{
    internal static void CreateFrameworkBranches(string source)
    {
        Git(source, "init", "-q", "-b", "developer");
        Commit(source, "Unity",
            ("Basis/Assets/scene.txt", "scene"),
            ("Basis/ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.0f1\n"),
            ("Basis/Packages/com.basis.framework/package.json", """{"name":"com.basis.framework","version":"1.0.0"}"""));
        Git(source, "switch", "-qc", "game");
        Git(source, "rm", "-r", "Basis/ProjectSettings");
        Commit(source, "Godot", ("project.godot", "config_version=5\n"));
        Git(source, "switch", "-q", "developer");
    }

    internal static string Commit(string repo, string message, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(repo, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", message);
        return Git(repo, "rev-parse", "HEAD");
    }

    internal static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(new GitService().FindGit() ?? throw new InvalidOperationException("git not found"))
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-c", "protocol.file.allow=always", "-c", "user.name=Tester", "-c", "user.email=tester@example.com", "-c", "core.autocrlf=false" })
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({p.ExitCode}): {stderr.Result}{stdout.Result}");
        return stdout.Result.TrimEnd();
    }
}
