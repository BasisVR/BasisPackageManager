namespace BasisPM.Core.Models;

public sealed class BasisInstall
{
    public required string RepoRoot { get; init; }
    public required string UnityProjectPath { get; init; }
    public required string Name { get; init; }
    public string? Alias { get; set; }
    public string UnityVersion { get; set; } = "unknown";
    public bool IsGitRepo { get; init; }
    public bool HasUnityProject { get; init; }
    public bool IsBasisCheckout { get; init; }
    public bool TakesBasisFromBpm { get; init; }
    /// <summary>An avatars, worlds and props project: BPM supplies all of Basis and none of it is edited here.</summary>
    public bool IsContentProject { get; init; }
    public bool IsBasisProject => IsBasisCheckout || TakesBasisFromBpm;
    public PackageManifest Manifest { get; set; } = new();

    /// <summary>The user-given alias when set, otherwise the folder name.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Name : Alias!;
}

public sealed record FoundProject(string RepoRoot, string UnityProjectPath, string UnityVersion, string Name);
