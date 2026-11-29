using System.Runtime.InteropServices;
using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public static class UnityBuildModules
{
    public static readonly string[] CoreClr = { "windows-coreclr", "linux-coreclr", "mac-coreclr" };
    private static readonly string[] Offer = CoreClr.Concat(new[] { "android", "ios", "webgl", "windows-il2cpp", "windows-mono", "linux-il2cpp", "linux-mono", "mac-il2cpp", "mac-mono", "documentation" }).ToArray();

    public static string HostPlatform(OSPlatform os) => os == OSPlatform.Windows ? "WINDOWS" : os == OSPlatform.OSX ? "MAC_OS" : "LINUX";

    public static string HostArchitecture(Architecture architecture) => architecture == Architecture.Arm64 ? "ARM64" : "X86_64";

    public static IReadOnlyList<string>? Available(UnityRelease release, OSPlatform os, Architecture architecture)
    {
        var downloads = (release.Downloads ?? new()).Where(d => d.Platform == HostPlatform(os)).ToList();
        var download = downloads.FirstOrDefault(d => d.Architecture == HostArchitecture(architecture)) ?? downloads.FirstOrDefault();
        return download?.Modules?.Select(m => m.Id).ToList();
    }

    public static IReadOnlyList<string> Offered(IEnumerable<string> available)
    {
        var set = available.ToHashSet(StringComparer.Ordinal);
        return Offer.Where(set.Contains).ToList();
    }

    public static IReadOnlyList<string> OfferedFor(UnityRelease release, OSPlatform os, Architecture architecture) =>
        Available(release, os, architecture) is { Count: > 0 } available ? Offered(available) : Fallback(os, release.Version);

    public static IReadOnlyList<string> Fallback(OSPlatform os, string? version)
    {
        var host = Own(os);
        var available = new List<string> { "android", "ios", "webgl", "linux-il2cpp", "documentation" };
        if (HasCoreClr(version)) available.AddRange(CoreClr);
        available.Add(host == "windows" ? "windows-il2cpp" : "windows-mono");
        available.Add(host == "mac" ? "mac-il2cpp" : "mac-mono");
        if (host != "linux") available.Add("linux-mono");
        return Offered(available);
    }

    public static IReadOnlyList<string> Preselected(OSPlatform os, IEnumerable<string> offered) => offered.Where(CoreClr.Contains).ToList();

    public static IReadOnlyList<string> ParseInstalled(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }
            return document.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("selected", out var s) && s.ValueKind == JsonValueKind.True && e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                .Select(e => e.GetProperty("id").GetString()!)
                .ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    public static IReadOnlyList<string> InstalledFor(string? editorPath)
    {
        var dir = string.IsNullOrWhiteSpace(editorPath) ? null : Path.GetDirectoryName(editorPath.TrimEnd('/', '\\'));
        for (var depth = 0; dir is not null && depth < 4; depth++, dir = Path.GetDirectoryName(dir))
        {
            var file = Path.Combine(dir, "modules.json");
            try
            {
                if (File.Exists(file))
                {
                    return ParseInstalled(File.ReadAllText(file));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write("Reading the Unity editor's modules.json", ex);
                return Array.Empty<string>();
            }
        }
        return Array.Empty<string>();
    }

    public static bool HasCoreClr(string? version) => UnityVersion.TryParse(version, out var v) && (v.Major > 6000 || v.Major == 6000 && v.Minor >= 7);

    private static string Own(OSPlatform os) => os == OSPlatform.Windows ? "windows" : os == OSPlatform.OSX ? "mac" : "linux";
}
