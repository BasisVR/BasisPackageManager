using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

internal sealed class UnityProjectManifest : IProjectManifest
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string PathFor(string project) => Path.Combine(project, "Packages", "manifest.json");

    internal static PackageManifest? TryRead(string path)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(path), new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (manifest is not null) manifest.Dependencies ??= new Dictionary<string, string>();
            return manifest;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyDictionary<string, string> ReadDependencies(string projectPath)
    {
        var path = PathFor(projectPath);
        string? text;
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Reading {path}", ex);
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        return ReadDependenciesFromText(text);
    }

    public IReadOnlyDictionary<string, string> ReadDependenciesFromText(string? text)
    {
        var lines = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return lines;
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Object) return lines;
            foreach (var p in deps.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) lines[p.Name] = p.Value.GetString()!;
                else if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("version", out var version)
                    && version.ValueKind == JsonValueKind.String) lines[p.Name] = version.GetString()!;
            }
        }
        catch (JsonException ex)
        {
            DiagnosticLog.Write("Reading the Unity package dependencies from manifest text", ex);
        }
        return lines;
    }

    public async Task SaveAsync(string project, PackageManifest manifest, CancellationToken ct)
    {
        var manifestPath = PathFor(project);
        var ending = Array.Empty<byte>();
        if (File.Exists(manifestPath))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
                JsonSerializer.Deserialize<PackageManifest>(bytes, JsonOpts);
                if (bytes.Length >= 2 && bytes[^2] == '\r' && bytes[^1] == '\n')
                {
                    ending = "\r\n"u8.ToArray();
                }
                else if (bytes.Length >= 1 && bytes[^1] == '\n')
                {
                    ending = "\n"u8.ToArray();
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{manifestPath} isn't valid JSON, so it was left unchanged. Fix or restore it, then try again.", ex);
            }
        }
        await AtomicFile.WriteAsync(manifestPath, async stream =>
        {
            await JsonSerializer.SerializeAsync(stream, manifest, JsonOpts, ct).ConfigureAwait(false);
            await stream.WriteAsync(ending, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<PackageManifest> ReadAsync(string path, CancellationToken ct)
    {
        var manifestPath = PathFor(path);
        if (!File.Exists(manifestPath))
        {
            return new PackageManifest();
        }

        await using var fs = File.OpenRead(manifestPath);
        return await JsonSerializer.DeserializeAsync<PackageManifest>(fs, JsonOpts, ct).ConfigureAwait(false) ?? new PackageManifest();
    }
}
