using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public sealed record BpmMountPlan(ProjectLayout Layout, IReadOnlyList<BpmMountLine> Lines,
    BpmSettings? Settings, IReadOnlyList<BpmIssue> Issues);

/// <summary>
/// BPM resolves local package paths. The editor decides how to expose them, which
/// previous entries it owns, and how to report differences without writing.
/// </summary>
public interface IProjectMounts
{
    bool CanMount(ProjectLayout layout);
    PackageManifest? ReadListedPackages(ProjectLayout layout);
    Task<BpmResult> ApplySelectionAsync(ProjectLayout layout, PackageManifest previous, PackageManifest proposed,
        BpmSettings? settings, CancellationToken ct);
    Task<BpmResult> ApplyAsync(BpmMountPlan plan, CancellationToken ct);
    IEnumerable<BpmIssue> Inspect(ProjectLayout layout, IReadOnlyList<BpmMountLine> mounts);
}
