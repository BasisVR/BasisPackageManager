using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

internal sealed class UnityProjectSetup : ProjectSetup
{
    // Unity also supports setting up folders with only a partial project.
    public override bool CanCreateAt(ProjectLayout layout) => true;
    public override string StarterGitIgnore => BasisGitDefaults.UnityIgnore;
    public override string GitAttributes => BasisGitDefaults.Attributes;
    public override IReadOnlyList<string> GeneratedFolders => BasisGitDefaults.GeneratedFolders;

    public override IEnumerable<string> TrackedFiles(ProjectLayout layout)
    {
        if (BasisConfigService.Exists(layout.Root)) yield return BasisConfigService.FileName;
        yield return "Packages/manifest.json";
    }

    public override IEnumerable<BpmIssue> Inspect(ProjectLayout layout) =>
        BasisConfigService.Check(layout.Root).Where(issue => issue.Subject != "server");

    public override void PrepareContributor(ProjectLayout layout) => Directory.CreateDirectory(layout.Workspace);

    public override async Task<BpmResult> ConfigureAsync(ProjectSeed seed, CancellationToken ct)
    {
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        var projectPath = seed.Layout.Root;
        var checkout = seed.Checkout;
        if (seed.Template == ProjectTemplateMode.None && Directory.Exists(Path.Combine(projectPath, "ProjectSettings")))
            issues.AddRange(CompareProjectSettings(projectPath, await seed.Git.ShowFileAsync(seed.Repository, seed.Commit, ProjectLayout.Join(checkout.ProjectFolder, "ProjectSettings/TagManager.asset"), ct).ConfigureAwait(false)));
        if (seed.Template != ProjectTemplateMode.Follow && !BasisConfigService.Exists(projectPath))
        {
            var config = BasisConfigService.Starter(projectPath);
            BasisConfigService.Write(projectPath, config);
            done.Add($"Wrote {BasisConfigService.FileName}: {config.ProductName}, {config.Identifier}. Give it an identifier of your own before you ship, so the app doesn't install over another.");
            if (seed.Template == ProjectTemplateMode.Copy) foreach (var line in BasisConfigService.ApplyToProject(projectPath, false).Done) done.Add(line);
        }

        var packagesManifest = UnityProjectManifest.PathFor(projectPath);
        if (!File.Exists(packagesManifest))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(packagesManifest)!);
            var basisManifest = await seed.Git.ShowFileAsync(seed.Repository, seed.Commit, ProjectLayout.Join(checkout.PackagesFolder, "manifest.json"), ct).ConfigureAwait(false);
            File.WriteAllText(packagesManifest, RegistryOnly(basisManifest) + "\n");
            done.Add("Created Packages/manifest.json with Basis's registry packages.");
        }
        return new(true, issues, done);
    }

    private static IReadOnlyList<BpmIssue> CompareProjectSettings(string projectPath, string? basisTagManager)
    {
        var issues = new List<BpmIssue>();
        var minePath = Path.Combine(projectPath, "ProjectSettings", "TagManager.asset");
        var mine = File.Exists(minePath) ? ReadTagManager(File.ReadAllLines(minePath)) : null;
        var basis = basisTagManager is null ? null : ReadTagManager(basisTagManager.ReplaceLineEndings().Split(Environment.NewLine));
        if (basis is null) return issues;
        for (var i = 0; i < basis.Value.Layers.Count; i++)
        {
            var wanted = basis.Value.Layers[i];
            if (wanted.Length == 0) continue;
            var have = mine is { } m && i < m.Layers.Count ? m.Layers[i] : "";
            if (have != wanted) issues.Add(new(BpmIssueLevel.Info, "layers", $"Basis expects layer {i} to be \"{wanted}\"" + (have.Length == 0 ? "; it's empty here." : $"; here it's \"{have}\".")));
        }
        foreach (var tag in basis.Value.Tags.Where(t => mine is not { } m || !m.Tags.Contains(t)))
            issues.Add(new(BpmIssueLevel.Info, "tags", $"Basis expects a tag called \"{tag}\"."));
        return issues;
    }

    private static (List<string> Layers, HashSet<string> Tags)? ReadTagManager(IEnumerable<string> lines)
    {
        var layers = new List<string>();
        var tags = new HashSet<string>(StringComparer.Ordinal);
        string? section = null;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("  tags:", StringComparison.Ordinal)) { section = "tags"; if (line.Trim() == "tags: []") section = null; continue; }
            if (line.StartsWith("  layers:", StringComparison.Ordinal)) { section = "layers"; continue; }
            if (!line.StartsWith("  - ", StringComparison.Ordinal)) { if (!line.StartsWith("   ", StringComparison.Ordinal)) section = null; continue; }
            var value = line[4..].Trim();
            if (section == "tags") tags.Add(value);
            else if (section == "layers") layers.Add(value);
        }
        return (layers, tags);
    }

    private static string RegistryOnly(string? manifestText)
    {
        var result = new Dictionary<string, object?>();
        var dependencies = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(manifestText))
        {
            try
            {
                using var document = JsonDocument.Parse(manifestText, BpmStore.JsonRead);
                if (document.RootElement.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
                    foreach (var p in deps.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { } value && !value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) dependencies[p.Name] = value;
                foreach (var p in document.RootElement.EnumerateObject().Where(p => p.Name != "dependencies")) result[p.Name] = p.Value.Clone();
            }
            catch (JsonException) { }
        }
        result["dependencies"] = dependencies;
        return JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    }
}
