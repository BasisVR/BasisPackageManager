using BasisPM.Core.Models;
using BasisPM.Core.Services;
using BasisPM.Core.Tests.TestSupport;
using Xunit;

namespace BasisPM.Core.Tests;

public sealed class PackageBatchPlanTests
{
    private static readonly CatalogService Catalogs = new();

    private static Catalog Build(params (string Id, string Version, (string, string)[]? Deps)[] entries)
    {
        var catalog = new Catalog { Name = "test" };
        foreach (var (id, version, deps) in entries)
        {
            if (!catalog.Packages.TryGetValue(id, out var package))
            {
                catalog.Packages[id] = package = new CatalogPackage();
            }
            package.Versions[version] = new CatalogPackageVersion
            {
                Name = id,
                DisplayName = id.ToUpperInvariant(),
                Version = version,
                Url = $"https://github.com/x/{id}.git",
                Dependencies = deps?.ToDictionary(d => d.Item1, d => d.Item2),
            };
        }
        return catalog;
    }

    private static PackageListEntry[] List(params string[] ids) => ids.Select(id => new PackageListEntry { Id = id }).ToArray();

    [Fact]
    public void Dependencies_come_first_and_each_package_is_planned_once()
    {
        var catalog = Build(("com.app", "1.0.0", new[] { ("com.core", "^1.0.0") }), ("com.tool", "1.0.0", new[] { ("com.core", "^1.0.0") }), ("com.core", "1.0.0", null));

        var plan = PackageBatchInstaller.Plan(catalog, Catalogs, List("com.app", "com.tool", "com.app"), new PackageManifest(), _ => false);

        Assert.Equal(new[] { "com.core", "com.app", "com.tool" }, plan.Install.Select(p => p.Id));
        var core = plan.Install[0];
        Assert.False(core.Direct);
        Assert.Equal(new[] { "com.app", "com.tool" }, core.NeededBy);
        Assert.True(plan.Install[1].Direct);
        Assert.Empty(plan.Skipped);
    }

    [Fact]
    public void A_listed_dependency_stays_direct_and_present_ones_are_left_out()
    {
        var catalog = Build(("com.app", "1.0.0", new[] { ("com.core", "^1.0.0"), ("com.here", "^1.0.0") }), ("com.core", "1.0.0", null), ("com.here", "1.0.0", null), ("com.done", "1.0.0", null));

        var plan = PackageBatchInstaller.Plan(catalog, Catalogs, List("com.app", "com.core", "com.done"), new PackageManifest(), id => id is "com.here" or "com.done");

        Assert.Equal(new[] { "com.core", "com.app" }, plan.Install.Select(p => p.Id));
        Assert.All(plan.Install, p => Assert.True(p.Direct));
        Assert.Equal(new[] { "com.done" }, plan.Present);
        Assert.Contains(("com.here", "com.app"), plan.PresentDependencies);
        Assert.Contains(("com.core", "com.app"), plan.PresentDependencies);
    }

    [Fact]
    public void An_advised_dependency_refuses_the_package_that_needs_it_but_not_the_others()
    {
        var catalog = Build(("com.app", "1.0.0", new[] { ("com.bad", "^1.0.0") }), ("com.bad", "1.0.0", null), ("com.ok", "1.0.0", null));

        var plan = PackageBatchInstaller.Plan(catalog, Catalogs, List("com.app", "com.ok"), new PackageManifest(), _ => false, (id, _) => id == "com.bad");

        Assert.Equal(new[] { "com.ok" }, plan.Install.Select(p => p.Id));
        var skip = Assert.Single(plan.Skipped);
        Assert.Equal(("com.app", PlanSkipReason.NeedsAdvised, "com.bad"), (skip.Id, skip.Reason, skip.AdvisedId));
    }

    [Fact]
    public void Unlisted_entries_need_a_safe_git_url()
    {
        var plan = PackageBatchInstaller.Plan(new Catalog { Name = "test" }, Catalogs, new[]
        {
            new PackageListEntry { Id = "com.git", Name = "Git", GitUrl = "https://github.com/o/git.git#v1" },
            new PackageListEntry { Id = "com.none", Version = "1.0.0" },
        }, new PackageManifest(), _ => false);

        var only = Assert.Single(plan.Install);
        Assert.Equal(("com.git", "Git", "https://github.com/o/git.git#v1", true), (only.Id, only.Label, only.GitUrl, only.Direct));
        Assert.Null(only.Entry);
        Assert.Equal(PlanSkipReason.NoGitUrl, Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public void A_conflict_with_the_projects_pinned_versions_skips_only_that_package()
    {
        var catalog = Build(("com.app", "1.0.0", new[] { ("com.core", "^1.0.0") }), ("com.core", "1.0.0", null), ("com.core", "2.0.0", null), ("com.ok", "1.0.0", null));
        var manifest = new PackageManifest();
        manifest.Dependencies["com.core"] = "^2.0.0";

        var plan = PackageBatchInstaller.Plan(catalog, Catalogs, List("com.app", "com.ok"), manifest, _ => false);

        Assert.Equal(new[] { "com.ok" }, plan.Install.Select(p => p.Id));
        Assert.Equal(("com.app", PlanSkipReason.Conflict), (plan.Skipped[0].Id, plan.Skipped[0].Reason));
    }
}

public sealed partial class BasisDevServiceTests
{
    private sealed class HostedRepositories : IDisposable
    {
        private readonly TempDir _temp = new("hosted");
        private readonly List<string> _names = new();
        private readonly Dictionary<string, string?> _previous = new();
        private readonly List<(string Source, string Url)> _repos = new();

        public string Add(string id)
        {
            var source = _temp.CreateDir(id);
            GitSandbox.Run(source, "init", "-q", "-b", "main");
            Project.WritePackage(source, id, "one");
            GitSandbox.Run(source, "add", "-A");
            GitSandbox.Run(source, "commit", "-q", "-m", "package");
            GitSandbox.Run(source, "tag", "v1");
            var url = $"https://github.com/basispm-tests/{id}-{Guid.NewGuid():N}.git";
            _repos.Add((source, url));
            Apply();
            return url + "#v1";
        }

        private void Apply()
        {
            Remember("GIT_CONFIG_COUNT");
            Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", _repos.Count.ToString());
            for (var i = 0; i < _repos.Count; i++)
            {
                Remember("GIT_CONFIG_KEY_" + i);
                Remember("GIT_CONFIG_VALUE_" + i);
                Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_" + i, "url." + _repos[i].Source.Replace('\\', '/') + ".insteadOf");
                Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_" + i, _repos[i].Url);
            }
        }

        private void Remember(string name)
        {
            if (!_previous.ContainsKey(name))
            {
                _previous[name] = Environment.GetEnvironmentVariable(name);
                _names.Add(name);
            }
        }

        public void Dispose()
        {
            foreach (var name in _names)
            {
                Environment.SetEnvironmentVariable(name, _previous[name]);
            }
            _temp.Dispose();
        }
    }

    [GitFact]
    public async Task A_batch_clones_side_by_side_and_writes_every_mount_in_one_manifest()
    {
        using var hosted = new HostedRepositories();
        using var p = new Project();
        var core = new BatchPackage { Id = "com.core", Label = "Core", GitUrl = hosted.Add("com.core") };
        core.NeededBy.Add("com.app");
        var app = new BatchPackage { Id = "com.app", Label = "App", GitUrl = hosted.Add("com.app"), Direct = true };
        var tool = new BatchPackage { Id = "com.tool", Label = "Tool", GitUrl = hosted.Add("com.tool"), Direct = true };
        var running = 0;
        var most = 0;
        Func<PackageReview, Task<bool>> review = async _ =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await Task.Delay(50);
            Interlocked.Decrement(ref running);
            return true;
        };
        foreach (var package in new[] { core, app, tool })
        {
            package.Review = review;
        }
        var phases = new List<(string, BatchPhase)>();

        var results = await new PackageBatchInstaller(p.Mounts).InstallAsync(p.Install, new[] { core, app, tool }, (package, phase) => phases.Add((package.Id, phase)));

        Assert.All(results, r => Assert.Equal(BatchOutcome.Added, r.Outcome));
        Assert.Equal(1, most);
        var manifest = p.Manifest();
        Assert.Equal("file:../.basisdev/com.core", manifest["com.core"]);
        Assert.Equal("file:../.basisdev/com.app", manifest["com.app"]);
        Assert.Equal("file:../.basisdev/com.tool", manifest["com.tool"]);
        Assert.Equal(3, p.Registry.ForInstall(p.Unity).Count);
        Assert.Equal(new[] { "com.app" }, BpmStore.ReadManifest(p.Unity).Packages["com.core"].NeededBy);
        Assert.Null(BpmStore.ReadManifest(p.Unity).Packages["com.app"].NeededBy);
        Assert.Equal(3, phases.Count(x => x.Item2 == BatchPhase.Applied));
        Assert.All(phases.Where(x => x.Item2 == BatchPhase.Fetched), f => Assert.True(phases.IndexOf(f) < phases.FindIndex(x => x.Item2 == BatchPhase.Applied)));
    }

    [GitFact]
    public async Task A_failed_or_declined_package_leaves_the_rest_of_the_batch_alone()
    {
        using var hosted = new HostedRepositories();
        using var p = new Project("{ \"com.keep\": \"1.0.0\" }");
        var good = new BatchPackage { Id = "com.good", Label = "Good", GitUrl = hosted.Add("com.good") };
        var missing = new BatchPackage { Id = "com.missing", Label = "Missing", GitUrl = "https://github.com/basispm-tests/missing-" + Guid.NewGuid().ToString("N") + ".git" };
        var declined = new BatchPackage { Id = "com.declined", Label = "Declined", GitUrl = hosted.Add("com.declined"), Review = _ => Task.FromResult(false) };
        var thrown = new BatchPackage { Id = "com.thrown", Label = "Thrown", GitUrl = hosted.Add("com.thrown"), Review = _ => throw new PackageDeclinedException() };
        var resolveFails = new BatchPackage { Id = "com.resolve", Label = "Resolve", ResolveUrlAsync = _ => throw new InvalidOperationException("no releases") };
        var noUrl = new BatchPackage { Id = "com.nourl", Label = "No URL" };

        var results = await new PackageBatchInstaller(p.Mounts, concurrency: 2).InstallAsync(p.Install, new[] { missing, good, declined, thrown, resolveFails, noUrl });

        var outcomes = results.ToDictionary(r => r.Package.Id, r => r.Outcome);
        Assert.Equal(BatchOutcome.Added, outcomes["com.good"]);
        Assert.Equal(BatchOutcome.Failed, outcomes["com.missing"]);
        Assert.Equal(BatchOutcome.Declined, outcomes["com.declined"]);
        Assert.Equal(BatchOutcome.Declined, outcomes["com.thrown"]);
        Assert.Equal(BatchOutcome.Failed, outcomes["com.resolve"]);
        Assert.Equal(BatchOutcome.Sequential, outcomes["com.nourl"]);
        var manifest = p.Manifest();
        Assert.Equal(new[] { "com.good", "com.keep" }, manifest.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("1.0.0", manifest["com.keep"]);
        Assert.False(Directory.Exists(p.Combine(".basisdev/com.declined")));
        Assert.False(Directory.Exists(p.Combine(".basisdev/com.thrown")));
        Assert.False(Directory.Exists(p.Combine(".basisdev/com.missing")));
    }

    [GitFact]
    public async Task Packages_the_caller_picks_are_handed_back_untouched()
    {
        using var hosted = new HostedRepositories();
        using var p = new Project();
        var url = hosted.Add("com.later");
        var later = new BatchPackage { Id = "com.later", Label = "Later", GitUrl = url };

        var results = await new PackageBatchInstaller(p.Mounts).InstallAsync(p.Install, new[] { later }, sequential: _ => true);

        Assert.Equal(BatchOutcome.Sequential, Assert.Single(results).Outcome);
        Assert.Empty(p.Manifest());
        Assert.False(Directory.Exists(p.Combine(".basisdev/com.later")));
    }
}
