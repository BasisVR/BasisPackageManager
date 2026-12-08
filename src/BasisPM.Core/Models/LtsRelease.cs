using System.Text.Json.Serialization;

namespace BasisPM.Core.Models;

/// <summary>A Basis long-term-support branch's known-good package versions, as lts.json in the registry records them.
/// lts.json maps each branch name (long-term-support-YYYYMMDD) to one of these.</summary>
public sealed class LtsRelease
{
    /// <summary>The day the known-good set was recorded, yyyy-MM-dd.</summary>
    [JsonPropertyName("cut")] public string Cut { get; set; } = "";

    /// <summary>Package id to the registry version that is known good on this branch.</summary>
    [JsonPropertyName("packages")] public Dictionary<string, string> Packages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
