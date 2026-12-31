namespace BasisPM.Core.Services;

internal sealed record UnityBasisRepository() : BasisRepository(BasisInstallService.BasisRepoUrl, BasisInstallService.DefaultBranch)
{
    private static readonly HashSet<string> UnityAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".unity", ".prefab", ".asset", ".mat", ".meta", ".controller", ".anim", ".overrideController", ".physicMaterial",
        ".physicsMaterial2D", ".lighting", ".playable", ".mask", ".renderTexture", ".spriteatlas", ".terrainlayer",
        ".preset", ".shadervariants", ".guiskin", ".fontsettings", ".cubemap", ".flare", ".signal", ".mixer", ".brush",
    };

    public const string Folder = "Basis";
    public override IReadOnlyList<string> LeftoverScopes { get; } = ["Packages", "Assets"];
    public override bool IsEditorAsset(string path) => UnityAssetExtensions.Contains(Path.GetExtension(path));
    public override string ProjectFolder => Folder;
    public override string VersionFile => "ProjectSettings/ProjectVersion.txt";
    public override string? ParseEditorVersion(string? text) => UnityProjectEngine.ParseEditorVersion(text);
    public override bool FollowSameName(string local) => local is not ("main" or "master");
    public override bool IsCandidateBranch(string branch) => base.IsCandidateBranch(branch)
        || branch.StartsWith("long-term-support", StringComparison.OrdinalIgnoreCase)
        || branch.StartsWith("experimental", StringComparison.OrdinalIgnoreCase);
}
