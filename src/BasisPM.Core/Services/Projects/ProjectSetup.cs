using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public enum ProjectTemplateMode { None, Copy, Follow, EngineDefault }

public sealed record ProjectFork(string? Url, string? Branch, IReadOnlyCollection<string> Edits)
{
    public const string CheckoutName = "Fork";
}

/// <summary>Leave Engine unset to identify the destination or inspect the requested source.</summary>
public sealed record ProjectInitialization(string ProjectPath, ProjectEngine? Engine = null,
    string? Url = null, string? Revision = null, IReadOnlyCollection<string>? Packages = null,
    ProjectTemplateMode Template = ProjectTemplateMode.None)
{
    public static ProjectInitialization Create(string path, ProjectEngine? engine, string? url, string? revision,
        IReadOnlyCollection<string>? packages, bool content, bool copyTemplate = false, bool engineDefault = false,
        ProjectFork? fork = null) =>
        new(path, engine, string.IsNullOrWhiteSpace(url) ? null : url.Trim(),
            string.IsNullOrWhiteSpace(revision) ? null : revision.Trim(), packages is { Count: > 0 } ? packages : null,
            engineDefault ? ProjectTemplateMode.EngineDefault : content ? ProjectTemplateMode.Follow :
            copyTemplate ? ProjectTemplateMode.Copy : ProjectTemplateMode.None) { Content = content, Fork = fork };

    public ProjectTemplateMode TemplateFor(ProjectEngine engine) =>
        Template != ProjectTemplateMode.EngineDefault ? Template :
        !Content ? engine.DefaultGameTemplate :
        engine.Templates is null ? ProjectTemplateMode.None :
        ProjectTemplateMode.Follow;

    public bool Content { get; init; }
    public ProjectFork? Fork { get; init; }
}

/// <summary>Verified source material available before and after the initial restore.</summary>
public sealed record ProjectSeed(GitService Git, ProjectLayout Layout, string Repository, string Commit,
    BpmCheckout Checkout, IReadOnlyDictionary<string, BpmPackageInfo> Packages, ProjectTemplateMode Template)
{
    internal bool CreatedRepository { get; init; }
}

/// <summary>
/// Project-specific setup, independent of Git worktree management and lock resolution.
/// A new engine can create its project marker from the verified revision before BPM
/// saves the manifest. Existing projects skip that step.
/// </summary>
public abstract class ProjectSetup
{
    public virtual string? GitAttributes => null;
    public virtual IReadOnlyList<string> GeneratedFolders => [];
    public virtual string? StarterGitIgnore => null;
    public virtual bool CanCreateAt(ProjectLayout layout) =>
        !Directory.Exists(layout.Root) || !Directory.EnumerateFileSystemEntries(layout.Root).Any();
    public virtual IEnumerable<string> TrackedFiles(ProjectLayout layout) => [];
    public virtual IEnumerable<BpmIssue> Inspect(ProjectLayout layout) => [];

    public virtual Task<BpmResult> CreateAsync(ProjectSeed seed, BpmManifest manifest, CancellationToken ct) =>
        Task.FromResult(new BpmResult(true, [], []));

    public virtual Task<BpmResult> ConfigureAsync(ProjectSeed seed, CancellationToken ct) =>
        Task.FromResult(new BpmResult(true, [], []));

    public virtual void PrepareContributor(ProjectLayout layout) { }
}
