using System.Text.Json;
using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public static class BasisPackagesStore
{
    public const string FileName = BpmStore.ManifestFileName;

    private static readonly JsonDocumentOptions PackageJson = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static string FilePath(string projectPath) => BpmStore.ManifestPath(projectPath);

    public static IReadOnlyDictionary<string, BasisPackageEntry> Read(string projectPath)
        => Read(ProjectLayout.For(projectPath));

    public static IReadOnlyDictionary<string, BasisPackageEntry> Read(ProjectLayout layout)
    {
        var result = new Dictionary<string, BasisPackageEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var manifest = BpmStore.ReadManifest(layout);
            var locked = BpmStore.ReadLock(layout);
            foreach (var (id, package) in manifest.Packages)
                if (BasisDevStore.IsValidId(id) && package.IsEnabled && ToEntry(package, Find(locked.Packages, id)) is { } entry) result.TryAdd(id, entry);
            // Packages a preset or another package brings in are listed through bpm-lock.json, not as their own line in bpm-manifest.json.
            foreach (var (id, lockedPackage) in locked.Packages)
            {
                if (!BasisDevStore.IsValidId(id) || result.ContainsKey(id) || Key(manifest.Packages, id) is not null)
                {
                    continue;
                }
                if (ToEntry(new BpmManifestPackage { Version = lockedPackage.Requested ?? lockedPackage.Version }, lockedPackage) is { } entry)
                {
                    result.TryAdd(id, entry);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { DiagnosticLog.Write($"Reading {FilePath(layout.Root)}", ex); }
        return result;
    }

    public static BasisPackageEntry? Find(string projectPath, string packageId) => Read(projectPath).GetValueOrDefault(packageId);

    public static BasisPackageEntry? Find(ProjectLayout layout, string packageId) => Read(layout).GetValueOrDefault(packageId);

    public static void Set(string projectPath, string packageId, BasisPackageEntry entry)
        => Set(ProjectLayout.For(projectPath), packageId, entry);

    public static void Set(ProjectLayout layout, string packageId, BasisPackageEntry entry)
    {
        if (!BasisDevStore.IsValidId(packageId)) throw new ArgumentException($"\"{packageId}\" can't be listed in {FileName}.");
        BpmStore.Update(layout, (manifest, locked) =>
        {
            var url = entry.Url.Trim();
            var existing = Key(manifest.Packages, packageId) is { } key ? manifest.Packages[key] : null;
            var existingLock = Key(locked.Packages, packageId) is { } lockKey ? locked.Packages[lockKey] : null;
            Remove(manifest.Packages, packageId);
            Remove(locked.Packages, packageId);
            var extra = entry.Extra ?? existing?.Extra;
            var requested = BpmVersion.Git(url, entry.Path, Blank(entry.Ref));
            manifest.Packages[packageId] = new BpmManifestPackage { Version = requested, Enabled = existing?.Enabled, CopiedFrom = existing?.CopiedFrom, ForkOf = Blank(entry.ForkOf), NeededBy = existing?.NeededBy, Extra = extra };
            locked.Packages[packageId] = new BpmLockPackage
            {
                Version = BpmVersion.Git(url, entry.Path, Blank(entry.Commit) ?? Blank(entry.Ref)),
                Requested = requested,
                PackageVersion = Blank(entry.Version),
                ForkOf = Blank(entry.ForkOf),
                Depth = existingLock?.Depth ?? 0,
                Dependencies = existingLock?.Dependencies,
            };
        });
    }

    public static bool Remove(string projectPath, string packageId)
        => Remove(ProjectLayout.For(projectPath), packageId);

    public static bool Remove(ProjectLayout layout, string packageId)
    {
        if (!File.Exists(FilePath(layout.Root)) && !File.Exists(BpmStore.LegacyPath(layout))) return false;
        var removed = false;
        BpmStore.Update(layout, (manifest, locked) =>
        {
            removed = Remove(manifest.Packages, packageId);
            Remove(locked.Packages, packageId);
        });
        return removed;
    }

    /// <summary>Records that <paramref name="dependent"/> needs <paramref name="packageId"/>. A package listed without
    /// neededBy was added directly and stays that way unless <paramref name="installedForIt"/> says this install put it there.</summary>
    public static void MarkNeededBy(string projectPath, string packageId, string dependent, bool installedForIt)
        => MarkNeededBy(ProjectLayout.For(projectPath), packageId, dependent, installedForIt);

    public static void MarkNeededBy(ProjectLayout layout, string packageId, string dependent, bool installedForIt)
    {
        if (string.Equals(packageId, dependent, StringComparison.OrdinalIgnoreCase) || !Exists(layout))
        {
            return;
        }
        BpmStore.Update(layout, (manifest, locked) =>
        {
            if (Find(manifest.Packages, packageId) is not { } package || package.NeededBy is null && !installedForIt)
            {
                return;
            }
            package.NeededBy ??= new List<string>();
            if (!package.NeededBy.Contains(dependent, StringComparer.OrdinalIgnoreCase))
            {
                package.NeededBy.Add(dependent);
            }
            if (Find(locked.Packages, packageId) is { } lockedPackage)
            {
                lockedPackage.Depth = Math.Max(lockedPackage.Depth, 1);
            }
        });
    }

    /// <summary>Marks a package as added directly, so removing the packages that needed it leaves it alone.</summary>
    public static void MarkDirect(string projectPath, string packageId)
        => MarkDirect(ProjectLayout.For(projectPath), packageId);

    public static void MarkDirect(ProjectLayout layout, string packageId)
    {
        if (!Exists(layout))
        {
            return;
        }
        BpmStore.Update(layout, (manifest, locked) =>
        {
            if (Find(manifest.Packages, packageId) is { } package)
            {
                package.NeededBy = null;
            }
            if (Find(locked.Packages, packageId) is { } lockedPackage)
            {
                lockedPackage.Depth = 0;
            }
        });
    }

    /// <summary>Takes a removed package out of every neededBy list and returns the dependencies nothing needs any more.</summary>
    public static IReadOnlyList<string> ReleaseNeededBy(string projectPath, string removedId)
        => ReleaseNeededBy(ProjectLayout.For(projectPath), removedId);

    public static IReadOnlyList<string> ReleaseNeededBy(ProjectLayout layout, string removedId)
    {
        var unneeded = new List<string>();
        if (!Exists(layout))
        {
            return unneeded;
        }
        BpmStore.Update(layout, (manifest, _) =>
        {
            foreach (var (id, package) in manifest.Packages)
            {
                if (package.NeededBy is not { } needers || needers.RemoveAll(n => string.Equals(n, removedId, StringComparison.OrdinalIgnoreCase)) == 0)
                {
                    continue;
                }
                if (needers.Count == 0)
                {
                    unneeded.Add(id);
                }
            }
        });
        return unneeded;
    }

    internal static BasisPackageEntry? ToEntry(BpmManifestPackage package, BpmLockPackage? locked)
    {
        var wanted = BpmVersion.Parse(package.Version);
        var pinned = locked is null ? null : BpmVersion.Parse(locked.Version);
        if (wanted.Kind is BpmVersionKind.Checkout or BpmVersionKind.Registry && pinned is { Kind: BpmVersionKind.Git })
        {
            wanted = pinned;
        }
        if (wanted.Kind != BpmVersionKind.Git || string.IsNullOrWhiteSpace(wanted.Url)) return null;
        var commit = pinned is { Kind: BpmVersionKind.Git } && BpmVersion.IsCommitHash(pinned.Ref) ? pinned.Ref : null;
        return new BasisPackageEntry
        {
            Version = locked?.PackageVersion,
            Url = wanted.Url,
            Ref = wanted.Ref,
            Path = wanted.SubPath,
            Commit = commit,
            ForkOf = Blank(package.ForkOf) ?? Blank(locked?.ForkOf),
            Extra = package.Extra,
        };
    }

    public static BasisPackageEntry EntryFor(BasisDevUpstream upstream, string? packageRoot) => new()
    {
        Version = ReadVersion(packageRoot),
        Url = upstream.Url,
        Ref = string.IsNullOrWhiteSpace(upstream.Ref) ? null : upstream.Ref,
        Path = string.IsNullOrWhiteSpace(upstream.Path) ? null : upstream.Path,
        Commit = string.IsNullOrWhiteSpace(upstream.Commit) ? null : upstream.Commit,
        ForkOf = string.IsNullOrWhiteSpace(upstream.ForkOf) ? null : upstream.ForkOf,
    };

    public static BasisDevSidecar? SidecarFor(string packageId, BasisPackageEntry entry) => SidecarFor((string?)null, packageId, entry);

    public static BasisDevSidecar? SidecarFor(string? projectPath, string packageId, BasisPackageEntry entry)
    {
        if (!BasisDevStore.IsValidId(packageId) || string.IsNullOrWhiteSpace(entry.Url) || !GitUrlPolicy.IsSafeRef(entry.Ref) || !GitUrlPolicy.IsSafeSubPath(entry.Path)) return null;
        var upstream = new BasisDevUpstream { Url = entry.Url.Trim(), Ref = entry.Ref, Path = entry.Path, Commit = entry.Commit, ForkOf = string.IsNullOrWhiteSpace(entry.ForkOf) ? null : entry.ForkOf.Trim() };
        string folder, mounted;
        if (projectPath is null)
        {
            folder = BasisDevStore.FolderName + "/" + packageId;
            mounted = "file:../" + folder + (string.IsNullOrEmpty(entry.Path) ? "" : "/" + entry.Path);
        }
        else
        {
            var clone = BasisDevStore.CloneFolder(projectPath, packageId);
            folder = BasisDevStore.RelativeFolder(projectPath, clone);
            mounted = BasisDevStore.ManifestLine(projectPath, string.IsNullOrEmpty(entry.Path) ? clone : Path.Combine(clone, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
        }
        return new BasisDevSidecar
        {
            Package = packageId,
            Folder = folder,
            Upstream = upstream,
            Manifest = new BasisDevManifestLine { Original = upstream.ManifestUrl, Mounted = mounted },
        };
    }

    public static BasisDevSidecar? SidecarFor(string projectPath, string packageId) =>
        Find(projectPath, packageId) is { } entry ? SidecarFor(projectPath, packageId, entry) : null;

    public static BasisDevSidecar? SidecarFor(ProjectLayout layout, string packageId) =>
        Find(layout, packageId) is { } entry ? SidecarFor(layout, packageId, entry) : null;

    public static BasisDevSidecar? SidecarFor(ProjectLayout layout, string packageId, BasisPackageEntry entry)
    {
        if (!BasisDevStore.IsValidId(packageId) || string.IsNullOrWhiteSpace(entry.Url) || !GitUrlPolicy.IsSafeRef(entry.Ref) || !GitUrlPolicy.IsSafeSubPath(entry.Path)) return null;
        var upstream = new BasisDevUpstream { Url = entry.Url.Trim(), Ref = entry.Ref, Path = entry.Path, Commit = entry.Commit, ForkOf = string.IsNullOrWhiteSpace(entry.ForkOf) ? null : entry.ForkOf.Trim() };
        var clone = BasisDevStore.CloneFolder(layout, packageId);
        var folder = Path.GetRelativePath(layout.Root, clone).Replace('\\', '/');
        var mounted = BasisDevStore.ManifestLine(layout, string.IsNullOrEmpty(entry.Path) ? clone : Path.Combine(clone, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
        return new BasisDevSidecar { Package = packageId, Folder = folder, Upstream = upstream,
            Manifest = new BasisDevManifestLine { Original = upstream.ManifestUrl, Mounted = mounted } };
    }

    public static IReadOnlyList<BasisDevSidecar> Sidecars(string projectPath) =>
        Read(projectPath).Select(p => SidecarFor(projectPath, p.Key, p.Value)).OfType<BasisDevSidecar>().ToList();

    public static IReadOnlyList<BasisDevSidecar> Sidecars(ProjectLayout layout) =>
        Read(layout).Select(p => SidecarFor(layout, p.Key, p.Value)).OfType<BasisDevSidecar>().ToList();

    public static string? ReadVersion(string? packageRoot)
    {
        if (string.IsNullOrEmpty(packageRoot)) return null;
        try
        {
            var path = Path.Combine(packageRoot, "package.json");
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path), PackageJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
                && version.GetString() is { Length: > 0 } text ? text : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? Key<T>(Dictionary<string, T> map, string packageId) =>
        map.Keys.FirstOrDefault(k => string.Equals(k, packageId, StringComparison.OrdinalIgnoreCase));

    private static T? Find<T>(Dictionary<string, T> map, string packageId) where T : class => Key(map, packageId) is { } key ? map[key] : null;

    private static bool Remove<T>(Dictionary<string, T> map, string packageId) => Key(map, packageId) is { } key && map.Remove(key);

    private static bool Exists(ProjectLayout layout) => File.Exists(FilePath(layout.Root)) || File.Exists(BpmStore.LegacyPath(layout));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
