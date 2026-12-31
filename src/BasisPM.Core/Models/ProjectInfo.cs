using BasisPM.Core.Services;

namespace BasisPM.Core.Models;

public sealed class ProjectInfo
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required ProjectEngine Engine { get; init; }
    public required string EditorVersion { get; init; }
    public PackageManifest Manifest { get; set; } = new();
}
