using System.Text.Json;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Server.Models;
using BasisPM.Server.Services;

// The registry lives in the website's packages/ folder (BasisVR/basisvr.github.io). These commands are run
// there: `check <registryDir> [--offline]` on pull requests, `refresh <registryDir> [--offline] [--no-versions]`
// on a schedule, which rewrites packages.json, catalog.json, packagelists.json and bundles.json in place, and
// `lts-cut <registryDir> <long-term-support-YYYYMMDD> [--replace]` when Basis cuts a long-term-support branch,
// which records the preset packages' current tagged versions as that branch's known-good set in lts.json.
if (args.Length >= 1 && args[0].Equals("lts-cut", StringComparison.OrdinalIgnoreCase))
{
    var positional = args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
    var folder = RegistrySite.RegistryFolder(positional.Count >= 2 ? positional[0] : null);
    var branch = positional.Count >= 2 ? positional[1] : positional.FirstOrDefault();
    if (folder is null || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(branch))
    {
        Console.Error.WriteLine($"Usage: lts-cut <registryDir> <long-term-support-YYYYMMDD> [--replace] (or set {RegistrySite.RegistryFolderEnvironment} and give only the branch).");
        Environment.ExitCode = 1;
        return;
    }
    var cut = LtsRegistry.Cut(folder, branch, DateOnly.FromDateTime(DateTime.UtcNow), args.Any(a => a.Equals("--replace", StringComparison.OrdinalIgnoreCase)));
    Console.WriteLine(cut.Message);
    foreach (var (id, version) in cut.Packages)
    {
        Console.WriteLine($"  {id} {version}");
    }
    foreach (var skipped in cut.Skipped)
    {
        Console.WriteLine($"  left out: {skipped}");
    }
    Environment.ExitCode = cut.Ok ? 0 : 1;
    return;
}

if (args.Length >= 1 && args[0].Equals("refresh", StringComparison.OrdinalIgnoreCase))
{
    var flags = args.Skip(1).Where(a => a.StartsWith("--", StringComparison.Ordinal)).Select(a => a.ToLowerInvariant()).ToHashSet();
    var folder = RegistrySite.RegistryFolder(args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)));
    Environment.ExitCode = await RefreshAsync(folder, flags.Contains("--offline"), !flags.Contains("--no-versions"));
    return;
}

if (args.Length >= 1 && (args[0].Equals("check", StringComparison.OrdinalIgnoreCase) || args[0].Equals("validate", StringComparison.OrdinalIgnoreCase)))
{
    var folder = RegistrySite.RegistryFolder(args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)));
    Environment.ExitCode = await CheckRegistryAsync(folder, args.Skip(1).Any(a => a.Equals("--offline", StringComparison.OrdinalIgnoreCase))) > 0 ? 1 : 0;
    return;
}

var builder = WebApplication.CreateBuilder(args);

var registryDir = RegistrySite.RegistryFolder(builder.Configuration["registry"]);
if (registryDir is null || !Directory.Exists(registryDir))
{
    Console.Error.WriteLine($"Point the server at a registry folder (the website's packages/) with --registry <folder> or {RegistrySite.RegistryFolderEnvironment}.");
    Environment.ExitCode = 1;
    return;
}
var dataDir = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
var store = new PackageStore(dataDir, registryDir);
store.ResolveImages(Path.Combine(registryDir, RegistrySite.IconsFolder));
builder.Services.AddSingleton(store);

builder.Services.AddSingleton(new PackageListStore(RegistrySite.PackageListsFile(registryDir)));

var app = builder.Build();

// The same feeds the registry folder holds as files, so a client can point at either.
app.MapGet("/packages.json", (PackageStore store) => Results.Ok(store.All()));
app.MapGet("/catalog.json", (PackageStore store) => Results.Ok(store.ToCatalog()));
app.MapGet("/packagelists.json", (PackageListStore packageLists) => Results.Ok(packageLists.All()));
app.MapGet("/bundles.json", (PackageListStore packageLists) => Results.Ok(packageLists.All())); // legacy alias
var advisoriesFile = Path.Combine(registryDir, AdvisoryService.FileName);
app.MapGet("/" + AdvisoryService.FileName, () => Results.Ok(LoadAdvisories(advisoriesFile)));

var api = app.MapGroup("/api");

api.MapGet("/packages", (PackageStore store, string? search, string? source, string? category, string? sort)
    => Results.Ok(store.Query(search, source, category, sort)));

api.MapGet("/packages/{id}", (PackageStore store, string id) =>
{
    var pkg = store.Get(id);
    return pkg is null ? Results.NotFound() : Results.Ok(pkg);
});

api.MapGet("/categories", (PackageStore store) => Results.Ok(store.Categories()));

// Core.Catalog-compatible feed consumed by the desktop Basis Package Manager (Settings → Catalog URL).
api.MapGet("/catalog", (PackageStore store) => Results.Ok(store.ToCatalog()));

api.MapGet("/packagelists", (PackageListStore packageLists) => Results.Ok(packageLists.All()));
api.MapGet("/packagelists/{id}", (PackageListStore packageLists, string id) =>
{
    var pl = packageLists.Get(id);
    return pl is null ? Results.NotFound() : Results.Ok(pl);
});
// Legacy aliases — pre-rename desktop apps and shared links still hit /api/bundles.
api.MapGet("/bundles", (PackageListStore packageLists) => Results.Ok(packageLists.All()));
api.MapGet("/bundles/{id}", (PackageListStore packageLists, string id) =>
{
    var pl = packageLists.Get(id);
    return pl is null ? Results.NotFound() : Results.Ok(pl);
});

// The write endpoint is OFF by default: it persists to disk and its data is served to every client
// and desktop app, so an open, unauthenticated POST is a registry-poisoning / package-hijack surface.
// Enable it deliberately with BASISPM_ENABLE_SUBMISSIONS=1, and/or require a shared secret with
// BASISPM_SUBMIT_TOKEN (clients send it as the X-Submit-Token header). Curated data always comes from
// the PR-reviewed registry folder, never this endpoint.
var submitToken = Environment.GetEnvironmentVariable("BASISPM_SUBMIT_TOKEN");
var submissionsEnabled = IsTrue(Environment.GetEnvironmentVariable("BASISPM_ENABLE_SUBMISSIONS"))
                         || !string.IsNullOrEmpty(submitToken);

if (submissionsEnabled)
{
    api.MapPost("/packages", (PackageStore store, RegistrySubmission sub, HttpContext ctx) =>
    {
        if (!string.IsNullOrEmpty(submitToken))
        {
            var provided = ctx.Request.Headers["X-Submit-Token"].ToString();
            if (!TokensMatch(provided, submitToken))
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }
        try
        {
            var pkg = store.Upsert(sub);
            return Results.Created($"/api/packages/{pkg.Id}", pkg);
        }
        catch (ArgumentException ex)
        {
            DiagnosticLog.Write("Validating a registry package submission", ex);
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            DiagnosticLog.Write("Adding a registry package submission", ex);
            return Results.Conflict(new { error = ex.Message });
        }
    });
}

app.Run();

static async Task<int> CheckRegistryAsync(string? folder, bool offline)
{
    if (folder is null || !Directory.Exists(folder))
    {
        Console.Error.WriteLine($"Give the registry folder (the website's packages/) as an argument or in {RegistrySite.RegistryFolderEnvironment}.");
        return 1;
    }
    var source = offline ? null : new HttpPackageVersionSource(Environment.GetEnvironmentVariable("GITHUB_TOKEN"), git: new GitService());
    var result = await RegistryValidator.CheckAsync(folder, source);
    Console.WriteLine(RegistryValidator.Format(result));
    return result.Errors;
}

static async Task<int> RefreshAsync(string? folder, bool offline, bool crawlVersions)
{
    if (folder is null || !Directory.Exists(folder))
    {
        Console.Error.WriteLine($"Give the registry folder (the website's packages/) as an argument or in {RegistrySite.RegistryFolderEnvironment}.");
        return 1;
    }
    if (!File.Exists(Path.Combine(folder, RegistrySite.PackagesFile)))
    {
        Console.Error.WriteLine($"{folder} has no {RegistrySite.PackagesFile}.");
        return 1;
    }
    var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
    var refresher = offline
        ? new RegistryRefresher(null, null, null, crawlVersions: false, Console.Out, Console.Error)
        : new RegistryRefresher(() => FetchBuiltInIdsAsync(token), new RepoStatsService(token),
            new PackageVersionCrawler(new HttpPackageVersionSource(token, git: new GitService())), crawlVersions, Console.Out, Console.Error);
    var result = await refresher.RefreshAsync(folder);

    Console.WriteLine(result.Written.Count == 0
        ? $"The registry is up to date ({result.Packages} packages, {result.PackageLists} package lists) in {folder}"
        : $"Refreshed the registry ({result.Packages} packages, {result.PackageLists} package lists): wrote {string.Join(", ", result.Written)} in {folder}");
    if (result.MissingStats > 0)
    {
        Console.Error.WriteLine($"Warning: repository stats could not be read for {result.MissingStats} of {result.Packages} packages, so they keep the stars and forks they had. Set GITHUB_TOKEN if the GitHub API rate limit was hit.");
    }
    return result.MissingStats * 2 > result.Packages ? 1 : 0;
}

// The set of package ids declared in the Basis developer-branch Packages/manifest.json — these ship
// with Basis and are badged "built-in". Repo/branch/path are overridable via env for forks/renames.
static async Task<HashSet<string>> FetchBuiltInIdsAsync(string? token)
{
    var repo = Environment.GetEnvironmentVariable("BASIS_MANIFEST_REPO") ?? "BasisVR/Basis";
    var branch = Environment.GetEnvironmentVariable("BASIS_MANIFEST_BRANCH") ?? "developer";
    var path = Environment.GetEnvironmentVariable("BASIS_MANIFEST_PATH") ?? "Basis/Packages/manifest.json";
    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("BasisPackageManager/1.0");
    http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github.raw");
    if (!string.IsNullOrWhiteSpace(token))
        http.DefaultRequestHeaders.Authorization = new("Bearer", token.Trim());
    string ContentsUrl(string file) => $"https://api.github.com/repos/{repo}/contents/{Uri.EscapeDataString(file).Replace("%2F", "/")}?ref={Uri.EscapeDataString(branch)}";
    try
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync(ContentsUrl(path)));
        if (doc.RootElement.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
            foreach (var dep in deps.EnumerateObject())
                ids.Add(dep.Name);
    }
    catch (Exception ex)
    {
        DiagnosticLog.Write($"Detecting built-in packages from {repo}@{branch}", ex);
        Console.Error.WriteLine($"  (built-in detection skipped — could not read {repo}@{branch}: {ex.Message})");
        return ids;
    }

    var lockPath = path[..(path.LastIndexOf('/') + 1)] + "packages-lock.json";
    try
    {
        using var lockDoc = JsonDocument.Parse(await http.GetStringAsync(ContentsUrl(lockPath)));
        if (lockDoc.RootElement.TryGetProperty("dependencies", out var locked) && locked.ValueKind == JsonValueKind.Object)
            foreach (var dep in locked.EnumerateObject())
                if (dep.Value.ValueKind == JsonValueKind.Object && dep.Value.TryGetProperty("source", out var source)
                    && source.ValueKind == JsonValueKind.String && source.GetString() == "embedded")
                    ids.Add(dep.Name);
    }
    catch (Exception ex) { DiagnosticLog.Write($"Reading embedded packages from {repo}@{branch}:{lockPath}", ex); }
    return ids;
}

static IReadOnlyList<PackageAdvisory> LoadAdvisories(string? path)
{
    if (path is null || !File.Exists(path)) return Array.Empty<PackageAdvisory>();
    try { return AdvisoryService.Parse(File.ReadAllText(path)); }
    catch (JsonException ex)
    {
        DiagnosticLog.Write($"Reading package advisories from {path}", ex);
        throw new InvalidOperationException($"{path} isn't valid JSON: {ex.Message}", ex);
    }
}

static bool IsTrue(string? v) =>
    v is not null && (v == "1"
        || v.Equals("true", StringComparison.OrdinalIgnoreCase)
        || v.Equals("yes", StringComparison.OrdinalIgnoreCase));

// Constant-time compare so a wrong token can't be recovered byte-by-byte via response timing.
static bool TokensMatch(string? provided, string expected) =>
    System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
        System.Text.Encoding.UTF8.GetBytes(provided ?? ""),
        System.Text.Encoding.UTF8.GetBytes(expected));

// Makes the implicit top-level Program class public so the integration-test project can
// drive the real app through WebApplicationFactory<Program>. Behaviourally inert.
public partial class Program { }
