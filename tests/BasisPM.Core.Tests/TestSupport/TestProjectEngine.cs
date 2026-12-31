using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.Core.Tests.TestSupport;

// A second engine used only in tests. In particular it has neither a Unity root
// nor a Packages/manifest.json file to fall back to.
internal sealed class TestProjectEngine : ProjectEngine, IProjectManifest, IProjectMounts
{
    private readonly bool _rootManifest;
    private readonly ProjectPackageRules _packageRules;
    private readonly Func<string, CancellationToken, Task>? _buildClient;
    private readonly string? _failMountPackage;

    public TestProjectEngine(bool rootManifest = false, bool supportsUnityPackageAuthoring = false, string basisProjectFolder = "", ProjectPackageRules? packageRules = null,
        Func<string, CancellationToken, Task>? buildClient = null, string? failMountPackage = null)
    {
        _rootManifest = rootManifest;
        _packageRules = packageRules ?? new TestRules();
        _buildClient = buildClient;
        _failMountPackage = failMountPackage;
        SupportsUnityPackageAuthoring = supportsUnityPackageAuthoring;
        Basis = new TestRepository(basisProjectFolder);
    }

    private sealed class TestLayout(string project) : ProjectLayout(project)
    {
        public override string WorkspaceName => "Sources";
        public override string Metadata => Path.Combine(Workspace, ".private");
        public override string PackagesRelative => "Source/Modules";
        public override bool CanBackUp => File.Exists(Path.Combine(Root, "test.project"));
        public override IReadOnlyList<string> BackupFolders => ["."];
        public override bool IncludeInBackup(FileSystemInfo entry) =>
            entry.Name != ".git" && !Platform.PathsEqual(entry.FullName, Metadata);
    }

    private sealed class TestRules : ProjectPackageRules
    {
        public override bool IsBuildFile(string path) => path.EndsWith("/requires.txt", StringComparison.Ordinal);

        public override void IndexBuildFiles(Dictionary<string, BpmPackageInfo> index, string packagesFolder,
            IReadOnlyDictionary<string, string> files, IReadOnlyCollection<string> folders)
        {
            foreach (var (path, text) in files)
            {
                var id = path.Split('/')[0];
                index[id] = index[id] with { AssemblyNeeds = new HashSet<string>(text.Split()) };
            }
        }
    }

    private sealed class TestCheckouts : ProjectCheckouts
    {
        public override GitSparseCheckout Selection(BpmCheckout checkout, IReadOnlyList<string> folders, bool primary) =>
            folders.Count == 0 ? GitSparseCheckout.Off : new(true, false, folders.Select(folder => $"/{folder}/**").ToArray());
    }

    private sealed record TestRepository(string NestedProjectFolder) : BasisRepository("test-source", null, "test.project", "Modules")
    {
        public override string ProjectFolder => NestedProjectFolder;
        public override async Task<string> UpstreamAsync(GitService git, string root, CancellationToken ct) =>
            await git.GetRemoteUrlAsync(root, ct: ct) ?? throw new InvalidOperationException("Missing test origin");

        public override string? ParseEditorVersion(string? text) => text?.Trim();
    }

    private sealed class TestSetup : ProjectSetup
    {
        public override async Task<BpmResult> CreateAsync(ProjectSeed seed, BpmManifest manifest, CancellationToken ct)
        {
            var marker = await seed.Git.ShowFileAsync(seed.Repository, seed.Commit, "test.project", ct);
            await File.WriteAllTextAsync(Path.Combine(seed.Layout.Root, "test.project"), marker, ct);
            return new(true, [], ["Created test project"]);
        }
    }

    public override BasisRepository Basis { get; }
    public override ProjectSetup Setup { get; } = new TestSetup();
    public override ProjectCheckouts Checkouts { get; } = new TestCheckouts();
    public override ProjectPackageRules PackageRules => _packageRules;
    public override string Name => "Test";
    public override Task BuildClientAsync(string project, CancellationToken ct) => _buildClient?.Invoke(project, ct) ?? Task.CompletedTask;
    public override bool SupportsUnityPackageAuthoring { get; }
    public override ProjectLayout Layout(string project) => new TestLayout(project);
    public override IProjectManifest Manifest => this;
    public override string ManifestRelativePath => _rootManifest ? "project.json" : "Source/project.json";
    public override bool IsRoot(string path) => File.Exists(Path.Combine(path, "test.project"));
    public override string ExplainMissingRoot(string path) => "Missing test.project";
    public override string ReadVersion(string path) => File.ReadAllText(Path.Combine(path, "test.project"));
    public override bool IsEditorOpen(string path) => File.Exists(Path.Combine(path, "open"));

    public override IProjectMounts Mounts => this;
    public bool CanMount(ProjectLayout layout) => true;
    public PackageManifest? ReadListedPackages(ProjectLayout layout) => null;

    public Task<BpmResult> ApplySelectionAsync(ProjectLayout layout, PackageManifest previous, PackageManifest proposed,
        BpmSettings? settings, CancellationToken ct)
    {
        Current = proposed;
        return Task.FromResult(new BpmResult(true, [], ["Mounted test project"]));
    }

    public Task<BpmResult> ApplyAsync(BpmMountPlan plan, CancellationToken ct)
    {
        if (_failMountPackage is { } rejected && plan.Lines.Any(line => string.Equals(line.Id, rejected, StringComparison.OrdinalIgnoreCase)))
            return Task.FromResult(new BpmResult(false, [new(BpmIssueLevel.Error, rejected, "Deliberate mount failure")], []));
        Current.Dependencies = plan.Lines.Where(m => m.Line != null).ToDictionary(m => m.Id, m => m.Line!);
        return Task.FromResult(new BpmResult(plan.Issues.Count == 0, plan.Issues, ["Mounted test project"]));
    }

    public IEnumerable<BpmIssue> Inspect(ProjectLayout layout, IReadOnlyList<BpmMountLine> mounts) =>
        mounts.Where(m => Current.Dependencies.GetValueOrDefault(m.Id) != m.Line)
            .Select(m => new BpmIssue(BpmIssueLevel.Warning, m.Id, "Test mount differs"));

    public IReadOnlyDictionary<string, string> ReadDependencies(string project) => Current.Dependencies;

    public PackageManifest Current { get; private set; } = new();

    public Task<PackageManifest> ReadAsync(string project, CancellationToken ct) => Task.FromResult(Current);

    public Task SaveAsync(string project, PackageManifest manifest, CancellationToken ct)
    {
        Current = manifest;
        return Task.CompletedTask;
    }
}
