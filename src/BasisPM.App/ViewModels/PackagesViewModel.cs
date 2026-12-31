using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using BasisPM.App.Localization;
using BasisPM.App.Services;
using BasisPM.App.Views;
using BasisPM.Core;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed partial class PackagesViewModel : ObservableObject
{
    private const string BuiltInSource = "built-in";
    private const string BasisLabsSource = "basis-labs";
    private readonly UserSettingsService _settingsService;
    private readonly CatalogService _catalogService;
    private readonly ProjectService _projectService;
    private readonly MountRegistry _mountRegistry;
    private readonly MountService _mountService;
    private readonly ContributeService _contributeService;
    private readonly CacheDriftService _driftService;
    private readonly GitHubAuthService _ghAuth;
    private readonly GitHubApiService _ghApi;
    private readonly GitService _gitService;
    private readonly GitHubService _githubService;
    private readonly VersionService _versionService;
    private readonly ReleasePackageService _releasePackages;
    private readonly ServerPackageService _serverPackages;
    private readonly PackageListService _packageListService;
    private readonly BasisUpdateService _basisUpdates;
    private readonly MainWindowViewModel _shell;
    private bool _validateAfterInstall;
    private bool _headlessValidation;

    private Catalog _catalog = new();
    internal Catalog Catalog => _catalog;
    private BasisInstall? _install;
    private string _filter = "";
    private string _githubInput = "";
    private bool _isBusy;
    private bool _showInstalledOnly;
    private string _selectedSource = "all";
    private string _selectedCategory = "all";
    private string _sortKey = "popular";
    private BasisInstall? _selectedInstall;
    private bool _syncingSelection;
    // Configured catalog sources, remembered so Refresh reloads exactly what's configured.
    private string? _officialCatalogUrl;
    private IReadOnlyList<string> _extraCatalogUrls = Array.Empty<string>();
    // Package ids that came only from an unofficial (extra) catalog — drives the "Unofficial" badge.
    private readonly HashSet<string> _unofficialIds = new(StringComparer.OrdinalIgnoreCase);
    // Package ids mounted locally for editing in the active project — present as a folder in Packages/
    // (or a "file:" manifest dep), not the registry git URL, so they read as "Locally mounted" rather
    // than "available to install".
    private readonly HashSet<string> _mountedIds = new(StringComparer.OrdinalIgnoreCase);
    // Packages that are part of the Basis checkout itself (Basis/Packages/<id>). They are already
    // available to Unity and must not be cloned or added to manifest.json a second time.
    private readonly Dictionary<string, LocalPackage> _embeddedPackages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _basisDependencies = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _basisEmbeddedFolders;
    private readonly Dictionary<string, LocalPackage> _shadowedMounts = new(StringComparer.OrdinalIgnoreCase);
    // Mount records for the active project (id → folder + original manifest value) so a package row
    // can Open folder / Swap back / Submit PR without re-reading the registry each time.
    private readonly Dictionary<string, MountRecord> _mounts = new(StringComparer.OrdinalIgnoreCase);
    // Packages BPM mounts from one of the project's checkouts (the Basis checkout of a BPM project): id -> folder.
    private readonly Dictionary<string, string> _checkoutFolders = new(StringComparer.OrdinalIgnoreCase);
    // Every package the Basis checkout of a BPM project has, mounted or not: these can be removed from and installed back into Packages/manifest.json.
    private readonly Dictionary<string, BpmCheckoutPackage> _checkoutPackages = new(StringComparer.OrdinalIgnoreCase);
    private BasisInstall? _checkoutPackagesFor;
    // Ids whose local working copy has uncommitted changes — a dirty mounted clone, or accidental
    // edits in Library/PackageCache (cache drift). Drives the amber "edited" row; filled in by a
    // background git pass so it stays out of the synchronous list build.
    private readonly HashSet<string> _mountEditedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _mountEditSummaries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheDrift> _drift = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _prRepoExists = new(StringComparer.OrdinalIgnoreCase);
    private Avalonia.Threading.DispatcherTimer? _editTimer;
    private bool _scanningEdits;
    private bool _scanningDrift;
    private bool _rescanEdits;
    private bool _rescanDrift;
    private bool _scanningBasisDependencies;
    private bool _rescanBasisDependencies;

    // Install queue: pressing Install enqueues a package and returns at once (so the button never greys
    // out and you can queue several), while one worker installs them in order — installs mutate the
    // shared manifest, so they must run serially. Ids track queued+installing for per-row state + dedupe.
    private readonly Queue<(CatalogPackageVersion Entry, BasisInstall Target)> _installQueue = new();
    private readonly HashSet<string> _queuedInstallIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _busyPackages = new(StringComparer.OrdinalIgnoreCase);
    private string? _installingId;
    private bool _installWorkerRunning;
    // Packages a package list or a dependency install will add but hasn't yet, keyed like the queue; their rows show Pending.
    private readonly HashSet<string> _pendingInstallIds = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<PackageRow> Available { get; } = new();
    public ObservableCollection<BasisInstall> InstallOptions { get; } = new();

    // Website-style filter facets: Source + Category dropdown options (each with a count) rebuilt
    // whenever the catalog loads; the sort dropdown mirrors the website's. Selections live in
    // _selectedSource / _selectedCategory / _sortKey and drive Refilter.
    public ObservableCollection<FacetChip> SourceFacets { get; } = new();
    public ObservableCollection<FacetChip> CategoryFacets { get; } = new();
    public bool HasCategoryFacets => CategoryFacets.Count > 1;
    // The ComboBox nulls its selection while BuildFacets swaps the options out; ignore those.
    private FacetChip? _selectedSourceFacet;
    public FacetChip? SelectedSourceFacet
    {
        get => _selectedSourceFacet;
        set { if (SetField(ref _selectedSourceFacet, value) && value is not null) SetSource(value.Key); }
    }
    private FacetChip? _selectedCategoryFacet;
    public FacetChip? SelectedCategoryFacet
    {
        get => _selectedCategoryFacet;
        set { if (SetField(ref _selectedCategoryFacet, value) && value is not null) SetCategory(value.Key); }
    }
    public IReadOnlyList<SortOption> SortOptions { get; private set; }
    private SortOption _selectedSort;
    public SortOption SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (value is null || !SetField(ref _selectedSort, value))
            {
                return;
            }
            _sortKey = value.Key;
            SetSortDescending(DefaultDescending(value.Key));
            Refilter();
            _ = PersistSortAsync();
        }
    }
    private bool _sortDescending = true;
    public bool SortDescending => _sortDescending;
    public string SortOrderLabel => L.Tr(_sortDescending ? "sort.order.descending" : "sort.order.ascending");
    private RelayCommand? _toggleSortOrderCommand;
    public RelayCommand ToggleSortOrderCommand => _toggleSortOrderCommand ??= new RelayCommand(ToggleSortOrder);

    private static bool DefaultDescending(string key) => key != "name";

    private void SetSortDescending(bool descending)
    {
        _sortDescending = descending;
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(SortOrderLabel));
    }

    private Task ToggleSortOrder()
    {
        SetSortDescending(!_sortDescending);
        Refilter();
        return PersistSortAsync();
    }

    /// <summary>Restores the saved sort without saving it again.</summary>
    public void SetInitialSort(string? key, bool? descending)
    {
        _selectedSort = SortOptions.FirstOrDefault(o => o.Key == key) ?? SortOptions[0];
        _sortKey = _selectedSort.Key;
        OnPropertyChanged(nameof(SelectedSort));
        SetSortDescending(descending ?? DefaultDescending(_sortKey));
        Refilter();
    }

    private async Task PersistSortAsync()
    {
        var key = _sortKey;
        var descending = _sortDescending;
        try
        {
            await _settingsService.UpdateAsync(s =>
            {
                s.PackageSort = key;
                s.PackageSortDescending = descending;
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Saving the package sort order", ex);
        }
    }

    public string Filter { get => _filter; set { if (SetField(ref _filter, value)) Refilter(); } }
    public string GitHubInput { get => _githubInput; set => SetField(ref _githubInput, value); }
    public bool IsBusy { get => _isBusy; set => SetField(ref _isBusy, value); }

    // ===== Install-queue indicator (drives the bottom-right download card in MainWindow) =====
    private bool _isInstalling;
    public bool IsInstalling { get => _isInstalling; private set => SetField(ref _isInstalling, value); }
    private string _installProgressText = "";
    public string InstallProgressText { get => _installProgressText; private set => SetField(ref _installProgressText, value); }
    private string _installProject = "";
    public string InstallProject { get => _installProject; private set { if (SetField(ref _installProject, value)) OnPropertyChanged(nameof(HasInstallProject)); } }
    public bool HasInstallProject => !string.IsNullOrWhiteSpace(_installProject);
    private string _installProgressDetail = "";
    public string InstallProgressDetail { get => _installProgressDetail; private set { if (SetField(ref _installProgressDetail, value)) OnPropertyChanged(nameof(HasInstallProgressDetail)); } }
    public bool HasInstallProgressDetail => !string.IsNullOrWhiteSpace(_installProgressDetail);
    private double _installProgress;
    public double InstallProgress { get => _installProgress; private set => SetField(ref _installProgress, value); }
    private bool _installProgressIndeterminate = true;
    public bool InstallProgressIndeterminate { get => _installProgressIndeterminate; private set => SetField(ref _installProgressIndeterminate, value); }
    private int _installQueueRemaining;
    public int InstallQueueRemaining
    {
        get => _installQueueRemaining;
        private set { if (SetField(ref _installQueueRemaining, value)) { OnPropertyChanged(nameof(HasInstallQueue)); OnPropertyChanged(nameof(InstallQueueLabel)); } }
    }
    public bool HasInstallQueue => _installQueueRemaining > 0;
    public string InstallQueueLabel => L.Tr("packages.install.queued", _installQueueRemaining);
    public bool ShowInstalledOnly
    {
        get => _showInstalledOnly;
        set
        {
            if (!SetField(ref _showInstalledOnly, value)) return;
            OnPropertyChanged(nameof(ListHeaderLabel));
            OnPropertyChanged(nameof(ShowInstalledEmptyHint));
            Refilter();
        }
    }
    public string ListHeaderLabel => _showInstalledOnly ? L.Tr("packages.header.installed") : _install is null ? L.Tr("packages.header.available") : L.Tr("packages.header.packagesFor", _install.DisplayName);
    public bool ShowInstalledEmptyHint => _showInstalledOnly && Available.Count == 0;

    public BasisInstall? SelectedInstall
    {
        get => _selectedInstall;
        set
        {
            if (!SetField(ref _selectedInstall, value)) return;
            // Picking a project from the dropdown makes it the working context.
            if (!_syncingSelection && value is not null &&
                !string.Equals(value.RepoRoot, _install?.RepoRoot, StringComparison.OrdinalIgnoreCase))
                _shell.InstallsVM.ActivateInstall(value);
        }
    }

    public string InstallName => _install?.DisplayName ?? L.Tr("packages.empty.noInstallSelected");
    public bool HasInstall => _install is not null && _install.HasProject;
    public bool CanAuthorUnityPackages => _install?.Engine.SupportsUnityPackageAuthoring == true;
    public bool HasInstalls => InstallOptions.Count > 0;
    private RelayCommand? _openInUnityCommand;
    public RelayCommand OpenInUnityCommand => _openInUnityCommand ??= new RelayCommand(() => _install is null ? Task.CompletedTask : _shell.OpenProjectInUnityAsync(_install));

    // The package whose detail panel is open (null = closed). Clicking a row opens it.
    private PackageRow? _selectedPackage;
    public PackageRow? SelectedPackage
    {
        get => _selectedPackage;
        private set
        {
            if (!SetField(ref _selectedPackage, value)) return;
            OnPropertyChanged(nameof(ShowDetail));
            if (value is not null) _ = CheckPrRepoAsync(value);
            if (value is not null) _ = CheckPublishAsync(value);
        }
    }
    public bool ShowDetail => _selectedPackage is not null;
    public void OpenDetail(PackageRow row) => SelectedPackage = row;

    public RelayCommand<CatalogPackageVersion> InstallCommand { get; }
    public RelayCommand<CatalogPackageVersion> RemoveCommand { get; }
    public RelayCommand UpdateAllCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand AddFromGitHubCommand { get; }
    public RelayCommand CreatePackageListCommand { get; }
    public RelayCommand InstallPackageListFromRegistryCommand { get; }
    public RelayCommand InstallPackageListFromFileCommand { get; }
    public RelayCommand<CatalogPackageVersion> ChooseVersionCommand { get; }
    public RelayCommand<string> OpenLinkCommand { get; }
    public RelayCommand CloseDetailCommand { get; }
    // Mount workflow (formerly the Develop tab): act on a package straight from its row/detail.
    public RelayCommand<PackageRow> MountCommand { get; }
    public RelayCommand<PackageRow> SubmitPrCommand { get; }
    public RelayCommand<PackageRow> OpenFolderCommand { get; }
    public RelayCommand<PackageRow> ReviewDriftCommand { get; }
    public RelayCommand InstallGitCommand { get; }

    public PackagesViewModel(UserSettingsService settingsService, CatalogService catalogService, ProjectService projectService,
        MountRegistry mountRegistry, MountService mountService, ContributeService contributeService, CacheDriftService driftService,
        GitHubAuthService ghAuth, GitHubApiService ghApi, GitService gitService, BasisUpdateService basisUpdates, MainWindowViewModel shell)
    {
        _settingsService = settingsService;
        _catalogService = catalogService;
        _projectService = projectService;
        _mountRegistry = mountRegistry;
        _mountService = mountService;
        _contributeService = contributeService;
        _driftService = driftService;
        _ghAuth = ghAuth;
        _ghApi = ghApi;
        _gitService = gitService;
        _githubService = new GitHubService();
        _versionService = new VersionService();
        _releasePackages = new ReleasePackageService(ghApi);
        _serverPackages = new ServerPackageService(gitService);
        _packageListService = new PackageListService();
        _basisUpdates = basisUpdates;
        _shell = shell;

        InstallCommand = new RelayCommand<CatalogPackageVersion>(EnqueueInstall);
        RemoveCommand = new RelayCommand<CatalogPackageVersion>(RemoveAvailable);
        UpdateAllCommand = new RelayCommand(UpdateAll);
        RefreshCommand = new RelayCommand(RefreshAsync);
        AddFromGitHubCommand = new RelayCommand(AddFromGitHubAsync);
        CreatePackageListCommand = new RelayCommand(CreatePackageListAsync);
        InstallPackageListFromRegistryCommand = new RelayCommand(InstallPackageListFromRegistryAsync);
        InstallPackageListFromFileCommand = new RelayCommand(InstallPackageListFromFileAsync);
        ChooseVersionCommand = new RelayCommand<CatalogPackageVersion>(ChooseVersionAsync);
        SortOptions = BuildSortOptions();
        _selectedSort = SortOptions[0];
        Localizer.Instance.LanguageChanged += _ => ApplyLanguage();
        OpenLinkCommand = new RelayCommand<string>(url => { if (!string.IsNullOrWhiteSpace(url)) ExternalLink.Open(url!); });
        CloseDetailCommand = new RelayCommand(() => SelectedPackage = null);
        MountCommand = new RelayCommand<PackageRow>(Mount);
        SubmitPrCommand = new RelayCommand<PackageRow>(SubmitPrAsync);
        OpenFolderCommand = new RelayCommand<PackageRow>(OpenMountFolder);
        ReviewDriftCommand = new RelayCommand<PackageRow>(ReviewDriftAsync);
        InstallGitCommand = new RelayCommand(() => ExternalLink.Open(GitService.InstallPage(Platform.Current)));
    }

    private static List<SortOption> BuildSortOptions() => new()
    {
        new("popular", L.Tr("packages.sort.popular")),
        new("stars",   L.Tr("packages.sort.stars")),
        new("forks",   L.Tr("packages.sort.forks")),
        new("updated", L.Tr("packages.sort.updated")),
        new("name",    L.Tr("packages.sort.name")),
    };

    private void ApplyLanguage()
    {
        var sortKey = _selectedSort.Key;
        SortOptions = BuildSortOptions();
        OnPropertyChanged(nameof(SortOptions));
        _selectedSort = SortOptions.FirstOrDefault(o => o.Key == sortKey) ?? SortOptions[0];
        OnPropertyChanged(nameof(SelectedSort));
        OnPropertyChanged(nameof(SortOrderLabel));
        OnPropertyChanged(nameof(ListHeaderLabel));
        OnPropertyChanged(nameof(InstallQueueLabel));
        OnPropertyChanged(nameof(InstallName));
        BuildFacets();
        Refilter();
    }

    public bool ValidateAfterInstall
    {
        get => _validateAfterInstall;
        set
        {
            if (!SetField(ref _validateAfterInstall, value))
            {
                return;
            }
            _ = PersistValidationAsync();
        }
    }

    public bool HeadlessValidation
    {
        get => _headlessValidation;
        set
        {
            if (!SetField(ref _headlessValidation, value))
            {
                return;
            }
            _ = PersistValidationAsync();
        }
    }

    public void SetInitialValidation(bool validate, bool headless)
    {
        _validateAfterInstall = validate;
        _headlessValidation = headless;
        OnPropertyChanged(nameof(ValidateAfterInstall));
        OnPropertyChanged(nameof(HeadlessValidation));
    }

    private async Task PersistValidationAsync()
    {
        try
        {
            var settings = await _settingsService.LoadAsync();
            settings.ValidateAfterInstall = _validateAfterInstall;
            settings.HeadlessValidation = _headlessValidation;
            await _settingsService.SaveAsync(settings);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Saving the validation preferences", ex);
        }
    }

    public void SetActiveInstall(BasisInstall install)
    {
        if (_install is null || !Platform.PathsEqual(_install.ProjectPath, install.ProjectPath)) ClearProjectScanState();
        _install = install;
        _syncingSelection = true;
        _selectedInstall = InstallOptions.FirstOrDefault(i => string.Equals(i.RepoRoot, install.RepoRoot, StringComparison.OrdinalIgnoreCase)) ?? install;
        OnPropertyChanged(nameof(SelectedInstall));
        _syncingSelection = false;
        OnPropertyChanged(nameof(InstallName));
        OnPropertyChanged(nameof(ListHeaderLabel));
        OnPropertyChanged(nameof(HasInstall));
        OnPropertyChanged(nameof(CanAuthorUnityPackages));
        RefreshInstalled();
    }

    public void ClearActiveInstall()
    {
        ClearProjectScanState();
        _install = null;
        _syncingSelection = true;
        _selectedInstall = null;
        OnPropertyChanged(nameof(SelectedInstall));
        _syncingSelection = false;
        OnPropertyChanged(nameof(InstallName));
        OnPropertyChanged(nameof(ListHeaderLabel));
        OnPropertyChanged(nameof(HasInstall));
        OnPropertyChanged(nameof(CanAuthorUnityPackages));
        RefreshInstalled();
    }

    private void ClearProjectScanState()
    {
        _mountEditedIds.Clear();
        _mountEditSummaries.Clear();
        _drift.Clear();
        _basisDependencies.Clear();
        _basisEmbeddedFolders = null;
        ClearBasisDevState();
    }

    /// <summary>Projects listed in the Packages project selector; keeps the current pick if still present.</summary>
    public void SetInstallOptions(IReadOnlyList<BasisInstall> installs)
    {
        _syncingSelection = true;
        InstallOptions.Clear();
        foreach (var i in installs) InstallOptions.Add(i);
        _selectedInstall = _install is null
            ? null
            : InstallOptions.FirstOrDefault(i => string.Equals(i.RepoRoot, _install.RepoRoot, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(SelectedInstall));
        OnPropertyChanged(nameof(HasInstalls));
        _syncingSelection = false;
    }

    public Task LoadCatalogAsync(string? officialUrl, IReadOnlyList<string>? extraUrls = null)
    {
        _officialCatalogUrl = officialUrl;
        _extraCatalogUrls = extraUrls ?? Array.Empty<string>();
        return ReloadCatalogAsync();
    }

    /// <summary>Reloads the official Basis catalog plus any configured unofficial extras, merged into
    /// one list. The official catalog always wins a package-id conflict; extras contribute only ids it
    /// doesn't already define, tracked in <see cref="_unofficialIds"/> so they can be badged.</summary>
    private bool _hasRegistryPackageLists;
    private int _packageListsCheck;
    public bool HasRegistryPackageLists { get => _hasRegistryPackageLists; private set => SetField(ref _hasRegistryPackageLists, value); }

    private async Task CheckRegistryPackageListsAsync()
    {
        var check = ++_packageListsCheck;
        var lists = await _packageListService.TryLoadAsync(_officialCatalogUrl);
        if (check == _packageListsCheck) HasRegistryPackageLists = lists is { Count: > 0 };
    }

    private async Task ReloadCatalogAsync()
    {
        _ = CheckRegistryPackageListsAsync();
        IsBusy = true;
        try
        {
            var official = string.IsNullOrWhiteSpace(_officialCatalogUrl) ? CatalogService.DefaultCatalogUrl : _officialCatalogUrl;
            var live = await _catalogService.TryLoadAsync(official);
            if (live is null) _shell.SetStatus(L.Tr("packages.status.catalogOffline", official), StatusKind.Error, null, ReloadCatalogAsync, "catalog");
            else _shell.ClearFailure("catalog");
            var merged = live ?? CatalogService.LoadEmbedded();
            _unofficialIds.Clear();
            foreach (var extraUrl in _extraCatalogUrls)
            {
                var extra = await _catalogService.TryLoadAsync(extraUrl?.Trim() ?? "");
                if (extra is null) continue;
                foreach (var kv in extra.Packages)
                {
                    if (merged.Packages.ContainsKey(kv.Key)) continue; // official / earlier extra wins
                    merged.Packages[kv.Key] = kv.Value;
                    _unofficialIds.Add(kv.Key);
                }
            }
            _catalog = merged;
            BuildFacets();
            Refilter();
            _ = LoadAdvisoriesAsync(official);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Loading the package catalog", ex);
            _shell.SetStatus(L.Tr("packages.status.catalogLoadFailed", ex.Message), StatusKind.Error, null, ReloadCatalogAsync, "catalog");
        }
        finally { IsBusy = false; }
    }

    private async Task RefreshAsync()
    {
        _prRepoExists.Clear();
        ForgetUpdateChecks();
        await ReloadCatalogAsync();
        if (_install is not null && _install.HasProject)
        {
            try
            {
                var reloaded = await _projectService.LoadAsync(_install.Engine, _install.ProjectPath);
                _install.Manifest = reloaded.Manifest;
            }
            catch (Exception ex) { DiagnosticLog.Write("Reloading project metadata after removing a package", ex); }
            RefreshInstalled();
        }
    }

    private void Refilter()
    {
        Available.Clear();
        var f = _filter?.Trim() ?? "";

        // Catalog packages get the full website-style treatment: search across name/id/description/
        // author/tags, the Source and Category facets, then the chosen sort (mirrors PackageStore.Query).
        var catalog = _catalogService.AllLatest(_catalog).Where(v =>
            SearchMatches(v, f)
            && SourceMatches(v.Name, v.Source, v.Sources)
            && (_selectedCategory == "all" || string.Equals(v.Category, _selectedCategory, StringComparison.OrdinalIgnoreCase)));

        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in SortEntries(catalog, _sortKey, _sortDescending))
        {
            var installedVersion = _install?.Manifest.Dependencies.GetValueOrDefault(v.Name);
            _embeddedPackages.TryGetValue(v.Name, out var embedded);
            if (_showInstalledOnly && installedVersion is null && !_mountedIds.Contains(v.Name) && embedded is null) continue;
            _mounts.TryGetValue(v.Name, out var rec);
            var checkoutFolder = _checkoutFolders.GetValueOrDefault(v.Name);
            Available.Add(new PackageRow(v, installedVersion, _unofficialIds.Contains(v.Name),
                _mountedIds.Contains(v.Name) || checkoutFolder is not null, rec?.FolderPath ?? checkoutFolder, _mountEditedIds.Contains(v.Name), rec?.OriginalManifestValue,
                isEmbedded: embedded is not null, embeddedVersion: embedded?.Version, isIncluded: IsIncluded(v.Name), fromCheckout: checkoutFolder is not null,
                isBasisPackage: _checkoutPackages.ContainsKey(v.Name)));
            shown.Add(v.Name);
        }

        // Packages the catalog doesn't list but the project mounts, embeds or pulls straight from git still get
        // a row — so mounting, Open folder / Submit PR and the amber "edited" state work for
        // community git deps too, not just registry packages. (These ids are kept out of the Installed
        // expander in RefreshInstalled, so a package never shows in both places.)
        var local = new List<PackageRow>();
        foreach (var id in SyntheticRowIds())
        {
            if (shown.Contains(id) || _selectedCategory != "all" || !SourceMatches(id, null, null)) continue;
            var installedVersion = _install?.Manifest.Dependencies.GetValueOrDefault(id);
            _mounts.TryGetValue(id, out var rec2);
            _embeddedPackages.TryGetValue(id, out var embedded);
            _checkoutPackages.TryGetValue(id, out var fromBasis);
            var gitUrl = installedVersion is not null && UpmGitUrl.Parse(installedVersion) is not null
                ? installedVersion
                : rec2?.OriginalManifestValue;
            var entry = new CatalogPackageVersion
            {
                Name = id,
                DisplayName = embedded?.DisplayName ?? fromBasis?.DisplayName ?? id,
                Version = embedded?.Version is { Length: > 0 } version ? version : fromBasis?.Version is { Length: > 0 } basisVersion ? basisVersion : "local",
                Description = embedded?.Description ?? fromBasis?.Description ?? "",
                Url = gitUrl,
            };
            if (!SearchMatches(entry, f)) continue;
            var checkoutFolder2 = _checkoutFolders.GetValueOrDefault(id);
            local.Add(new PackageRow(entry, installedVersion, isUnofficial: false, isMounted: _mountedIds.Contains(id) || checkoutFolder2 is not null,
                mountFolder: rec2?.FolderPath ?? checkoutFolder2, mountedHasEdits: _mountEditedIds.Contains(id), mountOriginalValue: rec2?.OriginalManifestValue,
                isEmbedded: embedded is not null, embeddedVersion: embedded?.Version, isIncluded: IsIncluded(id), fromCheckout: checkoutFolder2 is not null,
                isBasisPackage: fromBasis is not null));
        }
        foreach (var row in local.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)) Available.Add(row);

        // Re-apply the drift flag (a separate, async signal) after the rows are rebuilt.
        foreach (var row in Available)
        {
            row.HasDrift = _drift.ContainsKey(row.Name);
            ApplyRowAdvisory(row);
            row.ApiUpgrade = row.IsMounted ? _apiUpgrades.GetValueOrDefault(row.Name) : null;
            if (row.IsMounted) row.MountedEditsSummary = _mountEditSummaries.GetValueOrDefault(row.Name);
        }
        // Re-apply queued/installing state so a rebuild mid-install keeps the row indicators.
        ApplyInstallQueueState();
        ApplyBasisDevState();
        ApplyCheckState();
        ApplyUpdateState();

        // Keep an open detail panel pointed at the refreshed row so its state stays current.
        if (_selectedPackage is not null)
        {
            SelectedPackage = Available.FirstOrDefault(r => string.Equals(r.Name, _selectedPackage.Name, StringComparison.Ordinal));
        }

        OnPropertyChanged(nameof(ShowInstalledEmptyHint));
    }

    // Ids that deserve an Available row despite not being in the catalog: every mounted package, every
    // package embedded in the project, plus any manifest dependency pulled straight from git (or a local
    // file:) — the community packages the former Develop tab let you mount.
    private void ReadCheckoutFolders(BasisInstall install)
    {
        try
        {
            var bpm = BpmStore.ReadManifest(install.Layout);
            foreach (var (id, package) in bpm.Packages)
            {
                if (!package.Version.StartsWith("checkout:", StringComparison.OrdinalIgnoreCase) || _mounts.ContainsKey(id)
                    || install.Manifest.Dependencies.GetValueOrDefault(id) is not { } line || !line.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                _checkoutFolders[id] = Path.GetFullPath(Path.Combine(install.Layout.Packages, line[5..]));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            DiagnosticLog.Write($"Reading the BPM packages of {install.ProjectPath}", ex);
        }
    }

    private IEnumerable<string> SyntheticRowIds()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in _checkoutFolders.Keys)
            if (!_catalog.Packages.ContainsKey(id) && seen.Add(id)) yield return id;
        foreach (var id in _checkoutPackages.Keys)
            if (!_catalog.Packages.ContainsKey(id) && seen.Add(id)) yield return id;
        foreach (var id in _mounts.Keys)
            if (!_catalog.Packages.ContainsKey(id) && seen.Add(id)) yield return id;
        foreach (var id in _embeddedPackages.Keys)
            if (!_catalog.Packages.ContainsKey(id) && seen.Add(id)) yield return id;
        if (_install is null || !_install.HasProject) yield break;
        foreach (var (id, val) in _install.Manifest.Dependencies)
            if (!_catalog.Packages.ContainsKey(id) && LooksMountable(val) && seen.Add(id)) yield return id;
    }

    // Rebuilds the Source + Category filter dropdowns from the whole catalog plus the project's own packages.
    // Counts are independent of the active search/sort (matching the website). Keeps the current selection
    // when that value still exists after a reload, otherwise falls back to "all".
    private void BuildFacets()
    {
        var entries = FacetEntries();
        BuildSourceFacets(entries);
        BuildCategoryFacets(entries);
        OnPropertyChanged(nameof(CanUpdateAll));
    }

    private List<(string Id, string? Source, IReadOnlyList<string>? Sources, string? Category)> FacetEntries() =>
        _catalogService.AllLatest(_catalog).Select(v => (v.Name, v.Source, (IReadOnlyList<string>?)v.Sources, v.Category))
            .Concat(SyntheticRowIds().Select(id => (id, (string?)null, (IReadOnlyList<string>?)null, (string?)null)))
            .ToList();

    private void BuildSourceFacets(List<(string Id, string? Source, IReadOnlyList<string>? Sources, string? Category)> entries)
    {
        SourceFacets.Clear();
        SourceFacets.Add(new FacetChip("source", "all", L.Tr("packages.source.all"), entries.Count(e => !IsBuiltIn(e.Id, e.Source))));
        foreach (var g in entries.SelectMany(e => EffectiveSources(e.Id, e.Source, e.Sources))
                             .GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
                             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            SourceFacets.Add(new FacetChip("source", g.Key, SourceLabel(g.Key), g.Count()));

        // A previously-selected facet may have vanished after a catalog reload — fall back to "all".
        if (!SourceFacets.Any(c => string.Equals(c.Key, _selectedSource, StringComparison.OrdinalIgnoreCase)))
            _selectedSource = "all";
        foreach (var c in SourceFacets) c.IsSelected = string.Equals(c.Key, _selectedSource, StringComparison.OrdinalIgnoreCase);

        // Point the dropdowns at the freshly-built option instances (set the fields directly:
        // going through the setters would re-run the filter for what is the same selection).
        _selectedSourceFacet = SourceFacets.First(c => c.IsSelected);
        OnPropertyChanged(nameof(SelectedSourceFacet));
    }

    private void BuildCategoryFacets(List<(string Id, string? Source, IReadOnlyList<string>? Sources, string? Category)> entries)
    {
        var scoped = entries.Where(e => SourceMatches(e.Id, e.Source, e.Sources)).ToList();
        CategoryFacets.Clear();
        CategoryFacets.Add(new FacetChip("category", "all", L.Tr("packages.category.all"), scoped.Count));
        foreach (var g in scoped.Where(e => !string.IsNullOrWhiteSpace(e.Category))
                             .GroupBy(e => e.Category!.Trim(), StringComparer.OrdinalIgnoreCase)
                             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            CategoryFacets.Add(new FacetChip("category", g.Key, g.Key, g.Count()));

        if (!CategoryFacets.Any(c => string.Equals(c.Key, _selectedCategory, StringComparison.OrdinalIgnoreCase)))
            _selectedCategory = "all";
        foreach (var c in CategoryFacets) c.IsSelected = string.Equals(c.Key, _selectedCategory, StringComparison.OrdinalIgnoreCase);
        _selectedCategoryFacet = CategoryFacets.First(c => c.IsSelected);
        OnPropertyChanged(nameof(SelectedCategoryFacet));
        OnPropertyChanged(nameof(HasCategoryFacets));
    }

    private void SetSource(string key)
    {
        if (string.Equals(_selectedSource, key, StringComparison.OrdinalIgnoreCase)) return;
        _selectedSource = key;
        foreach (var c in SourceFacets) c.IsSelected = string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase);
        BuildCategoryFacets(FacetEntries());
        Refilter();
    }

    private void SetCategory(string key)
    {
        if (string.Equals(_selectedCategory, key, StringComparison.OrdinalIgnoreCase)) return;
        _selectedCategory = key;
        foreach (var c in CategoryFacets) c.IsSelected = string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase);
        Refilter();
    }

    // Known provenance values get a friendly localized label; anything else shows as-is.
    internal static string SourceLabel(string source) => source.Trim().ToLowerInvariant() switch
    {
        "official" => L.Tr("packages.source.official"),
        "community" => L.Tr("packages.source.community"),
        "built-in" or "builtin" => L.Tr("packages.source.builtin"),
        BasisLabsSource => L.Tr("packages.source.basislabs"),
        _ => source.Trim(),
    };

    // Search parity with the website / server Query: name, id, description, author and tags.
    private static bool SearchMatches(CatalogPackageVersion v, string f)
    {
        if (f.Length == 0) return true;
        return v.DisplayName.Contains(f, StringComparison.OrdinalIgnoreCase)
            || v.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
            || (v.Description?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
            || (v.Author?.Name?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
            || (v.Tags?.Any(t => t.Contains(f, StringComparison.OrdinalIgnoreCase)) ?? false);
    }

    private static bool IsBuiltInSource(string? source) => source?.Trim().ToLowerInvariant() is BuiltInSource or "builtin";

    private static bool IsBasisLabsSource(string? source) => string.Equals(source?.Trim(), BasisLabsSource, StringComparison.OrdinalIgnoreCase);

    private bool IsBasisEmbedded(string id) =>
        (_embeddedPackages.TryGetValue(id, out var package) || _shadowedMounts.TryGetValue(id, out package))
        && (_basisEmbeddedFolders?.Contains(package.FolderName) ?? true);

    // A Basis Labs package only counts as shipped when this project really embeds it: an older Basis that still
    // carries it in its history must not hide it from the browser.
    private bool IsBuiltIn(string id, string? source) =>
        !_checkoutPackages.ContainsKey(id) && (IsBasisLabsSource(source)
            ? _embeddedPackages.ContainsKey(id)
            : IsBasisEmbedded(id) || _basisDependencies.Contains(id) || IsBuiltInSource(source));

    private bool IsIncluded(string id) =>
        !_checkoutPackages.ContainsKey(id) && (IsBasisEmbedded(id) || (_basisDependencies.Contains(id) && (_mounts.ContainsKey(id) || _install?.Manifest.Dependencies.ContainsKey(id) == true)));

    private bool IsCheckoutPackage(BasisInstall target, string id) =>
        target.TakesBasisFromBpm && ReferenceEquals(target, _checkoutPackagesFor) && _checkoutPackages.ContainsKey(id);

    private async Task ScanCheckoutPackagesAsync()
    {
        var install = _install;
        if (install is null || !install.TakesBasisFromBpm || !_gitService.IsAvailable)
        {
            return;
        }
        IReadOnlyList<BpmCheckoutPackage> packages;
        try
        {
            packages = await Task.Run(() => new BpmService(_gitService, _projectService).ListCheckoutPackagesAsync(install.ProjectPath));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Listing the Basis packages of {install.ProjectPath}", ex);
            return;
        }
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(install, _install))
            {
                return;
            }
            var same = ReferenceEquals(_checkoutPackagesFor, install) && _checkoutPackages.Count == packages.Count && packages.All(p => _checkoutPackages.ContainsKey(p.Id));
            _checkoutPackagesFor = install;
            if (same)
            {
                return;
            }
            _checkoutPackages.Clear();
            foreach (var package in packages)
            {
                _checkoutPackages[package.Id] = package;
            }
            BuildFacets();
            Refilter();
        });
    }

    /// <summary>Turns a Basis package on or off in bpm-manifest.json, then locks, restores (when turning on) and mounts, so its line in
    /// Packages/manifest.json is added or removed. Turning one off leaves its files in the checkout. Returns the first error, or null.</summary>
    private async Task<string?> SetCheckoutPackageAsync(BasisInstall target, string id, bool enabled)
    {
        var bpm = new BpmService(_gitService, _projectService) { PackageLists = RegistryPackageListsAsync, Catalogs = _ => CatalogForSetupAsync() };
        var path = target.ProjectPath;
        var catalog = await CatalogForSetupAsync();
        void Progress(string line) => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(line, StatusKind.Info, target.DisplayName));
        var steps = await Task.Run(async () =>
        {
            var results = new List<BpmResult>();
            BpmService.SetCheckoutPackageEnabled(_projectService.Layout(path), id, enabled);
            var locked = await bpm.ResolveAsync(path, catalog, false, Progress);
            results.Add(locked);
            if (!locked.Ok)
            {
                return results;
            }
            if (enabled)
            {
                var restored = await bpm.RestoreAsync(path, Progress);
                results.Add(restored);
                if (!restored.Ok)
                {
                    return results;
                }
            }
            results.Add(await bpm.MountAsync(path));
            return results;
        });
        await ReloadManifestAsync(target);
        return steps.SelectMany(s => s.Issues).FirstOrDefault(i => i.Level == BpmIssueLevel.Error)?.Message;
    }

    // Every source a package is listed under (a Basis team package can also be part of Basis Labs), or only its primary one.
    internal static IReadOnlyList<string> SourcesOf(string? source, IReadOnlyList<string>? sources)
    {
        var listed = (sources ?? Array.Empty<string>()).Select(s => s?.Trim() ?? "").Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (listed.Count > 0)
        {
            return listed;
        }
        return string.IsNullOrWhiteSpace(source) ? Array.Empty<string>() : new[] { source.Trim() };
    }

    // Whether a package is built in is still decided by its primary source; one that is counts only as built-in.
    private IReadOnlyList<string> EffectiveSources(string id, string? source, IReadOnlyList<string>? sources) =>
        IsBuiltIn(id, source) ? new[] { BuiltInSource } : SourcesOf(source, sources);

    private bool SourceMatches(string id, string? source, IReadOnlyList<string>? sources) => _selectedSource == "all"
        ? !IsBuiltIn(id, source)
        : EffectiveSources(id, source, sources).Contains(_selectedSource, StringComparer.OrdinalIgnoreCase);

    // Sort keys mirror PackageStore.Query: popular (stars, then forks), stars, forks, updated, name.
    // Packages without an update date go last in either direction.
    public static IEnumerable<CatalogPackageVersion> SortEntries(IEnumerable<CatalogPackageVersion> q, string sort, bool descending) => sort switch
    {
        "stars" => descending ? q.OrderByDescending(v => v.Stars) : q.OrderBy(v => v.Stars),
        "forks" => descending ? q.OrderByDescending(v => v.Forks) : q.OrderBy(v => v.Forks),
        "updated" => descending
            ? q.OrderBy(v => UpdatedAt(v) is null).ThenByDescending(UpdatedAt)
            : q.OrderBy(v => UpdatedAt(v) is null).ThenBy(UpdatedAt),
        "name" => descending
            ? q.OrderByDescending(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
            : q.OrderBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase),
        _ => descending
            ? q.OrderByDescending(v => v.Stars).ThenByDescending(v => v.Forks)
            : q.OrderBy(v => v.Stars).ThenBy(v => v.Forks),
    };

    private static DateTimeOffset? UpdatedAt(CatalogPackageVersion v) =>
        DateTimeOffset.TryParse(v.Updated, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private void RefreshInstalled()
    {
        _mountedIds.Clear();
        _mounts.Clear();
        _checkoutFolders.Clear();
        _embeddedPackages.Clear();
        _shadowedMounts.Clear();
        if (_install is null || !_install.HasProject) { RecomputeInstalledAdvisories(); BuildFacets(); Refilter(); OnPropertyChanged(nameof(GitMissing)); OnPropertyChanged(nameof(CanUpdateAll)); return; }

        // Packages mounted for editing are present as a local folder, not the registry git URL: a
        // mount clones into .basisdev/<id> and rewrites the manifest line to a "file:" dep (older
        // root-level mounts cloned into Packages/<id>/ have no manifest line at all). Track both from
        // the mount registry so they surface as mounted rows in the Available list.
        foreach (var rec in ActiveMounts(_install))
        {
            _mounts[rec.PackageId] = rec;
            _mountedIds.Add(rec.PackageId);
        }
        if (_install.TakesBasisFromBpm)
        {
            ReadCheckoutFolders(_install);
        }
        if (!ReferenceEquals(_checkoutPackagesFor, _install))
        {
            _checkoutPackages.Clear();
            _checkoutPackagesFor = null;
        }

        foreach (var package in _projectService.ListEmbeddedPackages(_install.ProjectPath))
            if (!_mounts.ContainsKey(package.Id)) _embeddedPackages[package.Id] = package;
            else if (!package.IsGitRepo) _shadowedMounts[package.Id] = package;

        _mountEditedIds.RemoveWhere(id => !_mountedIds.Contains(id));
        foreach (var id in _mountEditSummaries.Keys.Where(id => !_mountedIds.Contains(id)).ToList())
            _mountEditSummaries.Remove(id);

        RecomputeInstalledAdvisories();
        BuildFacets();
        Refilter();
        OnPropertyChanged(nameof(GitMissing));
        OnPropertyChanged(nameof(CanUpdateAll));
        StartEditScan();
        _ = ScanBasisDependenciesAsync();
        _ = ScanBasisDevAsync();
        _ = ScanCheckoutPackagesAsync();
        _ = RefreshCheckInfoAsync(_install);
        _ = CheckUpdatesAsync();
    }

    /// <summary>Vendor/owner from a reverse-DNS package id: com.unity.2d.sprite → "Unity".</summary>
    internal static string OwnerOf(string id)
    {
        var parts = (id ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries);
        var owner = parts.Length >= 2 ? parts[1] : parts.FirstOrDefault() ?? "";
        if (owner.Length == 0) return L.Tr("packages.filter.otherOwner");
        return char.ToUpperInvariant(owner[0]) + owner[1..];
    }

    /// <summary>
    /// Recursively adds the registry-catalog dependencies of <paramref name="requested"/> to the
    /// manifest as git deps, skipping anything already present. Dependencies not in the catalog
    /// (e.g. com.unity.*) are left for Unity's Package Manager to resolve. Returns the count added.
    /// </summary>
    private int AddCatalogDependencies(BasisInstall target, IEnumerable<(string Name, string Range)> requested)
    {
        var result = new DependencyResolver(_catalogService).Resolve(_catalog, requested);
        var added = 0;
        foreach (var (name, ver) in result.Resolved)
        {
            if (target.Manifest.Dependencies.ContainsKey(name) || IsPackagePresentInSource(target, name)) continue;
            if (AdvisoryService.Match(_advisories, name, ver.Url, null, unknownCommitMatches: false) is { Blocks: true }) continue;
            target.Manifest.Dependencies[name] = PackageTrust.PinnedUrl(ver) ?? ver.Version;
            added++;
        }
        return added;
    }

    // Writing a git URL over a mounted package's manifest line would contradict its working clone.
    private bool IsMountedIn(BasisInstall target, string id) =>
        _mountService.FindMount(target, id) is { } rec && Directory.Exists(rec.FolderPath);

    private MountRecord? WorkingCloneMount(BasisInstall target, string id) =>
        _mountService.FindMount(target, id) is { } rec && MountService.IsWorkingClone(rec.FolderPath) ? rec : null;

    private string? MountedPackageRoot(BasisInstall target, string id)
    {
        if (WorkingCloneMount(target, id) is not { } mount) return null;
        var root = !File.Exists(Path.Combine(mount.FolderPath, "package.json")) && UpmGitUrl.Parse(mount.OriginalManifestValue)?.Path is { Length: > 0 } sub
            ? Path.Combine(mount.FolderPath, sub)
            : mount.FolderPath;
        return File.Exists(Path.Combine(root, "package.json")) ? root : null;
    }

    private async Task<string?> SyncServerSideAsync(BasisInstall target, CatalogPackageVersion entry, string url)
    {
        if (!entry.Server || !ServerPackageService.SupportsPackages(target.RepoRoot)) return null;
        try
        {
            var mounted = MountedPackageRoot(target, entry.Name);
            ServerPackageResult result;
            if (_serverPackages.LoadManifest(target.RepoRoot).Dependencies.ContainsKey(entry.Name))
            {
                var linked = _serverPackages.LoadLinks(target.RepoRoot).ContainsKey(entry.Name);
                result = await _serverPackages.UpdateAsync(target.RepoRoot, entry.Name, linked ? null : UpmGitUrl.Parse(url)?.Ref);
            }
            else if (mounted is not null) result = await _serverPackages.InstallLinkedAsync(target.RepoRoot, url, mounted, entry.Name);
            else result = await _serverPackages.InstallAsync(target.RepoRoot, url, entry.Name,
                line => Avalonia.Threading.Dispatcher.UIThread.Post(() => ReportCloneProgress(line)));
            return result.Ok ? null : result.Message;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Installing the Basis Server side of {entry.Name}", ex);
            return ex.Message;
        }
    }

    private async Task<string?> RemoveServerSideAsync(BasisInstall target, string id, string? mountedRoot)
    {
        try
        {
            if (!ServerPackageService.HasServer(target.RepoRoot) || !_serverPackages.LoadManifest(target.RepoRoot).Dependencies.ContainsKey(id)) return null;
            var linkedToUnity = mountedRoot is not null && _serverPackages.LoadLinks(target.RepoRoot).TryGetValue(id, out var link) && Platform.PathsEqual(link, mountedRoot);
            var serverPackage = _catalogService.AllLatest(_catalog).Any(e => e.Server && string.Equals(e.Name, id, StringComparison.OrdinalIgnoreCase));
            if (!linkedToUnity && !serverPackage) return null;
            var result = await _serverPackages.RemoveAsync(target.RepoRoot, id);
            return result.Ok ? null : result.Message;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Removing the Basis Server side of {id}", ex);
            return ex.Message;
        }
    }

    private void ReportWithServerSide(string message, CatalogPackageVersion entry, BasisInstall target, string? serverProblem, Func<Task> retry)
    {
        var key = QueueKey(target, entry.Name);
        if (serverProblem is not null) SetStatus(L.Tr("packages.status.serverInstallFailed", serverProblem), StatusKind.Error, target.DisplayName, retry, key);
        else if (entry.Server && ServerPackageService.SupportsPackages(target.RepoRoot)) SetStatus(L.Tr("packages.status.serverInstalled", message), StatusKind.Success, target.DisplayName, key: key);
        else SetStatus(message, StatusKind.Success, target.DisplayName, key: key);
    }

    private async Task ReloadManifestAsync(BasisInstall target) =>
        target.Manifest = (await _projectService.LoadAsync(target.Engine, target.ProjectPath)).Manifest;

    private async Task ApplySelectionAsync(BasisInstall target)
    {
        var previous = await target.Engine.Manifest.ReadAsync(target.ProjectPath, CancellationToken.None);
        var result = await target.Engine.Mounts.ApplySelectionAsync(target.Layout, previous, target.Manifest,
            BpmStore.ReadManifest(target.Layout).Settings, CancellationToken.None);
        if (result.Ok) return;
        target.Manifest = previous;
        throw new InvalidOperationException(string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
    }

    private bool IsPackagePresentInSource(BasisInstall target, string id) =>
        IsMountedIn(target, id)
        || _projectService.ListEmbeddedPackages(target.ProjectPath)
            .Any(package => string.Equals(package.Id, id, StringComparison.OrdinalIgnoreCase));

    // A manifest value like "1.2.3" / "^1.0" is a version range; a git URL or "file:.." is not.
    private static bool IsSemverRange(string? range) =>
        !string.IsNullOrWhiteSpace(range) && SemVerRange.TryParse(range, out _);

    // Installs a package by cloning its repository into .basisdev/ as an editable working copy (a "mount"),
    // so the source lives in the project instead of being fetched read-only into Library/PackageCache.
    // Falls back to a plain git-URL manifest dependency when git isn't available or the clone can't run,
    // so install still works without git. Returns whether the package was cloned/mounted and the git URL it ended up on.
    private async Task<(bool Mounted, string Url)> CloneInstallAsync(BasisInstall target, string packageId, string gitUrl, bool orDefaultBranch = false,
        Func<PackageReview, Task<bool>>? review = null, bool reviewRequired = false)
    {
        // Updating / re-versioning a package that's already mounted: drop the existing working clone so
        // the fresh clone can take its place (UnmountAsync deletes the folder and its mount record). If
        // the folder can't be deleted — usually because Unity has it open — abort with that message
        // rather than cloning over a half-removed mount.
        if (_gitService.IsAvailable && WorkingCloneMount(target, packageId) is not null)
        {
            var (updated, updatedUrl) = await TryUpdateInPlaceAsync(target, packageId, gitUrl, orDefaultBranch, review);
            if (updated) return (await _mountService.ActivateCloneAsync(target, packageId), updatedUrl);
            if (WorkingCloneMount(target, packageId) is not null && !await ConfirmDiscardEditsAsync(target, packageId, packageId)) throw new ReviewDeclinedException();
        }
        if (WorkingCloneMount(target, packageId) is not null)
        {
            var swap = await _mountService.UnmountAsync(target, packageId, restoreManifest: true, restoreLine: gitUrl);
            if (!swap.Ok) throw new InvalidOperationException(swap.Error ?? L.Tr("develop.status.swapBackFailed"));
        }

        if (_gitService.IsAvailable && UpmGitUrl.Parse(gitUrl) is not null)
        {
            var result = await _mountService.MountAsync(target, packageId, gitUrl,
                line => Avalonia.Threading.Dispatcher.UIThread.Post(() => ReportCloneProgress(line)), orDefaultBranch: orDefaultBranch, review: review);
            if (result.Ok)
            {
                _mountEditedIds.Remove(packageId);
                _mountEditSummaries.Remove(packageId);
                return (true, result.ManifestValue ?? gitUrl);
            }
            if (result.Declined) throw new ReviewDeclinedException();
            if (result.NotAPackage) throw new NotAPackageException(result.Error ?? "");
            if (reviewRequired) throw new InvalidOperationException(result.Error ?? L.Tr("develop.status.mountFailed"));
        }
        else if (reviewRequired && !await ConfirmUncheckedAsync(packageId)) throw new ReviewDeclinedException();
        await ReloadManifestAsync(target);
        target.Manifest.Dependencies[packageId] = gitUrl;
        await ApplySelectionAsync(target);
        return (false, gitUrl);
    }

    private sealed class NotAPackageException(string message) : InvalidOperationException(message);

    // Re-cloning a mounted package (update / choose version / remove) deletes its working clone. When that
    // clone has uncommitted edits, confirm before discarding them.
    private async Task<bool> ConfirmDiscardEditsAsync(BasisInstall target, string packageId, string displayName)
    {
        if (WorkingCloneMount(target, packageId) is not { } mount) return true;
        var hasLocalWork = true;
        try
        {
            var status = await _gitService.GetStatusAsync(mount.FolderPath);
            hasLocalWork = status.ChangeCount > 0
                || (status.Upstream.HasUpstream ? status.Upstream.Ahead > 0 : status.Branch is not ("HEAD" or "unknown"));
        }
        catch (Exception ex) { DiagnosticLog.Write($"Checking {mount.FolderPath} for local edits", ex); }
        if (!hasLocalWork) return true;
        return await Dialogs.ConfirmAsync(L.Tr("packages.dialog.discardEditsTitle"),
            L.Tr("packages.dialog.discardEditsBody", displayName));
    }

    // Queues a package for install and starts the worker; returns immediately so the Install button
    // never greys out and several packages can be queued in a row.
    private void EnqueueInstall(CatalogPackageVersion? entry)
    {
        if (entry is null) return;
        if (_install is null || !_install.HasProject)
        {
            SetStatus(L.Tr("packages.status.chooseProject"), StatusKind.Error);
            return;
        }
        Enqueue(entry, _install);
    }

    private void Enqueue(CatalogPackageVersion entry, BasisInstall target)
    {
        var key = QueueKey(target, entry.Name);
        if (_busyPackages.ContainsKey(key) || !_queuedInstallIds.Add(key)) return;   // already queued, installing, or busy with another change
        if (InstallsTogether(entry))
        {
            Prefetch(entry, target);
            Gather(entry, target);
            return;
        }
        _installQueue.Enqueue((entry, target));
        InstallQueueRemaining = _installQueue.Count;
        ApplyInstallQueueState();
        SetStatus(L.Tr(_installWorkerRunning ? "packages.status.queuedForInstall" : "packages.status.installingNow", entry.DisplayName), StatusKind.Info, target.DisplayName);
        Prefetch(entry, target);
        if (!_installWorkerRunning) _ = ProcessInstallQueueAsync();
    }

    private readonly SemaphoreSlim _prefetchSlots = new(PackageBatchInstaller.DefaultConcurrency);
    private readonly Dictionary<string, Task> _prefetches = new(StringComparer.OrdinalIgnoreCase);

    private void Prefetch(CatalogPackageVersion entry, BasisInstall target)
    {
        if (!_gitService.IsAvailable || _gitService.CloneCache is not { IsEnabled: true })
        {
            return;
        }
        var wanted = new List<CatalogPackageVersion> { entry };
        if (_catalog is { } catalog && SemVer.TryParse(entry.Version, out _))
        {
            wanted.AddRange(new DependencyResolver(_catalogService).Resolve(catalog, new[] { (entry.Name, $"^{entry.Version}") }).Resolved
                .Where(r => !string.Equals(r.Key, entry.Name, StringComparison.OrdinalIgnoreCase) && !target.Manifest.Dependencies.ContainsKey(r.Key))
                .Select(r => r.Value));
        }
        foreach (var item in wanted)
        {
            if (string.IsNullOrWhiteSpace(item.Url) || UpmGitUrl.Parse(item.Url) is not { } at || at is { IsGitHub: true, FromReleasePage: true }
                || IsCheckoutPackage(target, item.Name) || WorkingCloneMount(target, item.Name) is not null)
            {
                continue;
            }
            if (_prefetches.TryGetValue(at.CloneUrl, out var running) && !running.IsCompleted)
            {
                continue;
            }
            _prefetches[at.CloneUrl] = PrefetchOneAsync(item.Url!, at);
        }
    }

    private async Task PrefetchOneAsync(string url, UpmGitUrl at)
    {
        await _prefetchSlots.WaitAsync();
        try
        {
            var gitRef = at.Ref;
            if (gitRef is null)
            {
                var token = await CheckTokenAsync();
                gitRef = (await Task.Run(() => _versionService.GetVersionsAsync(url, token))).LatestStable?.Ref;
            }
            await Task.Run(() => _gitService.WarmCacheAsync(at.CloneUrl, gitRef));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Downloading {url} ahead of installing it", ex);
        }
        finally
        {
            _prefetchSlots.Release();
        }
    }

    private RelayCommand? _cancelQueuedInstallsCommand;
    public RelayCommand CancelQueuedInstallsCommand => _cancelQueuedInstallsCommand ??= new RelayCommand(CancelQueuedInstalls);

    private void CancelQueuedInstalls()
    {
        var dropped = _installQueue.Count;
        if (dropped == 0)
        {
            return;
        }
        while (_installQueue.Count > 0)
        {
            var (entry, target) = _installQueue.Dequeue();
            _queuedInstallIds.Remove(QueueKey(target, entry.Name));
        }
        InstallQueueRemaining = 0;
        ApplyInstallQueueState();
        SetStatus(L.Tr("packages.install.cancelledQueued", dropped), StatusKind.Info, InstallProject);
    }

    private Task RetryInstall(CatalogPackageVersion entry, BasisInstall target)
    {
        Enqueue(entry, target);
        return Task.CompletedTask;
    }

    public bool CanUpdateAll => HasPackageUpdates;

    private void UpdateAll() => UpdateAllAvailable();

    // Installs queued packages one at a time. Runs on the UI thread (started fire-and-forget from
    // EnqueueInstall); each item is dequeued, installed, then removed so the per-row + global indicators
    // track progress.
    private async Task ProcessInstallQueueAsync()
    {
        if (_installWorkerRunning) return;
        _installWorkerRunning = true;
        IsInstalling = true;
        try
        {
            while (_installQueue.Count > 0)
            {
                OrderInstallQueueDependenciesFirst();
                var (entry, target) = _installQueue.Dequeue();
                _installingId = QueueKey(target, entry.Name);
                InstallQueueRemaining = _installQueue.Count;
                InstallProgress = 0;
                InstallProgressIndeterminate = true;
                InstallProgressText = L.Tr("packages.status.installingNow", entry.DisplayName);
                InstallProject = target.DisplayName;
                InstallProgressDetail = "";
                ApplyInstallQueueState();
                try
                {
                    await _shell.Work.RunAsync(target.RepoRoot, InstallProgressText, () => InstallCuratedAsync(target, entry), running =>
                    {
                        InstallProgressDetail = L.Tr("shell.work.waiting", running);
                        SetStatus(InstallProgressDetail, StatusKind.Info, target.DisplayName);
                    });
                    NoteInstalled(target, entry);
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write($"Installing queued package {entry.Name}", ex);
                    SetStatus(L.Tr("packages.status.installError", ex.Message), StatusKind.Error, target.DisplayName, () => RetryInstall(entry, target), QueueKey(target, entry.Name));
                }
                finally
                {
                    _queuedInstallIds.Remove(QueueKey(target, entry.Name));
                    _installingId = null;
                    ApplyInstallQueueState();
                }
            }
        }
        finally
        {
            _installWorkerRunning = false;
            IsInstalling = false;
            _installingId = null;
            InstallProgressText = "";
            InstallProgressDetail = "";
            InstallProject = "";
            InstallQueueRemaining = 0;
            ApplyInstallQueueState();
            StartVerifyingInstalls();
        }
    }

    private bool InstallsTogether(CatalogPackageVersion entry) =>
        !ValidateAfterInstall && _gitService.IsAvailable && _catalog is not null
        && CatalogEntryFor(entry.Name) is { } latest && string.Equals(latest.Version, entry.Version, StringComparison.Ordinal);

    private readonly Dictionary<BasisInstall, List<CatalogPackageVersion>> _gathering = new();
    private readonly HashSet<string> _installingIds = new(StringComparer.OrdinalIgnoreCase);
    private int _togetherRunning;

    private void Gather(CatalogPackageVersion entry, BasisInstall target)
    {
        if (!_gathering.TryGetValue(target, out var gathered))
        {
            gathered = new List<CatalogPackageVersion>();
            _gathering[target] = gathered;
            _ = InstallGatheredAsync(target);
        }
        gathered.Add(entry);
        _installingIds.Add(QueueKey(target, entry.Name));
        IsInstalling = true;
        ApplyInstallQueueState();
        SetStatus(L.Tr("packages.status.installingNow", entry.DisplayName), StatusKind.Info, target.DisplayName);
    }

    private async Task InstallGatheredAsync(BasisInstall target)
    {
        await Task.Delay(400);
        var entries = _gathering[target];
        _gathering.Remove(target);
        var keys = entries.Select(e => QueueKey(target, e.Name)).ToList();
        _togetherRunning++;
        InstallProgressIndeterminate = true;
        InstallProgressText = L.Tr("packages.status.installingNow", string.Join(", ", entries.Select(e => e.DisplayName)));
        InstallProject = target.DisplayName;
        var list = new PackageList { Id = "install-queue", Name = target.DisplayName, Packages = entries.Select(e => new PackageListEntry { Id = e.Name }).ToList() };
        try
        {
            await AddPackageListNowAsync(list, target, fromQueue: true);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Installing packages together", ex);
            SetStatus(L.Tr("packages.status.installError", ex.Message), StatusKind.Error, target.DisplayName);
        }
        finally
        {
            foreach (var key in keys)
            {
                _queuedInstallIds.Remove(key);
                _installingIds.Remove(key);
            }
            _togetherRunning--;
            if (_togetherRunning == 0 && _gathering.Count == 0 && !_installWorkerRunning)
            {
                IsInstalling = false;
                InstallProgressText = "";
                InstallProject = "";
                StartVerifyingInstalls();
            }
            ApplyInstallQueueState();
        }
    }

    // Marks each visible row as queued / installing so its Install button shows "Queued…" / "Installing…"
    // and a progress bar, without greying out the others. Re-applied after every list rebuild.
    private void ApplyInstallQueueState()
    {
        foreach (var r in Available)
        {
            var key = _install is null ? null : QueueKey(_install, r.Name);
            r.InstallPending = key is not null && _queuedInstallIds.Contains(key);
            r.InstallingNow = key is not null && (string.Equals(key, _installingId, StringComparison.OrdinalIgnoreCase) || _installingIds.Contains(key));
            r.PendingInstall = key is not null && _pendingInstallIds.Contains(key);
            r.IsWorking = r.InstallPending || r.PendingInstall || (key is not null && _busyPackages.ContainsKey(key));
        }
    }

    private static string QueueKey(BasisInstall target, string id) => target.ProjectPath + "|" + id;

    private void SetPending(BasisInstall target, IEnumerable<string> ids, bool pending)
    {
        foreach (var id in ids)
        {
            if (pending)
            {
                _pendingInstallIds.Add(QueueKey(target, id));
            }
            else
            {
                _pendingInstallIds.Remove(QueueKey(target, id));
            }
        }
        ApplyInstallQueueState();
    }

    internal bool IsPendingInstall(BasisInstall target, string id) => _pendingInstallIds.Contains(QueueKey(target, id));

    private void OrderInstallQueueDependenciesFirst()
    {
        if (_installQueue.Count < 2)
        {
            return;
        }
        var queued = _installQueue.ToList();
        var entries = new Dictionary<string, CatalogPackageVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, target) in queued)
        {
            entries.TryAdd(QueueKey(target, entry.Name), entry);
        }
        var ordered = InstallOrder.DependenciesFirst(queued, q => QueueKey(q.Target, q.Entry.Name), key =>
        {
            var split = key.LastIndexOf('|');
            var project = key[..(split + 1)];
            var entry = entries.GetValueOrDefault(key) ?? CatalogEntryFor(key[(split + 1)..]);
            return InstallOrder.DependencyIds(entry).Select(id => project + id);
        });
        _installQueue.Clear();
        foreach (var item in ordered)
        {
            _installQueue.Enqueue(item);
        }
    }

    private bool IsInstallQueued(BasisInstall target, string id) =>
        _queuedInstallIds.Contains(QueueKey(target, id)) && !string.Equals(QueueKey(target, id), _installingId, StringComparison.OrdinalIgnoreCase);

    private async Task PackageWorkAsync(BasisInstall target, string id, string label, Func<Task> work, bool alwaysQueue = false)
    {
        var key = QueueKey(target, id);
        if (!alwaysQueue && (_queuedInstallIds.Contains(key) || _busyPackages.ContainsKey(key))) return;
        _busyPackages[key] = _busyPackages.GetValueOrDefault(key) + 1;
        ApplyInstallQueueState();
        try { await ProjectWorkAsync(target, label, work); }
        finally
        {
            if (--_busyPackages[key] == 0) _busyPackages.Remove(key);
            ApplyInstallQueueState();
            if (_busyPackages.Count == 0)
            {
                StartVerifyingInstalls();
            }
        }
    }

    private Task ProjectWorkAsync(BasisInstall target, string label, Func<Task> work) =>
        _shell.Work.RunAsync(target.RepoRoot, label, work, running => SetStatus(L.Tr("shell.work.waiting", running), StatusKind.Info, target.DisplayName));

    private void SetStatus(string message, StatusKind kind = StatusKind.Info, string? project = null, Func<Task>? retry = null, string? key = null) =>
        _shell.SetStatus(message, kind, project ?? _install?.DisplayName, retry, key);

    // Surfaces a git clone progress line on both the status bar and the install card, turning the bar
    // determinate when git reports a percentage (e.g. "Receiving objects: 45%").
    private void ReportCloneProgress(string line)
    {
        SetStatus(line, StatusKind.Info, InstallProject);
        InstallProgressDetail = line;
        var m = System.Text.RegularExpressions.Regex.Match(line, @"(\d{1,3})%");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var pct) && pct is >= 0 and <= 100)
        {
            InstallProgress = pct;
            InstallProgressIndeterminate = false;
        }
    }

    private async Task<int> InstallCatalogDependenciesAsync(BasisInstall target, string dependent, IEnumerable<(string Name, string Range)> requested, HashSet<string> installing)
    {
        var added = 0;
        var resolved = new DependencyResolver(_catalogService).Resolve(_catalog, requested).Resolved
            .Where(r => !string.Equals(r.Key, dependent, StringComparison.OrdinalIgnoreCase)).ToList();
        var replaced = ReplacedIn(target);
        resolved.RemoveAll(r => replaced.ContainsKey(r.Key) && !target.Manifest.Dependencies.ContainsKey(r.Key));
        var pending = resolved.Select(r => r.Key).Where(name => !installing.Contains(name) && !target.Manifest.Dependencies.ContainsKey(name)).ToList();
        SetPending(target, pending, true);
        try
        {
            foreach (var (name, ver) in resolved)
            {
                if (installing.Contains(name) || target.Manifest.Dependencies.ContainsKey(name) || IsPackagePresentInSource(target, name))
                {
                    BasisPackagesStore.MarkNeededBy(target.Layout, name, dependent, installedForIt: false);
                    SetPending(target, new[] { name }, false);
                    continue;
                }
                try
                {
                    await InstallCuratedAsync(target, ver, installing);
                }
                finally
                {
                    SetPending(target, new[] { name }, false);
                }
                await ReloadManifestAsync(target);
                BasisPackagesStore.MarkNeededBy(target.Layout, name, dependent, installedForIt: true);
                NoteInstalled(target, ver);
                added++;
            }
        }
        finally
        {
            SetPending(target, pending, false);
        }
        return added;
    }

    private async Task InstallCuratedAsync(BasisInstall target, CatalogPackageVersion entry, HashSet<string>? installing = null)
    {
        if (target is null || !target.HasProject) return;
        if (IsCheckoutPackage(target, entry.Name))
        {
            var problem = await SetCheckoutPackageAsync(target, entry.Name, true);
            if (problem is null)
            {
                NoteInstalled(target, entry.Name);
                SetStatus(L.Tr("packages.status.installed", entry.DisplayName, target.DisplayName), StatusKind.Success, target.DisplayName, key: QueueKey(target, entry.Name));
            }
            else
            {
                SetStatus(L.Tr("packages.status.installError", problem), StatusKind.Error, target.DisplayName, () => RetryInstall(entry, target), QueueKey(target, entry.Name));
            }
            RefreshInstalled();
            return;
        }
        if (RefuseAdvised(target, entry.Name, entry.Url, entry.DisplayName)) return;
        var direct = installing is null;
        installing ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        installing.Add(entry.Name);

        var wasBusy = IsBusy;
        IsBusy = true;
        try
        {
            await ReloadManifestAsync(target);
            var resolver = new DependencyResolver(_catalogService);
            var requested = new List<(string, string)>();
            if (SemVer.TryParse(entry.Version, out _)) requested.Add((entry.Name, $"^{entry.Version}"));
            foreach (var (name, range) in target.Manifest.Dependencies)
                if (IsSemverRange(range))   // skip git-URL / file: deps — they aren't version-resolvable
                    requested.Add((name, range));

            var result = resolver.Resolve(_catalog, requested);
            if (result.Conflicts.Count > 0)
            {
                SetStatus(L.Tr("packages.status.dependencyConflict", string.Join("; ", result.Conflicts)), StatusKind.Error, target.DisplayName);
                return;
            }
            if (!result.Resolved.TryGetValue(entry.Name, out var mainVer) && string.IsNullOrWhiteSpace(entry.Url) && !SemVer.TryParse(entry.Version, out _))
            {
                SetStatus(L.Tr("packages.status.cannotUpdate", entry.DisplayName), StatusKind.Error, target.DisplayName);
                return;
            }

            if (result.Resolved.Values.FirstOrDefault(v => !string.Equals(v.Name, entry.Name, StringComparison.OrdinalIgnoreCase) && RefuseAdvised(target, v.Name, v.Url, v.DisplayName)) is not null) return;
            // Registry dependencies install first, exactly as their own Install button would (cloned into
            // .basisdev/); anything not in the catalog (e.g. com.unity.*) is left for Unity to resolve at import.
            if (SemVer.TryParse(entry.Version, out _))
            {
                await InstallCatalogDependenciesAsync(target, entry.Name, new[] { (entry.Name, $"^{entry.Version}") }, installing);
            }

            // Install the requested package by cloning its repo into .basisdev/ (an editable mount),
            // pinned to its latest published release. Its default branch only when it has never published one.
            var latest = mainVer?.Url is { } mainUrl ? await ResolveInstallUrlAsync(target, entry, mainUrl) : null;
            var url = latest ?? mainVer?.Url ?? entry.Url;
            var listedAt = UpmGitUrl.Parse(url);
            if (listedAt is { IsGitHub: true, FromReleasePage: true }
                && (await FindReleasePackageAsync(listedAt.Owner, listedAt.Repo, null, entry.Name) ?? await FindReleasePackageAsync(listedAt.Owner, listedAt.Repo, listedAt.Ref, entry.Name)) is { } listedRelease)
            {
                await InstallReleaseNowAsync(target, listedRelease, OriginOf(entry), mainVer ?? entry);
                if (direct)
                {
                    BasisPackagesStore.MarkDirect(target.Layout, entry.Name);
                }
                OfferDependencies(target, entry.Name);
                return;
            }
            if (string.IsNullOrWhiteSpace(url))
            {
                // No repository to clone — record the version dependency so Unity can still resolve it.
                target.Manifest.Dependencies[entry.Name] = mainVer?.Version ?? entry.Version;
                await ApplySelectionAsync(target);
                SetStatus(L.Tr("packages.status.installed", entry.DisplayName, target.DisplayName), StatusKind.Success, target.DisplayName, key: QueueKey(target, entry.Name));
            }
            else
            {
                var origin = OriginOf(entry);
                bool mounted;
                string installedUrl;
                try
                {
                    (mounted, installedUrl) = await CloneInstallAsync(target, entry.Name, url, review: ReviewGate(target, origin, mainVer ?? entry), reviewRequired: origin != InstallOrigin.Registry);
                }
                catch (NotAPackageException) when (listedAt is { IsGitHub: true, Ref: not null })
                {
                    // The tag's source tree isn't the package (CI assembles it); the release's zip may be.
                    if (await FindReleasePackageAsync(listedAt.Owner, listedAt.Repo, listedAt.Ref, entry.Name) is not { } fromZip) throw;
                    await InstallReleaseNowAsync(target, fromZip, origin, mainVer ?? entry);
                    if (direct)
                    {
                        BasisPackagesStore.MarkDirect(target.Layout, entry.Name);
                    }
                    OfferDependencies(target, entry.Name);
                    return;
                }
                var message = UpmGitUrl.Parse(installedUrl) is { Ref: null }
                    ? L.Tr("packages.status.installedDefaultBranch", entry.DisplayName, target.DisplayName)
                    : L.Tr(mounted ? "packages.status.installedCloned" : "packages.status.installed", entry.DisplayName, target.DisplayName);
                ReportWithServerSide(message, entry, target, await SyncServerSideAsync(target, entry, installedUrl), () => RetryInstall(entry, target));
                if (direct)
                {
                    BasisPackagesStore.MarkDirect(target.Layout, entry.Name);
                }
                OfferDependencies(target, entry.Name);
            }
            RefreshInstalled();
        }
        catch (ReviewDeclinedException)
        {
            SetStatus(L.Tr("packages.status.reviewDeclined", entry.DisplayName), StatusKind.Info, target.DisplayName, key: QueueKey(target, entry.Name));
            RefreshInstalled();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Installing a curated package", ex);
            SetStatus(L.Tr("packages.status.installError", ex.Message), StatusKind.Error, target.DisplayName,
                ex is NotAPackageException ? null : () => RetryInstall(entry, target), QueueKey(target, entry.Name));
        }
        finally { IsBusy = wasBusy; }
    }

    /// <summary>Opens the version picker for a package and installs the chosen release/tag/branch.</summary>
    private async Task ChooseVersionAsync(CatalogPackageVersion? entry)
    {
        if (entry is null || _install is null || !_install.HasProject)
        {
            SetStatus(L.Tr("packages.status.chooseProject"), StatusKind.Error);
            return;
        }
        if (string.IsNullOrWhiteSpace(entry.Url))
        {
            SetStatus(L.Tr("packages.status.notGitPackage", entry.DisplayName), StatusKind.Info);
            return;
        }
        var target = _install;

        IsBusy = true;
        SetStatus(L.Tr("packages.status.loadingVersions", entry.DisplayName));
        PackageVersionOption? chosen;
        try
        {
            var versions = await _versionService.GetVersionsAsync(entry.Url, null);
            if (versions.Options.Count == 0)
            {
                SetStatus(L.Tr("packages.status.noVersionsFound", entry.DisplayName), StatusKind.Error);
                return;
            }
            chosen = await Dialogs.PickVersionAsync(L.Tr("packages.dialog.installTitle", entry.DisplayName), versions);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Loading the versions of a package", ex);
            SetStatus(L.Tr("packages.status.versionInstallError", ex.Message), StatusKind.Error, target.DisplayName, () => ChooseVersionAsync(entry));
            return;
        }
        finally { IsBusy = false; }
        if (chosen is not null) _ = InstallVersionAsync(target, entry, chosen);
    }

    private Task InstallVersionAsync(BasisInstall target, CatalogPackageVersion entry, PackageVersionOption chosen) =>
        PackageWorkAsync(target, entry.Name, L.Tr("packages.status.installingNow", entry.DisplayName), async () =>
        {
            var key = QueueKey(target, entry.Name);
            IsBusy = true;
            try
            {
                if (RefuseAdvised(target, entry.Name, entry.Url, entry.DisplayName)) return;

                var loc = UpmGitUrl.Parse(entry.Url);
                if (loc is null) { SetStatus(L.Tr("packages.status.gitUrlParseFailed"), StatusKind.Error, target.DisplayName); return; }

                var versionUrl = loc.ToManifestUrl(chosen.Ref, loc.Path);
                await ReloadManifestAsync(target);
                await InstallCatalogDependenciesAsync(target, entry.Name, new[] { (entry.Name, "*") }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.Name });
                target.Manifest.Dependencies.Remove(entry.Name);              // cloned below, not added as a git-URL dep
                await ApplySelectionAsync(target);

                // Clone the chosen release into .basisdev/ as an editable mount (falls back to a git-URL dep without git).
                var origin = OriginOf(entry);
                var (_, installedUrl) = await CloneInstallAsync(target, entry.Name, versionUrl, review: ReviewGate(target, origin, entry), reviewRequired: origin != InstallOrigin.Registry);
                ReportWithServerSide(L.Tr("packages.status.installedVersion", entry.DisplayName, chosen.Ref ?? L.Tr("packages.status.defaultBranch"), target.DisplayName),
                    entry, target, await SyncServerSideAsync(target, entry, installedUrl), () => InstallVersionAsync(target, entry, chosen));
                BasisPackagesStore.MarkDirect(target.Layout, entry.Name);
                await ReloadManifestAsync(target);
                NoteInstalled(target, entry.Name);
                RefreshInstalled();
                OfferDependencies(target, entry.Name);
            }
            catch (ReviewDeclinedException)
            {
                SetStatus(L.Tr("packages.status.reviewDeclined", entry.DisplayName), StatusKind.Info, target.DisplayName, key: key);
                RefreshInstalled();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("Installing the selected package version", ex);
                SetStatus(L.Tr("packages.status.versionInstallError", ex.Message), StatusKind.Error, target.DisplayName,
                    ex is NotAPackageException ? null : () => InstallVersionAsync(target, entry, chosen), key);
            }
            finally { IsBusy = false; }
        }, alwaysQueue: true);

    /// <summary>Removes an already-installed package straight from the "Available" list.</summary>
    private void RemoveAvailable(CatalogPackageVersion? entry)
    {
        if (entry is not null && _install is { } target) _ = RemoveByNameAsync(target, entry.Name, entry.DisplayName);
    }

    private Task RemoveByNameAsync(BasisInstall target, string name, string displayName) =>
        PackageWorkAsync(target, name, L.Tr("packages.status.removing", displayName), async () =>
        {
            var key = QueueKey(target, name);
            Task Retry() => RemoveByNameAsync(target, name, displayName);
            try
            {
                if (IsCheckoutPackage(target, name))
                {
                    if (!await ConfirmDependentsAsync(target, name, displayName))
                    {
                        return;
                    }
                    var problem = await SetCheckoutPackageAsync(target, name, false);
                    if (problem is null)
                    {
                        SetStatus(L.Tr("packages.status.basisPackageOff", displayName), StatusKind.Success, target.DisplayName, key: key);
                    }
                    else
                    {
                        SetStatus(L.Tr("packages.status.removeError", displayName, problem), StatusKind.Error, target.DisplayName, Retry, key);
                    }
                    RefreshInstalled();
                    return;
                }
                var wasMounted = WorkingCloneMount(target, name) is not null;
                var mountedRoot = MountedPackageRoot(target, name);
                if (!await ConfirmDependentsAsync(target, name, displayName)) return;
                if (wasMounted && !await ConfirmDiscardEditsAsync(target, name, displayName)) return;

                var removed = await _mountService.RemoveAsync(target, name);
                if (!removed.Ok) { SetStatus(removed.Error ?? L.Tr("develop.status.swapBackFailed"), StatusKind.Error, target.DisplayName, Retry, key); return; }
                var serverProblem = await RemoveServerSideAsync(target, name, mountedRoot);
                var (unneeded, kept, problems) = await RemoveUnneededAsync(target, name);
                if (serverProblem is not null)
                {
                    SetStatus(L.Tr("packages.status.serverRemoveFailed", serverProblem), StatusKind.Error, target.DisplayName, Retry, key);
                }
                else if (unneeded.Count > 0)
                {
                    SetStatus(L.Tr("packages.status.removedWithUnneeded", displayName, string.Join(", ", unneeded.Select(DisplayNameOf))), StatusKind.Success, target.DisplayName, key: key);
                }
                else
                {
                    SetStatus(L.Tr("packages.status.removed", displayName), StatusKind.Success, target.DisplayName, key: key);
                }
                if (kept.Count > 0)
                {
                    SetStatus(L.Tr("packages.status.keptEditedDependency", string.Join(", ", kept.Select(DisplayNameOf)), displayName), StatusKind.Info, target.DisplayName);
                }
                if (problems.Count > 0)
                {
                    SetStatus(string.Join("\n", problems), StatusKind.Error, target.DisplayName);
                }
                RefreshInstalled();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Removing package {name}", ex);
                SetStatus(L.Tr("packages.status.removeError", displayName, ex.Message), StatusKind.Error, target.DisplayName, Retry, key);
            }
        });

    private IReadOnlyDictionary<string, string> ReplacedIn(BasisInstall target) => PackageReplacements.InProject(target.Engine, target.ProjectPath, _catalog);

    /// <summary>Removes the packages that freshly installed ones replace, for example a tool that a bigger package now ships itself.</summary>
    private async Task RemoveReplacedAsync(BasisInstall target, IReadOnlyCollection<string> installed)
    {
        try
        {
            if (!target.HasProject || !installed.Any(id => PackageReplacements.Find(target.Engine, target.ProjectPath, id, _catalog).Count > 0))
            {
                return;
            }
            await ProjectWorkAsync(target, L.Tr("packages.status.removingReplaced"), () => RemoveReplacedNowAsync(target, installed));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Removing replaced packages", ex);
            SetStatus(L.Tr("packages.status.replacedFailed", ex.Message), StatusKind.Error, target.DisplayName);
        }
    }

    private async Task RemoveReplacedNowAsync(BasisInstall target, IReadOnlyCollection<string> installed)
    {
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, by, embedded) in installed.SelectMany(i => PackageReplacements.Find(target.Engine, target.ProjectPath, i, _catalog)).DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList())
        {
            var (name, replacer) = (DisplayNameOf(id), DisplayNameOf(by));
            // Two packages can name each other; the first one handled stays.
            if (!PackageReplacements.Find(target.Engine, target.ProjectPath, by, _catalog).Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            // Removing also deletes a clone that has no mount record, so look at the folder itself.
            var clone = WorkingCloneMount(target, id)?.FolderPath ?? BasisDevStore.CloneFolder(target.Layout, id);
            var edited = MountService.IsWorkingClone(clone) && await _mountService.HasLocalWorkAsync(clone);
            if (embedded || edited || IsCheckoutPackage(target, id) || ReferenceEquals(target, _install) && IsIncluded(id))
            {
                SetStatus(L.Tr(edited ? "packages.status.replacedKeptEdits" : "packages.status.replacedKept", name, replacer), StatusKind.Error, target.DisplayName, key: QueueKey(target, id));
                continue;
            }
            var root = MountedPackageRoot(target, id);
            var result = await _mountService.RemoveAsync(target, id);
            if (!result.Ok)
            {
                SetStatus(L.Tr("packages.status.removeError", name, result.Error ?? ""), StatusKind.Error, target.DisplayName, () => RemoveByNameAsync(target, id, name), QueueKey(target, id));
                continue;
            }
            changed.Add(by);
            var serverProblem = await RemoveServerSideAsync(target, id, root);
            var (_, kept, problems) = await RemoveUnneededAsync(target, id);
            SetStatus(L.Tr("packages.status.replacedRemoved", name, replacer), StatusKind.Success, target.DisplayName, key: QueueKey(target, id));
            if (kept.Count > 0)
            {
                SetStatus(L.Tr("packages.status.keptEditedDependency", string.Join(", ", kept.Select(DisplayNameOf)), name), StatusKind.Info, target.DisplayName);
            }
            if (serverProblem is not null)
            {
                problems.Add(L.Tr("packages.status.serverRemoveFailed", serverProblem));
            }
            if (problems.Count > 0)
            {
                SetStatus(string.Join("\n", problems), StatusKind.Error, target.DisplayName);
            }
        }
        if (changed.Count == 0)
        {
            return;
        }
        await ReloadManifestAsync(target);
        foreach (var by in changed)
        {
            // What was removed may have provided something the new package needs.
            if (CatalogEntryFor(by) is { } entry && SemVer.TryParse(entry.Version, out _))
            {
                await InstallCatalogDependenciesAsync(target, by, new[] { (by, $"^{entry.Version}") }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { by });
            }
        }
        RefreshInstalled();
    }

    /// <summary>Removes the dependencies only <paramref name="removedId"/> needed, then theirs in turn. One with local
    /// edits stays and counts as added directly from then on.</summary>
    private async Task<(List<string> Removed, List<string> Kept, List<string> Problems)> RemoveUnneededAsync(BasisInstall target, string removedId)
    {
        var removed = new List<string>();
        var kept = new List<string>();
        var problems = new List<string>();
        var pending = new Queue<string>(BasisPackagesStore.ReleaseNeededBy(target.Layout, removedId));
        while (pending.TryDequeue(out var id))
        {
            if (WorkingCloneMount(target, id) is { } mount && await _mountService.HasLocalWorkAsync(mount.FolderPath))
            {
                BasisPackagesStore.MarkDirect(target.Layout, id);
                kept.Add(id);
                continue;
            }
            var root = MountedPackageRoot(target, id);
            var result = await _mountService.RemoveAsync(target, id);
            if (!result.Ok)
            {
                problems.Add(L.Tr("packages.status.removeError", DisplayNameOf(id), result.Error ?? ""));
                continue;
            }
            if (await RemoveServerSideAsync(target, id, root) is { } serverProblem)
            {
                problems.Add(DisplayNameOf(id) + ": " + L.Tr("packages.status.serverRemoveFailed", serverProblem));
            }
            removed.Add(id);
            foreach (var next in BasisPackagesStore.ReleaseNeededBy(target.Layout, id))
            {
                pending.Enqueue(next);
            }
        }
        return (removed, kept, problems);
    }

    private async Task AddFromGitHubAsync()
    {
        if (_install is null || !_install.HasProject)
        {
            SetStatus(L.Tr("packages.status.chooseProject"), StatusKind.Error);
            return;
        }
        if (string.IsNullOrWhiteSpace(GitHubInput))
        {
            SetStatus(L.Tr("packages.status.pasteGitHub"), StatusKind.Error);
            return;
        }
        await AddFromGitHubAsync(_install, GitHubInput.Trim());
    }

    private async Task AddFromGitHubAsync(BasisInstall target, string input)
    {
        Task Retry() => AddFromGitHubAsync(target, input);
        IsBusy = true;
        try
        {
            GitHubLocator loc;
            try { loc = GitHubService.Parse(input); }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Parsing GitHub package reference {input}", ex);
                SetStatus(L.Tr("packages.status.invalidGitHub", ex.Message), StatusKind.Error, target.DisplayName);
                return;
            }

            // A release link, or a plain repository link, installs a release: the default branch is the author's
            // work in progress. A release that carries a package zip installs that zip, which is what was released.
            if (loc.Release || loc.Branch is null)
            {
                if (await FindReleasePackageAsync(loc.Owner, loc.Repo, loc.Branch, null) is { } release)
                {
                    var known = CatalogEntryFor(release.PackageId) is { Url.Length: > 0 } candidateEntry && AdvisoryService.SameRepository(candidateEntry.Url, release.Repository + ".git") ? candidateEntry : null;
                    await InstallReleaseAsync(target, release, known is null ? InstallOrigin.GitUrl : OriginOf(known), known);
                    if (string.Equals(GitHubInput.Trim(), input, StringComparison.Ordinal)) GitHubInput = "";
                    return;
                }
                if (loc.Branch is null)
                {
                    var repo = UpmGitUrl.Parse(GitHubService.BuildManifestUrl(loc))!;
                    if (await LatestReleaseTagAsync(repo, await CheckTokenAsync()) is { } tag)
                    {
                        loc = loc with { Branch = tag };
                    }
                }
            }

            var pkg = await _githubService.FetchPackageJsonAsync(loc);
            if (pkg is null || string.IsNullOrEmpty(pkg.Name))
            {
                SetStatus(
                    L.Tr("packages.status.packageJsonLoadFailed", loc.Owner, loc.Repo, loc.Path is null ? "" : "/" + loc.Path),
                    StatusKind.Error, target.DisplayName, Retry, "github|" + target.ProjectPath + "|" + input);
                return;
            }

            var manifestUrl = GitHubService.BuildManifestUrl(loc);
            var listed = CatalogEntryFor(pkg.Name) is { Url.Length: > 0 } candidate && AdvisoryService.SameRepository(candidate.Url, manifestUrl) ? candidate : null;
            var label = string.IsNullOrWhiteSpace(pkg.DisplayName) ? pkg.Name : pkg.DisplayName;
            await PackageWorkAsync(target, pkg.Name, L.Tr("packages.status.addingFromGitHub", pkg.Name), async () =>
            {
                var existed = target.Manifest.Dependencies.ContainsKey(pkg.Name) || WorkingCloneMount(target, pkg.Name) is not null;
                if (!await InstallFromUrlNowAsync(target, pkg.Name, label, manifestUrl, listed is null ? InstallOrigin.GitUrl : OriginOf(listed), listed)) return;
                await ReloadManifestAsync(target);
                // Pull in the package's registry dependencies too (Unity resolves com.unity.* itself).
                var needs = (pkg.Dependencies ?? new Dictionary<string, string>()).Concat((pkg.VpmDependencies ?? new Dictionary<string, string>()).Where(v => pkg.Dependencies?.ContainsKey(v.Key) != true)).ToList();
                var deps = needs.Count > 0
                    ? await InstallCatalogDependenciesAsync(target, pkg.Name, needs.Select(d => (d.Key, SemVer.TryParse(d.Value, out _) ? ">=" + d.Value.Trim() : d.Value)), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pkg.Name })
                    : 0;

                var depNote = deps > 0 ? L.Tr("packages.status.depNote", deps, deps == 1 ? "" : "s") : "";
                SetStatus(loc.Branch is null
                        ? L.Tr("packages.status.installedDefaultBranch", label, target.DisplayName) + depNote
                        : L.Tr("packages.status.addedFromGitHub", existed ? L.Tr("packages.status.updated") : L.Tr("packages.status.added"), pkg.Name, depNote),
                    StatusKind.Success, target.DisplayName, key: "github|" + target.ProjectPath + "|" + input);
                if (string.Equals(GitHubInput.Trim(), input, StringComparison.Ordinal)) GitHubInput = "";
                RefreshInstalled();
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Adding a package from GitHub", ex);
            SetStatus(L.Tr("packages.status.gitHubAddFailed", ex.Message), StatusKind.Error, target.DisplayName, Retry, "github|" + target.ProjectPath + "|" + input);
        }
        finally { IsBusy = false; }
    }

    /// <summary>Adds a git (UPM) package to the active install's manifest — used by the website "Install in app" deep link.</summary>
    public async Task AddGitPackageAsync(string? id, string? name, string? gitUrl, string? repoUrl)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            SetStatus(L.Tr("packages.status.installLinkMissing"), StatusKind.Error);
            return;
        }
        if (_install is null || !_install.HasProject)
        {
            SetStatus(L.Tr("packages.status.openInstallFirst", name ?? id), StatusKind.Error);
            return;
        }
        if (CatalogEntryFor(id) is { } listed)
        {
            Enqueue(listed, _install);
            return;
        }
        if (string.IsNullOrWhiteSpace(gitUrl))
        {
            SetStatus(L.Tr("packages.status.installLinkMissing"), StatusKind.Error);
            return;
        }
        var target = _install;
        var link = UpmGitUrl.Parse(gitUrl);
        if (link is not null && (link.FromReleasePage || link.Ref is null))
        {
            if (link.IsGitHub && await FindReleasePackageAsync(link.Owner, link.Repo, link.FromReleasePage ? link.Ref : null, id.Trim()) is { } release)
            {
                await InstallReleaseAsync(target, release, InstallOrigin.Link, claimedName: name);
                return;
            }
            if (link.Ref is null)
            {
                if (await LatestReleaseTagAsync(link, await CheckTokenAsync()) is { } tag)
                {
                    link = link with { Ref = tag };
                }
            }
            gitUrl = link.ToManifestUrl(link.Ref, link.Path);
        }
        if (!GitUrlPolicy.IsSafeDependencyUrl(gitUrl))
        {
            SetStatus(L.Tr("packages.status.refusedUnsafeUrl", name ?? id), StatusKind.Error);
            return;
        }
        await InstallFromUrlAsync(target, id.Trim(), string.IsNullOrWhiteSpace(name) ? id.Trim() : name.Trim(), gitUrl.Trim(), InstallOrigin.Link, claimedName: name);
    }

    // ===== Mount workflow (absorbed from the former Develop tab) =====

    /// <summary>True when git isn't on PATH — mounting and PRs won't work, so a banner offers to install it.</summary>
    public bool GitMissing => !_gitService.IsAvailable;

    // A manifest value we can mount: a git URL (clone + swap) or an existing local "file:" dep.
    private static bool LooksMountable(string? manifestValue) =>
        !string.IsNullOrWhiteSpace(manifestValue) &&
        (manifestValue!.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || UpmGitUrl.Parse(manifestValue) is not null);

    /// <summary>Clones a git package into the project for editing and swaps the manifest over to it.</summary>
    private void Mount(PackageRow? row)
    {
        if (row is not null && _install is { HasProject: true } target) _ = MountAsync(target, row.Name, row.DisplayName);
    }

    private Task MountAsync(BasisInstall target, string id, string displayName) =>
        PackageWorkAsync(target, id, L.Tr("develop.status.mounting", id), async () =>
        {
            var key = QueueKey(target, id);
            Task Retry() => MountAsync(target, id, displayName);
            if (!_gitService.IsAvailable) { SetStatus(L.Tr("develop.status.gitRequiredMount"), StatusKind.Error, target.DisplayName); return; }
            try { await ReloadManifestAsync(target); }
            catch (Exception ex) { DiagnosticLog.Write($"Reading the manifest before mounting {id}", ex); }
            if (!target.Manifest.Dependencies.TryGetValue(id, out var gitValue) || !LooksMountable(gitValue))
            {
                SetStatus(L.Tr("packages.status.notGitPackage", displayName), StatusKind.Info, target.DisplayName);
                return;
            }

            // If .basisdev/<id> already exists (a leftover or a local copy), ask before replacing it.
            var dest = BasisDevStore.CloneFolder(target.Layout, id);
            if (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any())
            {
                if (MountService.DeleteBlocker(target.ProjectPath, dest, target.Engine) is { } blocker)
                {
                    SetStatus(L.Tr("develop.status.clearFailed", id, blocker), StatusKind.Error, target.DisplayName, Retry, key);
                    return;
                }
                if (!await Dialogs.ConfirmAsync(L.Tr("develop.confirm.packageThereTitle"), L.Tr("develop.confirm.packageExists", id)))
                {
                    SetStatus(L.Tr("develop.status.mountCancelled", id), StatusKind.Info, target.DisplayName);
                    return;
                }
                try { await Task.Run(() => TryForceDelete(dest)); }
                catch (Exception ex) { DiagnosticLog.Write($"Clearing the existing mount for {id}", ex); SetStatus(L.Tr("develop.status.clearFailed", id, ex.Message), StatusKind.Error, target.DisplayName, Retry, key); return; }
            }

            IsBusy = true;
            SetStatus(L.Tr("develop.status.mounting", id), StatusKind.Info, target.DisplayName);
            try
            {
                var result = await _mountService.MountAsync(target, id, gitValue,
                    line => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(line, StatusKind.Info, target.DisplayName)));
                if (result.Ok)
                {
                    _mountEditedIds.Remove(id);
                    _mountEditSummaries.Remove(id);
                    SetStatus(L.Tr("develop.status.mounted", id), StatusKind.Success, target.DisplayName, key: key);
                    await ReloadInstalledAsync();
                }
                else SetStatus(result.Error ?? L.Tr("develop.status.mountFailed"), StatusKind.Error, target.DisplayName, result.NotAPackage ? null : Retry, key);
            }
            catch (Exception ex) { DiagnosticLog.Write($"Mounting package {id}", ex); SetStatus(L.Tr("develop.status.mountError", ex.Message), StatusKind.Error, target.DisplayName, Retry, key); }
            finally { IsBusy = false; }
        });

    /// <summary>Reveals a mounted package's working-clone folder in the OS file manager.</summary>
    private void OpenMountFolder(PackageRow? row)
    {
        var folder = row?.MountFolder;
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) ExternalLink.OpenFolder(folder);
        else if (row is not null) SetStatus(L.Tr("packages.status.mountFolderMissing", row.DisplayName), StatusKind.Error);
    }

    /// <summary>Opens a pull request from a mounted package's working clone.</summary>
    private async Task SubmitPrAsync(PackageRow? row)
    {
        if (row is null) return;
        if (string.IsNullOrEmpty(row.MountFolder)) { SetStatus(L.Tr("packages.status.mountFolderMissing", row.DisplayName), StatusKind.Error); return; }
        await SubmitPrFromFolderAsync(row.Name, row.MountFolder);
    }

    private async Task CheckPrRepoAsync(PackageRow row)
    {
        if (!row.IsMounted || !Directory.Exists(row.MountFolder) || !_gitService.IsAvailable) return;
        try
        {
            var upstream = await _contributeService.GetUpstreamAsync(row.MountFolder);
            if (upstream is null) return;
            if (!_prRepoExists.TryGetValue(upstream.Slug, out var exists))
            {
                var found = await _ghApi.RepoExistsAsync(upstream.Owner, upstream.Repo, await _ghAuth.GetTokenAsync());
                if (found is null) return;
                _prRepoExists[upstream.Slug] = exists = found.Value;
            }
            row.CanSubmitPr = exists;
        }
        catch (Exception ex) { DiagnosticLog.Write($"Checking the pull request repository for {row.Name}", ex); }
    }

    /// <summary>Turns accidental Library/PackageCache edits into a PR, reusing the mounted-package PR flow.</summary>
    private async Task ReviewDriftAsync(PackageRow? row)
    {
        if (row is null || !_drift.TryGetValue(row.Name, out var drift)) return;
        await SubmitPrFromFolderAsync(row.Name, drift.WorkClonePath);
    }

    private async Task SubmitPrFromFolderAsync(string packageId, string folderPath)
    {
        if (!_gitService.IsAvailable) { SetStatus(L.Tr("develop.status.gitRequired"), StatusKind.Error); return; }
        if (!MountService.IsWorkingClone(folderPath)) { SetStatus(L.Tr("packages.status.mountFolderMissing", packageId), StatusKind.Error); return; }

        SubmitPrDraft? draft;
        try
        {
            // Nothing to PR if the working clone is clean — bail before sign-in and a fork.
            var changes = await _gitService.GetChangesAsync(folderPath);
            if (changes.Count == 0) { SetStatus(L.Tr("develop.status.noChangesToSubmit", packageId), StatusKind.Info); return; }

            draft = await Dialogs.SubmitPrAsync(new SubmitPrViewModel(new SubmitPrHost(_gitService, _ghAuth, _ghApi, folderPath), packageId, changes));
        }
        catch (Exception ex) { DiagnosticLog.Write("Creating a package contribution pull request", ex); SetStatus(L.Tr("develop.status.prError", ex.Message), StatusKind.Error); return; }
        if (draft is not null && _install is { } target) await SubmitDraftAsync(target, packageId, folderPath, draft);
    }

    private Task SubmitDraftAsync(BasisInstall target, string packageId, string folderPath, SubmitPrDraft draft) =>
        PackageWorkAsync(target, packageId, L.Tr("develop.status.submittingPr", packageId), async () =>
        {
            var key = QueueKey(target, packageId);
            Task Retry() => SubmitDraftAsync(target, packageId, folderPath, draft);
            IsBusy = true;
            SetStatus(L.Tr("develop.status.submittingPr", packageId), StatusKind.Info, target.DisplayName);
            try
            {
                var result = await _contributeService.SubmitPrAsync(folderPath, draft.Token, draft.User, draft.Request,
                    line => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(line, StatusKind.Info, target.DisplayName)));
                if (result.Ok)
                {
                    SetStatus(L.Tr("develop.status.prOpened", result.Forked ? L.Tr("develop.status.viaFork") : "", result.PrUrl), StatusKind.Success, target.DisplayName, key: key);
                    if (!string.IsNullOrEmpty(result.PrUrl)) ExternalLink.Open(result.PrUrl!);
                }
                else SetStatus(result.Error ?? L.Tr("develop.status.prFailed"), StatusKind.Error, target.DisplayName, Retry, key);
            }
            catch (Exception ex) { DiagnosticLog.Write("Creating a package contribution pull request", ex); SetStatus(L.Tr("develop.status.prError", ex.Message), StatusKind.Error, target.DisplayName, Retry, key); }
            finally { IsBusy = false; }
        }, alwaysQueue: true);

    // Re-reads the manifest from disk (mount/swap rewrote it) before rebuilding the lists.
    private async Task ReloadInstalledAsync()
    {
        if (_install is not null && _install.HasProject)
        {
            try { var reloaded = await _projectService.LoadAsync(_install.Engine, _install.ProjectPath); _install.Manifest = reloaded.Manifest; }
            catch (Exception ex) { DiagnosticLog.Write("Reloading project metadata after unmounting a package", ex); }
        }
        RefreshInstalled();
    }

    // git marks objects under .git read-only; clear attributes before deleting the clone.
    private static void TryForceDelete(string path) => FileRetry.DeleteDirectory(path);

    // Kick off the background change scans and keep the cheap one polling so rows go amber as the user
    // edits mounted packages in Unity.
    private void StartEditScan()
    {
        _ = ScanMountEditsAsync();
        _ = ScanDriftAsync();
        if (_editTimer is null)
        {
            _editTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
            _editTimer.Tick += (_, _) => { if (!_scanningEdits) _ = ScanMountEditsAsync(); };
        }
        _editTimer.Start();
    }

    // Cheap pass (a git status per mount): flags mounted clones with uncommitted edits so their rows
    // turn amber. Safe to run on the timer. A clone mid-clone/checkout/pull (index.lock present) is
    // skipped and keeps its previous state, so an in-flight operation never reads as a burst of edits.
    private async Task ScanMountEditsAsync()
    {
        if (_scanningEdits) { _rescanEdits = true; return; }
        if (_install is null || !_gitService.IsAvailable || _mounts.Count == 0) return;
        _scanningEdits = true;
        try
        {
            var install = _install;
            var edited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var summaries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var upgrades = new Dictionary<string, ApiUpgradeRecord?>(StringComparer.OrdinalIgnoreCase);
            foreach (var rec in _mounts.Values.ToList())
            {
                try
                {
                    if (string.IsNullOrEmpty(rec.FolderPath) || !Directory.Exists(rec.FolderPath)) continue;
                    if (File.Exists(Path.Combine(rec.FolderPath, ".git", "index.lock")))
                    {
                        if (_mountEditedIds.Contains(rec.PackageId))
                        {
                            edited.Add(rec.PackageId);
                            if (_mountEditSummaries.TryGetValue(rec.PackageId, out var prev)) summaries[rec.PackageId] = prev;
                        }
                        continue;
                    }
                    var changes = ApiUpgradeService.WithoutUpgrades(rec.FolderPath, await _gitService.GetChangesAsync(rec.FolderPath));
                    upgrades[rec.PackageId] = ApiUpgradeService.Current(rec.FolderPath);
                    if (changes.Count > 0)
                    {
                        edited.Add(rec.PackageId);
                        summaries[rec.PackageId] = SummarizeChanges(changes);
                    }
                }
                catch (Exception ex) { DiagnosticLog.Write($"Scanning mounted package {rec.PackageId} for edits", ex); }
            }
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(install, _install)) return;   // project switched mid-scan
                _mountEditedIds.Clear();
                foreach (var id in edited) _mountEditedIds.Add(id);
                _mountEditSummaries.Clear();
                foreach (var (id, s) in summaries) _mountEditSummaries[id] = s;
                SetApiUpgrades(upgrades);
                foreach (var r in Available)
                    if (r.IsMounted)
                    {
                        r.MountedHasEdits = _mountEditedIds.Contains(r.Name);
                        r.MountedEditsSummary = _mountEditSummaries.GetValueOrDefault(r.Name);
                    }
            });
        }
        finally
        {
            _scanningEdits = false;
            if (_rescanEdits) { _rescanEdits = false; _ = ScanMountEditsAsync(); }
        }
    }

    private static string SummarizeChanges(IReadOnlyList<GitFileChange> changes)
    {
        var lines = changes.Take(8).Select(c =>
        {
            var mark = c.Kind switch
            {
                GitChangeKind.Untracked or GitChangeKind.Added => "+",
                GitChangeKind.Deleted => "−",
                _ => "~",
            };
            return mark + " " + c.Path;
        });
        var text = string.Join('\n', lines);
        return changes.Count > 8 ? $"{text}\n(+{changes.Count - 8})" : text;
    }

    // Heavier pass (clones changed packages to temp), so it runs on activate/refresh only, not the
    // timer: surfaces accidental edits made directly in Library/PackageCache as an amber row + a
    // "Review changes & open PR" action.
    private async Task ScanDriftAsync()
    {
        if (_scanningDrift) { _rescanDrift = true; return; }
        if (_install is null || !_install.HasProject || !_gitService.IsAvailable) return;
        _scanningDrift = true;
        try
        {
            var install = _install;
            var drifts = await _driftService.ScanAsync(install);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(install, _install)) return;
                _drift.Clear();
                foreach (var d in drifts) _drift[d.PackageId] = d;
                foreach (var r in Available) r.HasDrift = _drift.ContainsKey(r.Name);
            });
        }
        catch (Exception ex) { DiagnosticLog.Write("Scanning cached packages for local changes", ex); }
        finally
        {
            _scanningDrift = false;
            if (_rescanDrift) { _rescanDrift = false; _ = ScanDriftAsync(); }
        }
    }

    private async Task ScanBasisDependenciesAsync()
    {
        if (_scanningBasisDependencies) { _rescanBasisDependencies = true; return; }
        if (_install is null || !_install.HasProject || !_gitService.IsAvailable) return;
        _scanningBasisDependencies = true;
        try
        {
            var install = _install;
            var shipped = await _basisUpdates.GetBasisPackagesAsync(install.ProjectPath);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(install, _install)) return;
                var sameFolders = shipped.EmbeddedFolders is null ? _basisEmbeddedFolders is null : _basisEmbeddedFolders?.SetEquals(shipped.EmbeddedFolders) == true;
                if (sameFolders && _basisDependencies.SetEquals(shipped.Dependencies)) return;
                _basisDependencies.Clear();
                _basisDependencies.UnionWith(shipped.Dependencies);
                _basisEmbeddedFolders = shipped.EmbeddedFolders is null ? null : new HashSet<string>(shipped.EmbeddedFolders, StringComparer.OrdinalIgnoreCase);
                BuildFacets();
                Refilter();
            });
        }
        catch (Exception ex) { DiagnosticLog.Write("Reading the packages that ship with Basis", ex); }
        finally
        {
            _scanningBasisDependencies = false;
            if (_rescanBasisDependencies) { _rescanBasisDependencies = false; _ = ScanBasisDependenciesAsync(); }
        }
    }

    // ===== Package lists =====

    /// <summary>Builds a package list from the current project's Basis + added packages and opens a GitHub issue to submit it.</summary>
    private async Task CreatePackageListAsync()
    {
        if (_install is null || !_install.HasProject)
        {
            SetStatus(L.Tr("packages.status.chooseProject"), StatusKind.Error);
            return;
        }
        var target = _install;

        // Basis version comes from the install's git status (already fetched for the Installs list).
        var row = _shell.InstallsVM.Installs.FirstOrDefault(r => string.Equals(r.RepoRoot, target.RepoRoot, StringComparison.OrdinalIgnoreCase));
        var branch = string.IsNullOrWhiteSpace(row?.Branch) ? null : row!.Branch;
        var commit = string.IsNullOrWhiteSpace(row?.Commit) ? null : row!.Commit;

        // Candidates = packages added on top of vanilla Basis: git deps + anything not com.unity.*.
        var candidates = new List<PackageListEntry>();
        var sources = _catalogService.AllLatest(_catalog).ToDictionary(v => v.Name, v => v.Source, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, val) in target.Manifest.Dependencies)
        {
            var isVersion = IsSemverRange(val);
            if ((isVersion && id.StartsWith("com.unity", StringComparison.OrdinalIgnoreCase)) || IsBuiltIn(id, sources.GetValueOrDefault(id))) continue;
            candidates.Add(new PackageListEntry
            {
                Id = id,
                GitUrl = isVersion ? null : val,
                Version = isVersion ? val : null,
            });
        }
        if (candidates.Count == 0)
        {
            SetStatus(L.Tr("packages.status.noAddonPackages"), StatusKind.Info);
            return;
        }

        var basisLine = L.Tr("packages.packageList.basisLine", row?.BranchCommit is { Length: > 0 } bc ? bc : L.Tr("packages.packageList.unknownCommit"), target.EditorVersion);
        var draft = await Dialogs.CreatePackageListAsync(target.DisplayName, basisLine,
            candidates.OrderByDescending(c => c.GitUrl != null).ThenBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToList());
        if (draft is null) return;

        var packageList = new PackageList
        {
            Id = Slugify(draft.Name),
            Name = draft.Name,
            Description = draft.Description,
            Author = Environment.UserName,
            BasisBranch = branch,
            BasisCommit = commit,
            Unity = target.EditorVersion,
            Icon = "🧩",
            Packages = draft.Packages,
        };

        var json = JsonSerializer.Serialize(packageList, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });

        // Local: write the package-list JSON to a file the user keeps — no submission.
        if (draft.Destination == PackageListDestination.SaveToFile)
        {
            try
            {
                var savedPath = await Dialogs.SavePackageListFileAsync(packageList.Id, json);
                if (savedPath is not null)
                    SetStatus(L.Tr("packages.status.packageListSaved", draft.Name, draft.Packages.Count, savedPath), StatusKind.Success);
            }
            catch (Exception ex) { DiagnosticLog.Write("Saving a package list file", ex); SetStatus(L.Tr("packages.status.packageListSaveFailed", ex.Message), StatusKind.Error); }
            return;
        }

        var body = "### Package list submission\n\nAdd this entry to `packages/packagelists.json`:\n\n```json\n" + json + "\n```\n";
        var url = $"https://github.com/{PackagePublishService.RegistryOwner}/{PackagePublishService.RegistryRepo}/issues/new?labels=packagelist-submission"
                + "&title=" + Uri.EscapeDataString("Add package list: " + draft.Name)
                + "&body=" + Uri.EscapeDataString(body);
        OpenUrl(url);
        SetStatus(L.Tr("packages.status.openingIssue", draft.Name, draft.Packages.Count), StatusKind.Success);
    }

    /// <summary>Browses the registry's package lists and installs the chosen one into a project.</summary>
    private async Task InstallPackageListFromRegistryAsync()
    {
        _shell.SetStatus(L.Tr("packages.status.loadingPackageLists"));
        var lists = await _packageListService.TryLoadAsync(_officialCatalogUrl);
        if (lists is null)
        {
            _shell.SetStatus(L.Tr("packages.status.noPackageLists"), StatusKind.Error, null, InstallPackageListFromRegistryAsync, "packagelists");
            return;
        }
        _shell.ClearFailure("packagelists");
        _packageListsCheck++;
        HasRegistryPackageLists = lists.Count > 0;
        if (lists.Count == 0)
        {
            _shell.SetStatus(L.Tr("packages.status.packageListsEmpty"), StatusKind.Info);
            return;
        }

        var packageList = await Dialogs.PickPackageListAsync(lists);
        if (packageList is null) return;

        var target = await PackageListTargetAsync(packageList);
        if (target is null) return;

        _shell.SetActiveInstall(target);
        await AddPackageListAsync(packageList, target);
    }

    internal async Task<IReadOnlyList<PackageList>?> RegistryPackageListsAsync(CancellationToken ct) => await _packageListService.TryLoadAsync(_officialCatalogUrl, ct);

    /// <summary>The package registry for resolving a project, read fresh because the package lists are too: a list can ask for a release
    /// published after the app started. Keeps the packages of the extra catalogs, and falls back to the loaded catalog when offline.</summary>
    public async Task<Catalog?> CatalogForSetupAsync()
    {
        var loaded = _catalog;
        var extras = loaded.Packages.Where(p => _unofficialIds.Contains(p.Key)).ToList();
        var live = await _catalogService.TryLoadAsync(string.IsNullOrWhiteSpace(_officialCatalogUrl) ? CatalogService.DefaultCatalogUrl : _officialCatalogUrl);
        if (live is null)
        {
            return loaded.Packages.Count > 0 ? loaded : null;
        }
        foreach (var (id, package) in extras)
        {
            live.Packages.TryAdd(id, package);
        }
        return live;
    }

    /// <summary>Reads a local package-list file (as saved by "Save to file") and installs its packages into a chosen project.</summary>
    private async Task InstallPackageListFromFileAsync()
    {
        var path = await Dialogs.OpenPackageListFileAsync();
        if (string.IsNullOrEmpty(path)) return;

        PackageList? packageList;
        try
        {
            var json = await File.ReadAllTextAsync(path);
            packageList = JsonSerializer.Deserialize<PackageList>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Reading a package-list file", ex);
            SetStatus(L.Tr("packages.status.packageListFileInvalid", ex.Message), StatusKind.Error);
            return;
        }

        if (packageList?.Packages is not { Count: > 0 })
        {
            SetStatus(L.Tr("packages.status.packageListFileEmpty"), StatusKind.Error);
            return;
        }

        var target = await PackageListTargetAsync(packageList);
        if (target is null) return;

        _shell.SetActiveInstall(target);
        await AddPackageListAsync(packageList, target, path);
    }

    // Inside a project's package view the project is already chosen; only ask when none is open.
    private async Task<BasisInstall?> PackageListTargetAsync(PackageList packageList)
    {
        if (_install is { HasProject: true } open)
        {
            return open;
        }
        return await _shell.ChooseInstallTargetAsync(L.Tr("shell.packageList.pickerLabel", packageList.Name, packageList.Packages.Count));
    }

    /// <summary>Adds every package in a package list to the target project's manifest (used by the package-list deep link). A project with a
    /// bpm-manifest.json takes the list as a preset instead, through Project files, so it keeps following the list.</summary>
    public Task AddPackageListAsync(PackageList packageList, BasisInstall target, string? file = null) =>
        File.Exists(BpmStore.ManifestPath(target.ProjectPath))
            ? ShowProjectFilesAsync(target, model => model.AddPresetAsync(file ?? packageList.Id))
            : ProjectWorkAsync(target, L.Tr("packages.status.addingPackageList", packageList.Name), () => AddPackageListNowAsync(packageList, target));

    private async Task AddPackageListNowAsync(PackageList packageList, BasisInstall target, bool fromQueue = false)
    {
        var key = "packagelist|" + target.ProjectPath + "|" + packageList.Id;
        if (!fromQueue)
        {
            IsBusy = true;
        }
        var planned = new List<string>();
        try
        {
            await ReloadManifestAsync(target);
            var replaced = ReplacedIn(target);
            // A list doesn't bring back a package that an installed one replaces; choosing Install on that package does.
            var plan = PackageBatchInstaller.Plan(_catalog, _catalogService, packageList.Packages, target.Manifest,
                id => IsPackagePresentInSource(target, id) || (ReferenceEquals(target, _install) && IsIncluded(id)) || !fromQueue && replaced.ContainsKey(id),
                (id, url) => AdvisoryService.Match(_advisories, id, url, null, unknownCommitMatches: false) is { Blocks: true },
                replaced.ContainsKey);
            var skipped = 0;
            foreach (var skip in plan.Skipped)
            {
                skipped++;
                switch (skip.Reason)
                {
                    case PlanSkipReason.Advised:
                    case PlanSkipReason.NeedsAdvised:
                        RefuseAdvised(target, skip.AdvisedId ?? skip.Id, skip.AdvisedUrl, skip.Reason == PlanSkipReason.Advised ? skip.Label : skip.Detail ?? skip.Id);
                        break;
                    case PlanSkipReason.Conflict:
                        SetStatus(L.Tr("packages.status.dependencyConflict", skip.Detail ?? ""), StatusKind.Error, target.DisplayName);
                        break;
                    case PlanSkipReason.Missing:
                        SetStatus(L.Tr("packages.status.cannotUpdate", skip.Label), StatusKind.Error, target.DisplayName);
                        break;
                }
            }

            // Every package installs the way its own Install button does: cloned into .basisdev/ and mounted, with the
            // same review. The clones download side by side and go into Packages/manifest.json together; a package that
            // needs more than a plain clone (a release zip, an existing copy to replace) installs on its own afterwards.
            foreach (var package in plan.Install)
            {
                if (package.Entry is not { } entry)
                {
                    var claimed = packageList.Packages.FirstOrDefault(p => string.Equals(p.Id, package.Id, StringComparison.OrdinalIgnoreCase))?.Name;
                    package.Review = Declinable(ReviewGate(target, InstallOrigin.PackageList, null, claimed));
                    continue;
                }
                package.Review = Declinable(ReviewGate(target, OriginOf(entry), entry));
                package.ResolveUrlAsync = _ => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    try
                    {
                        return entry.Url is { Length: > 0 } listedUrl ? await ResolveInstallUrlAsync(target, entry, listedUrl) : null;
                    }
                    catch (ReviewDeclinedException)
                    {
                        throw new PackageDeclinedException();
                    }
                });
            }
            planned.AddRange(plan.Install.Select(p => p.Id));
            SetPending(target, planned, true);
            var results = await new PackageBatchInstaller(_mountService).InstallAsync(target, plan.Install,
                (package, phase) =>
                {
                    if (phase == BatchPhase.Fetched)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(L.Tr("packages.status.installingNow", package.Label), StatusKind.Info, target.DisplayName));
                    }
                },
                package => !_gitService.IsAvailable || IsCheckoutPackage(target, package.Id) || target.Manifest.Dependencies.ContainsKey(package.Id) || WorkingCloneMount(target, package.Id) is not null,
                applyGate: fromQueue ? apply => _shell.Work.RunAsync(target.RepoRoot, L.Tr("packages.status.installingNow", target.DisplayName), apply) : null);
            await ReloadManifestAsync(target);

            var added = results.Where(r => r.Outcome == BatchOutcome.Added).ToList();
            foreach (var result in added)
            {
                _mountEditedIds.Remove(result.Package.Id);
                _mountEditSummaries.Remove(result.Package.Id);
            }
            SetPending(target, added.Select(r => r.Package.Id), false);
            RefreshInstalled();
            foreach (var result in added)
            {
                if (result.Package.Entry is not { } entry)
                {
                    continue;
                }
                NoteInstalled(target, entry);
                var message = UpmGitUrl.Parse(result.Url) is { Ref: null }
                    ? L.Tr("packages.status.installedDefaultBranch", entry.DisplayName, target.DisplayName)
                    : L.Tr("packages.status.installedCloned", entry.DisplayName, target.DisplayName);
                ReportWithServerSide(message, entry, target, await SyncServerSideAsync(target, entry, result.Url ?? ""), () => RetryInstall(entry, target));
                if (result.Package.Direct)
                {
                    OfferDependencies(target, entry.Name);
                }
            }

            async Task InstallRestAsync()
            {
                foreach (var result in results.Where(r => r.Outcome != BatchOutcome.Added))
                {
                    var package = result.Package;
                    try
                    {
                        if (result.Outcome == BatchOutcome.Declined)
                        {
                            SetStatus(L.Tr("packages.status.reviewDeclined", package.Label), StatusKind.Info, target.DisplayName, key: QueueKey(target, package.Id));
                            skipped += package.Direct ? 1 : 0;
                            continue;
                        }
                        if (package.Entry is not { } entry)
                        {
                            var claimed = packageList.Packages.FirstOrDefault(p => string.Equals(p.Id, package.Id, StringComparison.OrdinalIgnoreCase))?.Name;
                            if (result.Outcome == BatchOutcome.Failed)
                            {
                                SetStatus(L.Tr("packages.status.installError", result.Message ?? ""), StatusKind.Error, target.DisplayName, key: QueueKey(target, package.Id));
                                skipped++;
                            }
                            else if (await InstallFromUrlNowAsync(target, package.Id, package.Label, result.Url ?? package.GitUrl ?? "", InstallOrigin.PackageList, claimedName: claimed))
                            {
                                BasisPackagesStore.MarkDirect(target.Layout, package.Id);
                            }
                            else
                            {
                                skipped++;
                            }
                            continue;
                        }
                        await InstallCuratedAsync(target, entry, package.Direct ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                        await ReloadManifestAsync(target);
                        if (!target.Manifest.Dependencies.ContainsKey(entry.Name))
                        {
                            skipped += package.Direct ? 1 : 0;
                            continue;
                        }
                        NoteInstalled(target, entry);
                        foreach (var dependent in package.NeededBy)
                        {
                            BasisPackagesStore.MarkNeededBy(target.Layout, entry.Name, dependent, installedForIt: !package.Direct);
                        }
                    }
                    finally
                    {
                        SetPending(target, new[] { package.Id }, false);
                    }
                }
            }
            if (fromQueue && results.Any(r => r.Outcome != BatchOutcome.Added))
            {
                await _shell.Work.RunAsync(target.RepoRoot, L.Tr("packages.status.installingNow", target.DisplayName), InstallRestAsync);
            }
            else
            {
                await InstallRestAsync();
            }
            PackageBatchInstaller.MarkPresentDependencies(target, plan, results);

            RefreshInstalled();
            if (fromQueue)
            {
                return;
            }
            await RemoveReplacedNowAsync(target, plan.Install.Select(p => p.Id).ToList());
            var skipNote = skipped > 0 ? L.Tr("packages.status.skipNote", skipped) : "";
            _shell.ClearFailure(key);
            SetStatus(L.Tr("packages.status.addedPackageList", packageList.Name, packageList.Packages.Count, skipNote, target.DisplayName),
                skipped > 0 ? StatusKind.Info : StatusKind.Success, target.DisplayName);
        }
        catch (Exception ex) when (!fromQueue)
        {
            DiagnosticLog.Write("Installing a package list", ex);
            SetStatus(L.Tr("packages.status.packageListInstallFailed", ex.Message), StatusKind.Error, target.DisplayName, () => AddPackageListAsync(packageList, target), key);
        }
        finally
        {
            SetPending(target, planned, false);
            if (!fromQueue)
            {
                IsBusy = false;
            }
        }
    }

    // A review the user turned down ends that package's part of a batch install, not the whole batch.
    private static Func<PackageReview, Task<bool>> Declinable(Func<PackageReview, Task<bool>> review) => async r =>
    {
        try
        {
            return await review(r);
        }
        catch (ReviewDeclinedException)
        {
            throw new PackageDeclinedException();
        }
    };

    private static string Slugify(string s)
    {
        var slug = new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        slug = slug.Trim('-');
        return slug.Length == 0 ? "packagelist" : slug;
    }

    private static void OpenUrl(string url) => ExternalLink.Open(url);
}

public sealed partial class PackageRow : ObservableObject
{
    public PackageRow(CatalogPackageVersion entry, string? installedVersion, bool isUnofficial = false,
        bool isMounted = false, string? mountFolder = null, bool mountedHasEdits = false, string? mountOriginalValue = null,
        bool isEmbedded = false, string? embeddedVersion = null, bool isIncluded = false, bool fromCheckout = false, bool isBasisPackage = false)
    {
        IsBasisPackage = isBasisPackage;
        Entry = entry;
        InstalledVersion = installedVersion;
        IsUnofficial = isUnofficial;
        IsMounted = isMounted;
        MountFolder = mountFolder;
        _mountedHasEdits = mountedHasEdits;
        MountOriginalValue = mountOriginalValue;
        IsEmbedded = isEmbedded;
        IsIncluded = isIncluded;
        FromCheckout = fromCheckout;
        EmbeddedVersion = embeddedVersion;
    }

    public CatalogPackageVersion Entry { get; }
    public string? InstalledVersion { get; }
    public bool IsUnofficial { get; }
    public bool IsMounted { get; }
    public bool IsEmbedded { get; }
    public bool IsIncluded { get; }
    // Mounted by BPM from one of the project's checkouts, so it moves with that checkout and isn't managed per package.
    public bool FromCheckout { get; }
    // A package from the Basis checkout of a BPM project: Remove takes it out of Packages/manifest.json and keeps its files, Install puts it back.
    public bool IsBasisPackage { get; }
    private bool CanTurnOff => IsBasisPackage && FromCheckout;
    public string? EmbeddedVersion { get; }
    // The mounted working-clone folder (Packages/<id> or .basisdev/<id>); null when not mounted.
    public string? MountFolder { get; }
    // The manifest line the mount was cloned from (git URL + ref) — the version source while mounted,
    // since the live manifest points at the local folder, not the pinned release.
    public string? MountOriginalValue { get; }
    public bool HasMountFolder => !string.IsNullOrWhiteSpace(MountFolder);

    // Uncommitted edits in the mounted working clone, and accidental Library/PackageCache edits — both
    // observable, set by a background scan after the list is built, so the row re-tints amber live.
    private bool _mountedHasEdits;
    public bool MountedHasEdits
    {
        get => _mountedHasEdits;
        set { if (SetField(ref _mountedHasEdits, value)) { OnPropertyChanged(nameof(IsChanged)); OnPropertyChanged(nameof(MountedStateLabel)); OnPropertyChanged(nameof(MountedHint)); OnPropertyChanged(nameof(AddedByYouHint)); } }
    }
    private string? _mountedEditsSummary;
    public string? MountedEditsSummary
    {
        get => _mountedEditsSummary;
        set { if (SetField(ref _mountedEditsSummary, value)) { OnPropertyChanged(nameof(MountedHint)); OnPropertyChanged(nameof(AddedByYouHint)); } }
    }
    private bool _hasDrift;
    public bool HasDrift
    {
        get => _hasDrift;
        set { if (SetField(ref _hasDrift, value)) OnPropertyChanged(nameof(IsChanged)); }
    }
    // The row goes amber when the local copy has changes (a dirty mount or cache drift).
    public bool IsChanged => MountedHasEdits || HasDrift;
    private bool _canSubmitPr;
    public bool CanSubmitPr
    {
        get => _canSubmitPr;
        set => SetField(ref _canSubmitPr, value);
    }

    public string DisplayName => Entry.DisplayName;
    public string Name => Entry.Name;
    public string Version => Entry.Version;
    public string Description => Entry.Description;
    public bool IsInstalled => IsEmbedded || !string.IsNullOrEmpty(InstalledVersion);
    public bool IsNotInstalled => !IsInstalled;
    // A mounted package's live manifest value is a local folder ("file:" or nothing), so read its version
    // from the git URL it was cloned from; an unmounted package reads it straight from the manifest.
    public string? InstalledLabel => IsEmbedded
        ? (string.IsNullOrWhiteSpace(EmbeddedVersion) ? L.Tr("packages.state.included") : EmbeddedVersion)
        : VersionLabelFor(IsMounted ? MountOriginalValue : InstalledVersion);

    private static string? VersionLabelFor(string? manifestValue)
    {
        if (string.IsNullOrEmpty(manifestValue) || manifestValue.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        var git = UpmGitUrl.Parse(manifestValue);
        if (git is not null) return git.Ref ?? L.Tr("packages.version.defaultBranch");
        return manifestValue;
    }
    public bool HasInstalledVersion => !string.IsNullOrEmpty(InstalledLabel);
    public string InstalledVersionText => L.Tr("packages.version.installed", InstalledLabel ?? "");
    // Install clones the package into the project, so an installed package is normally also mounted for
    // editing. "In the project" (installed or mounted) can be updated, re-versioned, and removed; only a
    // package that's neither shows the Install button. A mounted clone also offers Open folder / Submit PR
    // and goes amber once it has local edits.
    public bool IsAvailableToInstall => !IsInstalled && !IsMounted;
    private bool IsReadOnly => IsEmbedded || IsIncluded || FromCheckout;

    // Where an installed package came from, shown as one pill on the row: Basis's own checkout, another BPM checkout,
    // or the user (a git dependency or an editable clone). Packages included with Basis keep their own pill.
    public bool ShowsFromBasis => CanTurnOff;
    public bool ShowsFromCheckout => FromCheckout && !IsBasisPackage;
    public bool ShowsAddedByYou => !IsReadOnly && (IsInstalled || IsMounted);
    public bool ShowsIncluded => IsIncluded && !CanTurnOff;
    public string AddedByYouHint => IsMounted ? MountedHint : L.Tr("packages.tooltip.addedByYou");
    public string RemoveLabel => CanTurnOff ? L.Tr("packages.button.turnOff") : L.Tr("packages.button.uninstall");
    public string RemoveTip => CanTurnOff ? L.Tr("packages.tooltip.turnOff") : L.Tr("packages.tooltip.remove");

    // Install-queue state (set by the VM): a queued/installing row keeps its Install button visible but
    // disabled, relabels it "Queued…" / "Installing…", and shows a progress bar — so pressing Install on
    // one package doesn't grey out the others.
    private bool _installPending;
    public bool InstallPending
    {
        get => _installPending;
        set { if (SetField(ref _installPending, value)) { OnPropertyChanged(nameof(CanClickInstall)); OnPropertyChanged(nameof(InstallButtonLabel)); } }
    }
    private bool _installingNow;
    public bool InstallingNow
    {
        get => _installingNow;
        set { if (SetField(ref _installingNow, value)) OnPropertyChanged(nameof(InstallButtonLabel)); }
    }
    private bool _isWorking;
    public bool IsWorking
    {
        get => _isWorking;
        set { if (SetField(ref _isWorking, value)) { OnPropertyChanged(nameof(IsIdle)); OnPropertyChanged(nameof(CanClickInstall)); } }
    }
    public bool IsIdle => !_isWorking;
    // Set while a package list or a dependency install is going to add this package: the button reads Pending until it's in.
    private bool _pendingInstall;
    public bool PendingInstall
    {
        get => _pendingInstall;
        set { if (SetField(ref _pendingInstall, value)) { OnPropertyChanged(nameof(CanClickInstall)); OnPropertyChanged(nameof(InstallButtonLabel)); } }
    }
    public bool CanClickInstall => !InstallPending && !PendingInstall && !_isWorking;
    public string InstallButtonLabel =>
        InstallingNow ? L.Tr("packages.button.installing")
        : InstallPending || PendingInstall ? L.Tr("packages.row.pending")
        : L.Tr("packages.button.install");

    public bool CanUpdate => !IsReadOnly && (IsInstalled || IsMounted) && UpdateAvailable;
    public bool CanRemove => !IsReadOnly && (IsInstalled || IsMounted) || CanTurnOff;
    // Installed straight from git (there's a URL to clone) and not already mounted → can be mounted for editing.
    public bool CanMountToEdit => !IsReadOnly && IsInstalled && !IsMounted && InstalledVersion is not null && UpmGitUrl.Parse(InstalledVersion) is not null;
    public bool CanChooseVersion => !IsReadOnly && HasGit;
    public string MountedLabel => L.Tr("packages.state.mounted");
    // The inline mounted pill: "Locally mounted", or "Local edits" once the working clone is dirty.
    public string MountedStateLabel => MountedHasEdits ? L.Tr("packages.state.mountedEdited") : L.Tr("packages.state.mounted");
    public string MountedHint => string.IsNullOrEmpty(MountedEditsSummary) ? L.Tr("packages.mounted.hint") : L.Tr("packages.tooltip.mountedEdits", MountedEditsSummary);
    public string ButtonLabel => IsInstalled ? L.Tr("packages.button.update") : L.Tr("packages.button.install");
    public string Author => Entry.Author?.Name ?? "";
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Entry.Author?.Name);
    public string? Unity => Entry.Unity;
    public bool HasUnity => !string.IsNullOrWhiteSpace(Entry.Unity);
    public string? License => Entry.License;
    public bool HasLicense => !string.IsNullOrWhiteSpace(Entry.License);
    // Registry metadata surfaced on the row: a category pill and (when known) a GitHub star count.
    public string? Category => Entry.Category;
    public bool HasCategory => !string.IsNullOrWhiteSpace(Entry.Category);
    public IReadOnlyList<string> SourceLabels => PackagesViewModel.SourcesOf(Entry.Source, Entry.Sources).Select(PackagesViewModel.SourceLabel).ToList();
    public bool HasSources => SourceLabels.Count > 0;
    public bool IsServerPackage => Entry.Server;
    public int Stars => Entry.Stars;
    public string StarsText => Entry.Stars.ToString("N0");
    public bool HasStars => Entry.Stars > 0;
    public string Owner => Entry.Author?.Name is { Length: > 0 } author && !string.IsNullOrWhiteSpace(author) ? author.Trim() : PackagesViewModel.OwnerOf(Entry.Name);
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName.TrimStart()[..1].ToUpperInvariant();
    // Icon-tile glyph: the package's registry emoji when set, else its initial letter.
    public string TileGlyph => string.IsNullOrWhiteSpace(Entry.Icon) ? Initial : Entry.Icon!.Trim();
    public bool HasGit => !IsReadOnly && !string.IsNullOrWhiteSpace(Entry.Url);
    public string? GitUrl => Entry.Url;
    public bool HasGitUrl => !IsEmbedded && !string.IsNullOrWhiteSpace(Entry.Url);
    public bool HasDependencies => Entry.Dependencies is { Count: > 0 };
    public IReadOnlyList<string> DependencyList =>
        Entry.Dependencies?.Select(d => $"{d.Key}  {d.Value}").ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
    public string DependencySummary => string.Join("      ·      ", DependencyList);
    public string? Link => Entry.Link;
    public bool HasLink => !string.IsNullOrWhiteSpace(Entry.Link);
    public string LinkTooltip => L.Tr("packages.tooltip.website", Entry.Link ?? "");
}

/// <summary>One Source/Category filter chip: a label, a live count, and whether it's the active pick.</summary>
public sealed class FacetChip : ObservableObject
{
    public FacetChip(string kind, string key, string label, int count)
    {
        Kind = kind; Key = key; Label = label; Count = count;
    }
    public string Kind { get; }   // "source" | "category" — which facet row this chip belongs to
    public string Key { get; }    // the value to filter by ("all", "official", "Rendering", …)
    public string Label { get; }
    public int Count { get; }
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }
}

/// <summary>One entry in the sort dropdown: a stable key and its localized label.</summary>
public sealed record SortOption(string Key, string Label);
