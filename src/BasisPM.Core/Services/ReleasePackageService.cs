using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

/// <summary>A package published as a zip on a GitHub release (package.json at the zip's root, the layout VPM listings use).</summary>
public sealed record ReleasePackage(string Owner, string Repo, string Tag, string PackageId, string ZipName, string ZipUrl, long Size, string? Digest, string? ReleaseUrl)
{
    public string Repository => $"https://github.com/{Owner}/{Repo}";
}

/// <summary>Where a release zip was installed from, kept next to the package as <see cref="ReleasePackageService.MarkerName"/>.
/// Unity skips dot files, so the marker gets no .meta and never shows in the editor.</summary>
public sealed class ReleaseInstallRecord
{
    [JsonPropertyName("repository")] public string Repository { get; set; } = "";
    [JsonPropertyName("tag")] public string Tag { get; set; } = "";
    [JsonPropertyName("asset")] public string Asset { get; set; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("version")] public string? Version { get; set; }
}

/// <summary>A release zip unpacked next to Packages/ and checked, waiting for <see cref="ReleasePackageService.Commit"/>.</summary>
public sealed record StagedRelease(ReleasePackage Release, string Folder, UpmPackageJson Package, string Sha256);

/// <summary>
/// Installs packages from GitHub release zips into Packages/&lt;id&gt;. Some packages exist only as release assets (built
/// by CI from several repositories), so no git URL can reach them, and an author's default branch is their development
/// line, not something that was checked and released.
/// </summary>
public sealed class ReleasePackageService
{
    public const string MarkerName = ".bpm-release.json";
    private const long MaxUnpackedBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxEntries = 200_000;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly GitHubApiService _api;
    private readonly HttpClient _http;

    public ReleasePackageService(GitHubApiService api, HttpClient? http = null)
    {
        _api = api;
        _http = http ?? HttpRetryHandler.CreateClient(TimeSpan.FromMinutes(10));
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("BasisPackageManager/1.0");
        }
    }

    /// <summary>
    /// The package zip on the release tagged <paramref name="tag"/>, or with no tag on the newest release that isn't a
    /// draft or a prerelease (with <paramref name="packageId"/>, the newest such release carrying that package's zip, since
    /// one repo can publish several packages). Null when there is no such release or it has no package zip.
    /// </summary>
    public async Task<ReleasePackage?> FindAsync(string owner, string repo, string? tag, string? packageId, string? token = null, CancellationToken ct = default)
    {
        if (tag is not null)
        {
            var tagged = await _api.GetReleaseByTagAsync(owner, repo, tag, token, ct).ConfigureAwait(false);
            return tagged is null ? null : await PickAsync(owner, repo, tagged, packageId, ct).ConfigureAwait(false);
        }
        foreach (var release in await _api.GetReleasesAsync(owner, repo, token, ct).ConfigureAwait(false))
        {
            if (release.Draft || release.Prerelease)
            {
                continue;
            }
            // Without a package id, only the newest release counts: an older release's zip isn't what a link to the repo means.
            var found = await PickAsync(owner, repo, release, packageId, ct).ConfigureAwait(false);
            if (found is not null || packageId is null)
            {
                return found;
            }
        }
        return null;
    }

    private async Task<ReleasePackage?> PickAsync(string owner, string repo, GitHubRelease release, string? packageId, CancellationToken ct)
    {
        var id = packageId;
        if (id is null && (release.Assets ?? new()).FirstOrDefault(a => a.Name.Equals("package.json", StringComparison.OrdinalIgnoreCase)) is { } json && IsGitHubDownload(json.DownloadUrl))
        {
            try
            {
                using var res = await _http.GetAsync(json.DownloadUrl, ct).ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                {
                    id = JsonSerializer.Deserialize<UpmPackageJson>(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.Name;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                DiagnosticLog.Write($"Reading package.json of the {release.TagName} release of {owner}/{repo}", ex);
            }
        }
        var zip = ZipFor(release, string.IsNullOrWhiteSpace(id) ? null : id);
        if (zip is null)
        {
            return null;
        }
        var packageName = string.IsNullOrWhiteSpace(id) ? NameFromAsset(zip.Name) : id!;
        return packageName is null ? null : new ReleasePackage(owner, repo, release.TagName, packageName, zip.Name, zip.DownloadUrl, zip.Size, zip.Digest, release.HtmlUrl);
    }

    /// <summary>The zip named &lt;id&gt;-&lt;version&gt;.zip (or &lt;id&gt;.zip), or with no id the release's only zip.</summary>
    public static GitHubReleaseAsset? ZipFor(GitHubRelease release, string? packageId)
    {
        var zips = (release.Assets ?? new()).Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && IsGitHubDownload(a.DownloadUrl)).ToList();
        if (packageId is null)
        {
            return zips.Count == 1 ? zips[0] : null;
        }
        return zips.FirstOrDefault(a => a.Name.Equals(packageId + ".zip", StringComparison.OrdinalIgnoreCase))
            ?? zips.FirstOrDefault(a => a.Name.StartsWith(packageId + "-", StringComparison.OrdinalIgnoreCase) && char.IsDigit(a.Name[packageId.Length + 1]));
    }

    private static string? NameFromAsset(string zipName)
    {
        var stem = zipName[..^4];
        var dash = stem.IndexOf('-');
        while (dash > 0 && dash + 1 < stem.Length && !char.IsDigit(stem[dash + 1]))
        {
            dash = stem.IndexOf('-', dash + 1);
        }
        var name = dash > 0 ? stem[..dash] : stem;
        return BasisDevStore.IsValidId(name) ? name : null;
    }

    private static bool IsGitHubDownload(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Downloads the zip, checks its digest and that its package.json names <see cref="ReleasePackage.PackageId"/>,
    /// and unpacks it into a hidden folder in Packages/. Nothing Unity loads changes until <see cref="Commit"/>.</summary>
    public async Task<StagedRelease> StageAsync(string projectPath, ReleasePackage release, Action<string>? progress = null, CancellationToken ct = default)
        => await StageAsync(ProjectLayout.For(projectPath), release, progress, ct).ConfigureAwait(false);

    public Task<StagedRelease> StageAsync(BasisInstall install, ReleasePackage release, Action<string>? progress = null, CancellationToken ct = default)
        => StageAsync(install.Layout, release, progress, ct);

    public async Task<StagedRelease> StageAsync(ProjectLayout layout, ReleasePackage release, Action<string>? progress = null, CancellationToken ct = default)
    {
        if (!BasisDevStore.IsValidId(release.PackageId))
        {
            throw new InvalidOperationException($"\"{release.PackageId}\" isn't a valid package name.");
        }
        var packages = layout.Packages;
        Directory.CreateDirectory(packages);
        var staging = Path.Combine(packages, $".{release.PackageId}.bpm-staging");
        var download = staging + ".zip";
        Discard(staging);
        try
        {
            progress?.Invoke($"Downloading {release.ZipName}");
            string sha256;
            using (var res = await _http.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                res.EnsureSuccessStatusCode();
                await using var file = File.Create(download);
                await using var body = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            if (release.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && !digest[7..].Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{release.ZipName} doesn't match the SHA-256 GitHub lists for it, so it wasn't installed.");
            }

            progress?.Invoke($"Unpacking {release.ZipName}");
            Unpack(download, staging, ct);
            var package = PackageJsonFile.Read(staging) ?? throw new InvalidOperationException($"{release.ZipName} has no package.json at its top level, so it isn't a Unity package.");
            if (!package.Name.Equals(release.PackageId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{release.ZipName} holds {package.Name}, not {release.PackageId}.");
            }
            return new StagedRelease(release, staging, package, sha256);
        }
        catch
        {
            Discard(staging);
            throw;
        }
        finally
        {
            TryDelete(download);
        }
    }

    /// <summary>Unpacks into <paramref name="dest"/>, refusing entries that would land outside it. A zip whose only
    /// top-level entry is a folder holding package.json is unpacked from inside that folder.</summary>
    public static void Unpack(string zipPath, string dest, CancellationToken ct = default)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count > MaxEntries)
        {
            throw new InvalidOperationException($"{Path.GetFileName(zipPath)} has more than {MaxEntries} entries.");
        }
        var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        var prefix = "";
        if (!names.Contains("package.json"))
        {
            var tops = names.Select(n => n.Split('/')[0]).Distinct(StringComparer.Ordinal).ToList();
            if (tops.Count == 1 && names.Contains(tops[0] + "/package.json"))
            {
                prefix = tops[0] + "/";
            }
        }
        var root = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }
            name = name[prefix.Length..];
            if (name.Length == 0)
            {
                continue;
            }
            var target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{Path.GetFileName(zipPath)} has an entry ({entry.FullName}) that points outside the package folder, so it wasn't installed.");
            }
            if (name.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            total += entry.Length;
            if (total > MaxUnpackedBytes)
            {
                throw new InvalidOperationException($"{Path.GetFileName(zipPath)} unpacks to more than 4 GB.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>The folder a release zip of <paramref name="packageId"/> was installed into, or null when Packages/&lt;id&gt;
    /// is missing or wasn't installed from a release (a package the project keeps itself, which is never replaced).</summary>
    public static ReleaseInstallRecord? ReadMarker(string projectPath, string packageId)
        => ReadMarker(ProjectLayout.For(projectPath), packageId);

    public static ReleaseInstallRecord? ReadMarker(ProjectLayout layout, string packageId)
    {
        var marker = Path.Combine(layout.Packages, packageId, MarkerName);
        try
        {
            return File.Exists(marker) ? JsonSerializer.Deserialize<ReleaseInstallRecord>(File.ReadAllText(marker)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DiagnosticLog.Write($"Reading {marker}", ex);
            return null;
        }
    }

    /// <summary>Why Packages/&lt;id&gt; can't take a release install, or null when it's free or an earlier release install.</summary>
    public static string? Blocker(string projectPath, string packageId)
        => Blocker(ProjectLayout.For(projectPath), packageId);

    public static string? Blocker(ProjectLayout layout, string packageId)
    {
        var folder = Path.Combine(layout.Packages, packageId);
        return Directory.Exists(folder) && ReadMarker(layout, packageId) is null
            ? $"Packages/{packageId} already holds a copy of {packageId} that this project keeps itself, so it was left alone. Remove that folder to install the release."
            : null;
    }

    /// <summary>Swaps the staged package into Packages/&lt;id&gt; (replacing an earlier release install), records where it
    /// came from, and drops the manifest.json and bpm-manifest.json lines for it, since the folder now provides it.</summary>
    public async Task<string> CommitAsync(BasisInstall install, StagedRelease staged, CancellationToken ct = default)
    {
        var project = install.ProjectPath;
        var id = staged.Release.PackageId;
        var layout = install.Layout;
        if (Blocker(layout, id) is { } blocker)
        {
            Discard(staged.Folder);
            throw new InvalidOperationException(blocker);
        }
        var record = new ReleaseInstallRecord
        {
            Repository = staged.Release.Repository,
            Tag = staged.Release.Tag,
            Asset = staged.Release.ZipName,
            Sha256 = staged.Sha256,
            Version = staged.Package.Version,
        };
        File.WriteAllText(Path.Combine(staged.Folder, MarkerName), JsonSerializer.Serialize(record, Indented));

        var folder = Path.Combine(layout.Packages, id);
        var old = Path.Combine(layout.Packages, $".{id}.bpm-old");
        Discard(old);
        if (Directory.Exists(folder))
        {
            FileRetry.Run(() => Directory.Move(folder, old));
        }
        try
        {
            FileRetry.Run(() => Directory.Move(staged.Folder, folder));
        }
        catch
        {
            if (Directory.Exists(old) && !Directory.Exists(folder))
            {
                FileRetry.Run(() => Directory.Move(old, folder));
            }
            throw;
        }
        var previous = await install.Engine.Manifest.ReadAsync(project, ct).ConfigureAwait(false);
        var manifest = new PackageManifest { Dependencies = new Dictionary<string, string>(previous.Dependencies, StringComparer.OrdinalIgnoreCase) };
        if (manifest.Dependencies.Keys.FirstOrDefault(k => k.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } key)
        {
            manifest.Dependencies.Remove(key);
            var applied = await install.Engine.Mounts.ApplySelectionAsync(layout, previous, manifest,
                BpmStore.ReadManifest(layout).Settings, ct).ConfigureAwait(false);
            if (!applied.Ok)
            {
                try
                {
                    FileRetry.Run(() => Directory.Move(folder, staged.Folder));
                    if (Directory.Exists(old)) FileRetry.Run(() => Directory.Move(old, folder));
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                { DiagnosticLog.Write($"Restoring {folder} after release mount failed", rollback); }
                throw new InvalidOperationException(string.Join(Environment.NewLine, applied.Issues.Select(issue => issue.Message)));
            }
        }
        Discard(old);
        install.Manifest = manifest;
        BasisPackagesStore.Remove(layout, id);
        return folder;
    }

    public static void Discard(string folder)
    {
        if (Directory.Exists(folder))
        {
            try
            {
                FileRetry.DeleteDirectory(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Deleting {folder}", ex);
            }
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Deleting {file}", ex);
        }
    }
}
