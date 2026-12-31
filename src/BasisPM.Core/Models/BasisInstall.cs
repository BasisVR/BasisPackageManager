using System.Text.Json.Serialization;
using BasisPM.Core.Services;

namespace BasisPM.Core.Models;

public sealed class BasisInstall
{
    [JsonIgnore]
    public ProjectEngine Engine { get; init; } = ProjectService.Default.DefaultEngine;
    public required string RepoRoot { get; init; }
    public required string ProjectPath { get; init; }
    public required string Name { get; init; }
    public string? Alias { get; set; }
    public string EditorVersion { get; set; } = "unknown";
    public bool IsGitRepo { get; init; }
    public bool HasProject { get; init; }
    public bool HasUnityProject => HasProject && Engine is UnityProjectEngine;
    [JsonIgnore]
    public string EditorLabel => $"{Engine.Name} {EditorVersion}";
    [JsonIgnore]
    public ProjectLayout Layout => Engine.Layout(ProjectPath);
    public bool IsEditorOpen() => Engine.IsEditorOpen(ProjectPath);
    public bool IsBasisCheckout { get; init; }
    public bool TakesBasisFromBpm { get; init; }
    /// <summary>An avatars, worlds and props project: BPM supplies all of Basis and none of it is edited here.</summary>
    public bool IsContentProject { get; init; }
    public bool IsBasisProject => IsBasisCheckout || TakesBasisFromBpm;
    public PackageManifest Manifest { get; set; } = new();

    /// <summary>The user-given alias when set, otherwise the folder name.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Name : Alias!;
}

public sealed record FoundProject(string RepoRoot, string ProjectPath, string EditorVersion, string Name)
{
    [JsonIgnore]
    public ProjectEngine Engine { get; init; } = ProjectService.Default.DefaultEngine;
}
