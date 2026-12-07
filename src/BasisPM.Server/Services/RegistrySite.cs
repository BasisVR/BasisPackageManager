using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BasisPM.Core.Services;

namespace BasisPM.Server.Services;

/// <summary>
/// The registry folder is the website's packages/ directory (BasisVR/basisvr.github.io): packages.json,
/// packagelists.json (+ the legacy bundles.json), catalog.json, advisories.json, checks.json and icons/.
/// </summary>
public static class RegistrySite
{
    public const string RegistryFolderEnvironment = "BASISPM_REGISTRY_DIR";
    public const string PackagesFile = "packages.json";
    public const string CatalogFile = "catalog.json";
    public const string PackageListsFileName = "packagelists.json";
    public const string LegacyPackageListsFile = "bundles.json";
    public const string IconsFolder = "icons";

    public static readonly JsonSerializerOptions OutputOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions CompactOptions = new(OutputOptions) { WriteIndented = false };

    /// <summary>The registry folder: <paramref name="explicitPath"/> when given, else <see cref="RegistryFolderEnvironment"/>, else null.</summary>
    public static string? RegistryFolder(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }
        if (Environment.GetEnvironmentVariable(RegistryFolderEnvironment) is { Length: > 0 } custom)
        {
            return Path.GetFullPath(custom);
        }
        return null;
    }

    public static string PackageListsFile(string registryFolder)
    {
        var current = Path.Combine(registryFolder, PackageListsFileName);
        var legacy = Path.Combine(registryFolder, LegacyPackageListsFile);
        return !File.Exists(current) && File.Exists(legacy) ? legacy : current;
    }

    /// <summary>
    /// Serializes <paramref name="value"/> in the layout the existing file already uses (indented or on one line, LF or CRLF,
    /// with or without a final newline; new files are indented with LF and a final newline) and writes it atomically.
    /// Returns false and leaves the file alone when the content is unchanged.
    /// </summary>
    public static bool WriteJsonIfChanged<T>(string path, T value)
    {
        string? existing = null;
        try
        {
            existing = File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading {path} before rewriting it", ex);
        }
        var body = existing is null ? null : existing.TrimEnd('\r', '\n');
        var compact = body is not null && body.Length > 0 && !body.Contains('\n');
        var crlf = existing is not null && existing.Contains("\r\n", StringComparison.Ordinal);
        var finalNewline = existing is null || existing.EndsWith('\n');

        var text = JsonLiterals.UnescapeSurrogatePairs(JsonSerializer.Serialize(value, compact ? CompactOptions : OutputOptions));
        if (finalNewline)
        {
            text += "\n";
        }
        if (crlf)
        {
            text = text.Replace("\n", "\r\n", StringComparison.Ordinal);
        }
        if (existing is not null && string.Equals(existing, text, StringComparison.Ordinal))
        {
            return false;
        }
        AtomicFile.WriteAllText(path, text);
        return true;
    }
}
