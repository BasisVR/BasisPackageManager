namespace BasisPM.Core.Services;

/// <summary>Repository conventions of a Basis distribution. A marker, when present, is at the Git root.</summary>
public record BasisRepository(string Url, string? DefaultBranch, string? Marker = null, string? Packages = null)
{
    /// <summary>Top-level content scopes eligible for automatic cleanup after an upstream update.</summary>
    public virtual IReadOnlyList<string> LeftoverScopes => [];
    public virtual bool IsEditorAsset(string path) => false;
    public virtual string ProjectFolder => "";
    public virtual string? VersionFile => Marker;
    public virtual string? DetectionMarker => Marker ?? (VersionFile is { Length: > 0 } file
        ? string.Join('/', new[] { ProjectFolder, file }.Where(part => part.Length > 0).Select(part => part.Replace('\\', '/')))
        : null);
    public virtual string? ParseEditorVersion(string? text) => null;

    /// <summary>A distribution may follow the configured origin of each framework clone.</summary>
    public virtual Task<string> UpstreamAsync(GitService git, string root, CancellationToken ct) => Task.FromResult(Url);

    /// <summary>Null leaves revision selection to the remote's HEAD.</summary>
    public string? RevisionFor(string url, string? revision = null) =>
        !string.IsNullOrWhiteSpace(revision) ? revision.Trim() :
        string.Equals(url.TrimEnd('/'), Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ? DefaultBranch : null;

    public string FallbackBranch => DefaultBranch ?? "main";
    public virtual bool FollowSameName(string local) => true;
    public virtual bool IsCandidateBranch(string branch) => branch == FallbackBranch;
}
