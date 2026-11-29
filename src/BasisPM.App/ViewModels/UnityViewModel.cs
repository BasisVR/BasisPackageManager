using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using BasisPM.App.Localization;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed class UnityViewModel : ObservableObject
{
    private readonly UnityHubService _hubService;
    private readonly UnityReleaseService _releaseService;
    private readonly UserSettingsService _settingsService;
    private readonly UnityEditorLocator _locator;
    private readonly MainWindowViewModel _shell;

    private string _hubStatus = "";
    private bool _isBusy;
    private bool _isLoadingReleases;
    private UnityReleaseRow? _selectedRelease;
    private string _streamFilter = "All";
    private string _requiredVersion = "";
    private bool _editorsListed;
    private InstalledEditor? _selectedEditor;
    private string? _editorOptionsVersion;

    public ObservableCollection<InstalledEditor> InstalledEditors { get; } = new();
    public ObservableCollection<ModuleOption> ModuleOptions { get; } = new();
    public ObservableCollection<ModuleOption> EditorModuleOptions { get; } = new();
    public ObservableCollection<UnityReleaseRow> AvailableReleases { get; } = new();
    public ObservableCollection<string> StreamFilters { get; } = new() { "All", "LTS", "SUPPORTED", "TECH", "BETA", "ALPHA" };

    private readonly List<UnityRelease> _allReleases = new();

    public string HubStatus { get => _hubStatus; set => SetField(ref _hubStatus, value); }
    public bool IsBusy { get => _isBusy; set => SetField(ref _isBusy, value); }
    public bool IsLoadingReleases { get => _isLoadingReleases; set => SetField(ref _isLoadingReleases, value); }

    public UnityReleaseRow? SelectedRelease
    {
        get => _selectedRelease;
        set { if (SetField(ref _selectedRelease, value)) RefreshModuleOptions(); }
    }

    public string StreamFilter
    {
        get => _streamFilter;
        set { if (SetField(ref _streamFilter, value)) ApplyFilter(); }
    }

    public string RequiredVersion
    {
        get => _requiredVersion;
        private set
        {
            if (SetField(ref _requiredVersion, value))
            {
                OnPropertyChanged(nameof(HasRequiredVersion));
                OnPropertyChanged(nameof(RequiredVersionNote));
                RaiseRequiredState();
            }
        }
    }

    public bool HasRequiredVersion => !string.IsNullOrEmpty(_requiredVersion) && _requiredVersion != "unknown";

    public string RequiredVersionNote => HasRequiredVersion
        ? L.Tr("unity.status.requiredVersionNote", _requiredVersion)
        : "";

    public bool RequiredVersionInstalled => HasRequiredVersion && InstalledEditors.Any(e => string.Equals(e.Version, _requiredVersion, StringComparison.OrdinalIgnoreCase));
    public bool ShowRequiredVersionNote => HasRequiredVersion && _editorsListed && !RequiredVersionInstalled;
    public string RequiredInstalledNote => RequiredVersionInstalled ? L.Tr("unity.status.requiredVersionInstalled", _requiredVersion) : "";

    private void RaiseRequiredState()
    {
        OnPropertyChanged(nameof(RequiredVersionInstalled));
        OnPropertyChanged(nameof(ShowRequiredVersionNote));
        OnPropertyChanged(nameof(RequiredInstalledNote));
    }

    // The editor picked in the installed-editors dropdown; Uninstall/Remove acts on this one.
    public InstalledEditor? SelectedEditor
    {
        get => _selectedEditor;
        set
        {
            if (SetField(ref _selectedEditor, value))
            {
                OnPropertyChanged(nameof(HasSelectedEditor));
                OnPropertyChanged(nameof(SelectedEditorIsManual));
                OnPropertyChanged(nameof(SelectedEditorIsHub));
                RefreshEditorModuleOptions();
            }
        }
    }
    public bool HasSelectedEditor => _selectedEditor is not null;
    // A manually-added editor is "removed" (forgotten); a Hub-installed one is "uninstalled" (deleted).
    public bool SelectedEditorIsManual => _selectedEditor?.IsManual ?? false;
    public bool SelectedEditorIsHub => _selectedEditor is not null && !_selectedEditor.IsManual;
    public bool HasInstalledEditors => InstalledEditors.Count > 0;

    public void SetRequiredVersion(string? version)
    {
        RequiredVersion = version ?? "";
        TrySelectRequired();
    }

    private void TrySelectRequired()
    {
        if (!HasRequiredVersion || RequiredVersionInstalled || AvailableReleases.Count == 0) return;
        var match = AvailableReleases.FirstOrDefault(r => string.Equals(r.Release.Version, _requiredVersion, StringComparison.OrdinalIgnoreCase));
        if (match is not null) SelectedRelease = match;
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand InstallCommand { get; }
    public RelayCommand ReloadReleasesCommand { get; }
    public RelayCommand InstallModulesCommand { get; }
    public RelayCommand AddEditorCommand { get; }
    public RelayCommand<InstalledEditor> RemoveEditorCommand { get; }

    public UnityViewModel(UnityHubService hubService, UnityReleaseService releaseService, UserSettingsService settingsService, MainWindowViewModel shell)
    {
        _hubService = hubService;
        _releaseService = releaseService;
        _settingsService = settingsService;
        _locator = new UnityEditorLocator();
        _shell = shell;
        RefreshCommand = new RelayCommand(RefreshAsync);
        InstallCommand = new RelayCommand(InstallAsync);
        ReloadReleasesCommand = new RelayCommand(LoadReleasesAsync);
        InstallModulesCommand = new RelayCommand(InstallSelectedEditorModulesAsync);
        AddEditorCommand = new RelayCommand(AddEditorFromFolderAsync);
        RemoveEditorCommand = new RelayCommand<InstalledEditor>(RemoveManualAsync);
        RefreshModuleOptions();
        RefreshEditorModuleOptions();
        InstalledEditors.CollectionChanged += (_, _) =>
        {
            _editorsListed = true;
            RaiseRequiredState();
        };
    }

    public async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            var settings = await _settingsService.LoadAsync();
            var hub = _hubService.FindHubPath(settings.UnityHubPath);
            var cli = _hubService.FindCliPath();
            HubStatus = cli is not null ? L.Tr("unity.status.cliPath", cli) : hub is null ? L.Tr("unity.status.hubNotDetected") : L.Tr("unity.status.hubPath", hub);

            var list = await _hubService.ListInstalledAsync(settings.UnityHubPath);
            InstalledEditors.Clear();
            foreach (var e in list) InstalledEditors.Add(e);
            MergeManualEditors(settings);
            OnPropertyChanged(nameof(HasInstalledEditors));
            // Default the dropdown to the editor the active project needs, else the first installed.
            SelectedEditor = InstalledEditors.FirstOrDefault(e => string.Equals(e.Version, _requiredVersion, StringComparison.OrdinalIgnoreCase))
                             ?? InstalledEditors.FirstOrDefault();
            if (InstalledEditors.Count == 0 && (hub is not null || cli is not null))
                HubStatus += L.Tr("unity.status.noEditorsInstalled");

            if (_allReleases.Count == 0)
                await LoadReleasesAsync();
            else
                ApplyFilter();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Refreshing Unity Hub installations", ex);
            HubStatus = L.Tr("unity.status.error", ex.Message);
        }
        finally { IsBusy = false; }
    }

    public async Task LoadReleasesAsync()
    {
        IsLoadingReleases = true;
        try
        {
            var fetched = await _releaseService.FetchAllAsync("6000");
            _allReleases.Clear();
            _allReleases.AddRange(fetched);
            RefreshEditorModuleOptions();
            ApplyFilter();
            TrySelectRequired();
            SelectedRelease ??= AvailableReleases.FirstOrDefault(r => !r.IsInstalled && r.Release.Recommended)
                ?? AvailableReleases.FirstOrDefault(r => !r.IsInstalled)
                ?? AvailableReleases.FirstOrDefault();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Loading available Unity releases", ex);
            _shell.SetStatus(L.Tr("unity.status.fetchReleasesFailed", ex.Message), StatusKind.Error, null, LoadReleasesAsync, "unityreleases");
        }
        finally { IsLoadingReleases = false; }
    }

    private void ApplyFilter()
    {
        var installedSet = new HashSet<string>(InstalledEditors.Select(e => e.Version), StringComparer.Ordinal);
        var previouslySelected = SelectedRelease?.Release.Version;

        AvailableReleases.Clear();
        IEnumerable<UnityRelease> source = _allReleases;
        if (!string.Equals(StreamFilter, "All", StringComparison.OrdinalIgnoreCase))
            source = source.Where(r => string.Equals(r.Stream, StreamFilter, StringComparison.OrdinalIgnoreCase));
        foreach (var r in source)
            AvailableReleases.Add(new UnityReleaseRow(r, installedSet.Contains(r.Version)));

        if (previouslySelected is not null)
            SelectedRelease = AvailableReleases.FirstOrDefault(r => r.Release.Version == previouslySelected);
    }

    private async Task InstallAsync()
    {
        if (SelectedRelease is null)
        {
            _shell.SetStatus(L.Tr("unity.status.pickReleaseFirst"), StatusKind.Error);
            return;
        }
        if (SelectedRelease.IsInstalled)
        {
            _shell.SetStatus(L.Tr("unity.status.alreadyInstalled", SelectedRelease.Release.Version), StatusKind.Error);
            return;
        }

        await InstallEditorAsync(SelectedRelease.Release, ModuleOptions.Where(m => m.Selected).Select(m => m.Name).ToList());
    }

    public async Task<bool> InstallRequiredEditorAsync(string version)
    {
        if (_allReleases.Count == 0)
        {
            await LoadReleasesAsync();
        }
        var release = _allReleases.FirstOrDefault(r => string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase)) ?? new UnityRelease { Version = version };
        var offered = _allReleases.Contains(release) ? UnityBuildModules.OfferedFor(release, Platform.Current, RuntimeInformation.OSArchitecture) : UnityBuildModules.Fallback(Platform.Current, version);
        return await InstallEditorAsync(release, UnityBuildModules.Preselected(Platform.Current, offered));
    }

    public static string InstallFailureText(UnityInstallResult result) =>
        result.HubNeedsCli ? L.Tr("unity.status.hubNeedsCli")
        : string.IsNullOrWhiteSpace(result.Error) ? L.Tr("unity.status.installFailed", result.ExitCode)
        : L.Tr("unity.status.installFailedWhy", result.Error, result.ExitCode);

    private async Task<bool> InstallEditorAsync(UnityRelease release, IReadOnlyList<string> modules)
    {
        var key = "unityeditor|" + release.Version;
        Task Retry() => InstallEditorAsync(release, modules);
        var installed = false;
        IsBusy = true;
        Guid activity = default;
        try
        {
            var installingText = L.Tr("unity.status.installing", release.Version);
            _shell.SetStatus(installingText);
            activity = _shell.BeginActivity(installingText);
            var settings = await _settingsService.LoadAsync();
            var result = await _hubService.InstallEditorAsync(release.Version, release.ShortRevision, modules, settings.UnityHubPath);
            installed = result.Succeeded;
            if (installed)
            {
                _shell.SetStatus(L.Tr("unity.status.installed", release.Version), StatusKind.Success, null, key: key);
            }
            else
            {
                _shell.SetStatus(InstallFailureText(result), StatusKind.Error, null, Retry, key);
            }
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Installing the selected Unity editor", ex);
            _shell.SetStatus(L.Tr("unity.status.installError", ex.Message), StatusKind.Error, null, Retry, key);
        }
        finally
        {
            IsBusy = false;
            if (activity != default) _shell.EndActivity(activity);
        }
        return installed;
    }

    private async Task InstallSelectedEditorModulesAsync()
    {
        var editor = SelectedEditor;
        if (editor is null || editor.IsManual) return;
        var modules = EditorModuleOptions.Where(m => m.Selected && !m.Installed).Select(m => m.Name).ToList();
        if (modules.Count == 0)
        {
            _shell.SetStatus(L.Tr("unity.status.noModulesSelected"), StatusKind.Error);
            return;
        }

        await InstallModulesAsync(editor.Version, modules, editor.Architecture);
    }

    private async Task InstallModulesAsync(string version, IReadOnlyList<string> modules, string? architecture)
    {
        var key = "unitymodules|" + version;
        Task Retry() => InstallModulesAsync(version, modules, architecture);
        IsBusy = true;
        Guid activity = default;
        try
        {
            var installingText = L.Tr("unity.status.installingModules", version);
            _shell.SetStatus(installingText);
            activity = _shell.BeginActivity(installingText);
            var settings = await _settingsService.LoadAsync();
            var result = await _hubService.InstallModulesAsync(version, modules, settings.UnityHubPath, architecture: architecture);
            if (result.Succeeded)
            {
                _shell.SetStatus(L.Tr("unity.status.modulesInstalled", version), StatusKind.Success, null, key: key);
                _editorOptionsVersion = null;
            }
            else
                _shell.SetStatus(result.HubNeedsCli ? L.Tr("unity.status.hubNeedsCli") : string.IsNullOrWhiteSpace(result.Error) ? L.Tr("unity.status.modulesFailed", result.ExitCode) : L.Tr("unity.status.installFailedWhy", result.Error, result.ExitCode), StatusKind.Error, null, Retry, key);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Installing Unity editor modules", ex);
            _shell.SetStatus(L.Tr("unity.status.modulesError", ex.Message), StatusKind.Error, null, Retry, key);
        }
        finally
        {
            IsBusy = false;
            if (activity != default) _shell.EndActivity(activity);
        }
    }

    private void RefreshModuleOptions()
    {
        var offered = _selectedRelease?.Release is { } release ? UnityBuildModules.OfferedFor(release, Platform.Current, RuntimeInformation.OSArchitecture) : UnityBuildModules.Fallback(Platform.Current, null);
        SetOptions(ModuleOptions, offered, UnityBuildModules.Preselected(Platform.Current, offered));
    }

    private void RefreshEditorModuleOptions()
    {
        var version = _selectedEditor?.Version;
        var release = version is null ? null : _allReleases.FirstOrDefault(r => string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase));
        var offered = release is null ? UnityBuildModules.Fallback(Platform.Current, version) : UnityBuildModules.OfferedFor(release, Platform.Current, RuntimeInformation.OSArchitecture);
        var installed = _selectedEditor is { IsManual: false } editor ? UnityBuildModules.InstalledFor(editor.Path).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        var kept = string.Equals(_editorOptionsVersion, version, StringComparison.OrdinalIgnoreCase)
            ? EditorModuleOptions.Where(o => o.Selected && !o.Installed).Select(o => o.Name).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        _editorOptionsVersion = version;
        EditorModuleOptions.Clear();
        foreach (var id in offered)
        {
            EditorModuleOptions.Add(new ModuleOption(id, kept.Contains(id), installed.Contains(id)));
        }
    }

    private static void SetOptions(ObservableCollection<ModuleOption> options, IReadOnlyList<string> offered, IReadOnlyList<string> ticked)
    {
        if (offered.SequenceEqual(options.Select(o => o.Name))) return;
        var previous = options.ToDictionary(o => o.Name, o => o.Selected, StringComparer.Ordinal);
        options.Clear();
        foreach (var id in offered) options.Add(new ModuleOption(id, previous.TryGetValue(id, out var selected) ? selected : ticked.Contains(id)));
    }

    // Fold the user's hand-added editors into the list, skipping any the Hub already reports
    // (same version or same folder) so nothing shows twice.
    private void MergeManualEditors(UserSettings settings)
    {
        foreach (var m in settings.ManualEditors)
        {
            if (string.IsNullOrWhiteSpace(m.Path)) continue;
            if (InstalledEditors.Any(e => string.Equals(e.Version, m.Version, StringComparison.OrdinalIgnoreCase)
                                          || Platform.PathsEqual(e.Path, m.Path)))
                continue;
            InstalledEditors.Add(m.ToInstalledEditor());
        }
    }

    // "Add from folder" — the no-Hub path: point at a Unity editor folder, detect its version, persist it.
    private async Task AddEditorFromFolderAsync()
    {
        var window = GetMainWindow();
        if (window is null) return;

        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.Tr("unity.picker.selectEditorFolder"),
            AllowMultiple = false,
        });
        var picked = folders?.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(picked)) return;

        if (!_locator.TryResolve(picked, out var editor))
        {
            _shell.SetStatus(L.Tr("unity.status.editorNotDetected"), StatusKind.Error);
            return;
        }

        var settings = await _settingsService.LoadAsync();
        if (settings.ManualEditors.Any(m => Platform.PathsEqual(m.Path, editor.Path)))
        {
            _shell.SetStatus(L.Tr("unity.status.editorAlreadyAdded", editor.Version), StatusKind.Info);
            return;
        }
        settings.ManualEditors.Add(new ManualUnityEditor { Version = editor.Version, Path = editor.Path });
        await _settingsService.SaveAsync(settings);
        _shell.SetStatus(L.Tr("unity.status.editorAdded", editor.Version), StatusKind.Success);
        await RefreshAsync();
    }

    // Forget a hand-added editor. Only its list entry goes — the actual Unity install is never touched.
    private async Task RemoveManualAsync(InstalledEditor? editor)
    {
        if (editor is null || !editor.IsManual) return;
        var settings = await _settingsService.LoadAsync();
        var removed = settings.ManualEditors.RemoveAll(m => Platform.PathsEqual(m.Path, editor.Path));
        if (removed > 0)
        {
            await _settingsService.SaveAsync(settings);
            _shell.SetStatus(L.Tr("unity.status.editorRemoved", editor.Version), StatusKind.Success);
        }
        await RefreshAsync();
    }

    private static Window? GetMainWindow() =>
        Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d ? d.MainWindow : null;
}

public sealed class UnityReleaseRow : ObservableObject
{
    private bool _isInstalled;
    public UnityRelease Release { get; }
    public bool IsInstalled { get => _isInstalled; set => SetField(ref _isInstalled, value); }

    public UnityReleaseRow(UnityRelease release, bool isInstalled)
    {
        Release = release;
        _isInstalled = isInstalled;
    }
}

public sealed class ModuleOption : ObservableObject
{
    private bool _selected;
    public string Name { get; }
    public bool Installed { get; }
    public bool CanChange => !Installed;
    public bool Selected { get => _selected; set => SetField(ref _selected, value); }
    public ModuleOption(string name, bool selected, bool installed = false) { Name = name; Installed = installed; _selected = selected || installed; }
}
