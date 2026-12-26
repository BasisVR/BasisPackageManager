using System.Text.Json.Serialization;

namespace BasisPM.Server.Models;

public sealed class RegistryPackage
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("authorUrl")] public string? AuthorUrl { get; set; }
    [JsonPropertyName("category")] public string Category { get; set; } = "Misc";
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();

    // official | community
    [JsonPropertyName("source")] public string Source { get; set; } = "community";

    // Every source the package belongs to, for example official and basis-labs together. Source stays the
    // single primary value older clients read.
    [JsonPropertyName("sources"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Sources { get; set; }

    // UPM git dependency URL — works for both GitHub and GitLab.
    [JsonPropertyName("gitUrl")] public string? GitUrl { get; set; }
    [JsonPropertyName("repoUrl")] public string? RepoUrl { get; set; }
    [JsonPropertyName("reviewedCommit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ReviewedCommit { get; set; }

    [JsonPropertyName("unity")] public string? Unity { get; set; }
    // The Basis version this package was built/tested against (free-form: branch, tag or version — e.g. "main" or "1.2.0").
    [JsonPropertyName("basisVersion")] public string? BasisVersion { get; set; }
    // SPDX license string or expression (e.g. "MIT", "MIT AND Unlicense"). Read from the package's package.json.
    [JsonPropertyName("license")] public string? License { get; set; }
    [JsonPropertyName("version")] public string Version { get; set; } = "0.0.0";
    [JsonPropertyName("stars")] public int Stars { get; set; }
    [JsonPropertyName("forks")] public int Forks { get; set; }
    [JsonPropertyName("icon")] public string Icon { get; set; } = "📦";
    // Optional promo image. Self-hosted only: a path under the site's icons/ folder
    // (e.g. "icons/com.basis.sdk.png"), never an arbitrary remote URL. Emoji Icon is the fallback.
    [JsonPropertyName("image")] public string? Image { get; set; }
    [JsonPropertyName("updated")] public string Updated { get; set; } = "";
    [JsonPropertyName("dependencies")] public Dictionary<string, string>? Dependencies { get; set; }

    // Optional per-package community + funding links, shown on the package's registry page.
    [JsonPropertyName("discord")] public string? Discord { get; set; }
    [JsonPropertyName("donate")] public string? Donate { get; set; }
    // Optional author-provided link (homepage / showcase / docs / video), shown on the package's page.
    [JsonPropertyName("link")] public string? Link { get; set; }
    [JsonPropertyName("server"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Server { get; set; }
    // Packages this one takes the place of, for a package whose own package.json has no legacyPackages.
    [JsonPropertyName("legacyPackages"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? LegacyPackages { get; set; }
    [JsonPropertyName("versions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<RegistryVersion>? Versions { get; set; }
}

public sealed class RegistryVersion
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("ref"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Ref { get; set; }
    [JsonPropertyName("commit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Commit { get; set; }
    [JsonPropertyName("displayName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DisplayName { get; set; }
    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Description { get; set; }
    [JsonPropertyName("unity"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Unity { get; set; }
    [JsonPropertyName("unityRelease"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? UnityRelease { get; set; }
    [JsonPropertyName("basis"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(BasisPM.Core.Models.BasisCompatibilityConverter))] public BasisPM.Core.Models.BasisCompatibility? Basis { get; set; }
    [JsonPropertyName("license"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? License { get; set; }
    [JsonPropertyName("dependencies"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? Dependencies { get; set; }
    [JsonPropertyName("gitDependencies"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? GitDependencies { get; set; }
    [JsonPropertyName("legacyPackages"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? LegacyPackages { get; set; }
}

public sealed class RegistrySubmission
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("authorUrl")] public string? AuthorUrl { get; set; }
    [JsonPropertyName("category")] public string? Category { get; set; }
    [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("gitUrl")] public string? GitUrl { get; set; }
    [JsonPropertyName("repoUrl")] public string? RepoUrl { get; set; }
    [JsonPropertyName("unity")] public string? Unity { get; set; }
    [JsonPropertyName("basisVersion")] public string? BasisVersion { get; set; }
    [JsonPropertyName("license")] public string? License { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("dependencies")] public Dictionary<string, string>? Dependencies { get; set; }
    [JsonPropertyName("discord")] public string? Discord { get; set; }
    [JsonPropertyName("donate")] public string? Donate { get; set; }
    [JsonPropertyName("link")] public string? Link { get; set; }
    [JsonPropertyName("server")] public bool? Server { get; set; }
}
