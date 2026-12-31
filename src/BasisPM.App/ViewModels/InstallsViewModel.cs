using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BasisPM.App.Localization;
using BasisPM.App.Views;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed partial class InstallsViewModel : ObservableObject
{
    private readonly UserSettingsService _settingsService;
    private readonly BasisInstallService _installService;
    private readonly GitService _git;
    private readonly BasisUpdateService _updates;
    private readonly BasisPartsService _parts;
    private readonly ProjectService _projects;
    private readonly MainWindowViewModel _shell;

    private InstallRow? _activeRow;
    private bool _checkingBasis;
    private bool _recheckBasis;

    public ObservableCollection<InstallRow> Installs { get; } = new();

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
            SetSortDescending(DefaultDescending(value.Key));
            ApplySort();
            _ = PersistSortAsync();
        }
    }
    private bool _sortDescending;
    public bool SortDescending => _sortDescending;
    public string SortOrderLabel => L.Tr(_sortDescending ? "sort.order.descending" : "sort.order.ascending");
    public RelayCommand ToggleSortOrderCommand { get; }

    /// <summary>The project the Manage Project window works on.</summary>
    public InstallRow? ActiveRow => _activeRow;

    public RelayCommand AddExistingCommand { get; }
    public RelayCommand FindProjectsCommand { get; }
    public RelayCommand NewProjectCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand UpdateAllCommand { get; }
    public RelayCommand<InstallRow> ChangeBranchCommand { get; }
    public RelayCommand<InstallRow> UpdateBasisCommand { get; }
    public RelayCommand<InstallRow> CheckUpdatesCommand { get; }
    public RelayCommand<InstallRow> OpenInUnityCommand { get; }
    public RelayCommand<InstallRow> OpenFolderCommand { get; }
    public RelayCommand<InstallRow> ManagePackagesCommand { get; }
    public RelayCommand<InstallRow> RemoveCommand { get; }
    public RelayCommand<InstallRow> DeleteCommand { get; }
    public RelayCommand<InstallRow> SetActiveCommand { get; }
    public RelayCommand<InstallRow> BackupCommand { get; }
    public RelayCommand<InstallRow> BasisChangesCommand { get; }
    public RelayCommand<InstallRow> PartsCommand { get; }

    public InstallsViewModel(UserSettingsService settingsService, BasisInstallService installService, GitService git, BasisUpdateService updates, MainWindowViewModel shell, ProjectService? projects = null)
    {
        _settingsService = settingsService;
        _installService = installService;
        _git = git;
        _updates = updates;
        _projects = projects ?? ProjectService.Default;
        _parts = new BasisPartsService(git);
        _shell = shell;

        AddExistingCommand = new RelayCommand(AddExistingAsync);
        FindProjectsCommand = new RelayCommand(FindProjectsAsync);
        NewProjectCommand = new RelayCommand(NewProjectAsync);
        RefreshCommand = new RelayCommand(RefreshAsync);
        UpdateAllCommand = new RelayCommand(() => UpdateAllAsync(BasisPM.App.Services.Dialogs.ConfirmAsync));
        ChangeBranchCommand = new RelayCommand<InstallRow>(r => r is null ? Task.CompletedTask : ChangeBranchQueuedAsync(r));
        UpdateBasisCommand = new RelayCommand<InstallRow>(r => r is null ? Task.CompletedTask : UpdateBasisQueuedAsync(r, null));
        CheckUpdatesCommand = new RelayCommand<InstallRow>(r => r is null ? Task.CompletedTask : CheckRemoteQueuedAsync(r));
        OpenInUnityCommand = new RelayCommand<InstallRow>(OpenInUnity);
        OpenFolderCommand = new RelayCommand<InstallRow>(r => { if (r is not null) BasisPM.App.Services.ExternalLink.OpenFolder(r.RepoRoot); });
        ManagePackagesCommand = new RelayCommand<InstallRow>(r => Activate(r, "project"));
        RemoveCommand = new RelayCommand<InstallRow>(RemoveAsync);
        DeleteCommand = new RelayCommand<InstallRow>(DeleteAsync);
        SetActiveCommand = new RelayCommand<InstallRow>(r => Activate(r, null));
        BackupCommand = new RelayCommand<InstallRow>(r => r is null ? Task.CompletedTask : BackupQueuedAsync(r));
        BasisChangesCommand = new RelayCommand<InstallRow>(r => r is null ? Task.CompletedTask : _shell.OpenBasisChangesAsync(r.Install));
        PartsCommand = new RelayCommand<InstallRow>(EditPartsAsync);
        ToggleSortOrderCommand = new RelayCommand(ToggleSortOrder);
        SortOptions = BuildSortOptions();
        _selectedSort = DefaultSort;
        _sortDescending = DefaultDescending(_selectedSort.Key);
        Localizer.Instance.LanguageChanged += _ => ApplyLanguage();
    }

    private static List<SortOption> BuildSortOptions() => new()
    {
        new("added",  L.Tr("installs.sort.added")),
        new("opened", L.Tr("installs.sort.opened")),
        new("name",   L.Tr("installs.sort.name")),
    };

    private static bool DefaultDescending(string key) => key == "opened";
    private SortOption DefaultSort => SortOptions.First(o => o.Key == "opened");

    private void ApplyLanguage()
    {
        var key = _selectedSort.Key;
        SortOptions = BuildSortOptions();
        OnPropertyChanged(nameof(SortOptions));
        _selectedSort = SortOptions.FirstOrDefault(o => o.Key == key) ?? DefaultSort;
        OnPropertyChanged(nameof(SelectedSort));
        OnPropertyChanged(nameof(SortOrderLabel));
    }

    private void SetSortDescending(bool descending)
    {
        _sortDescending = descending;
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(SortOrderLabel));
    }

    private Task ToggleSortOrder()
    {
        SetSortDescending(!_sortDescending);
        ApplySort();
        return PersistSortAsync();
    }

    /// <summary>Orders project rows by the given sort key. Projects never opened go last in either direction.</summary>
    public static List<InstallRow> SortRows(IEnumerable<InstallRow> rows, string key, bool descending)
    {
        var ordered = key switch
        {
            "opened" => descending
                ? rows.OrderBy(r => r.LastOpened is null).ThenByDescending(r => r.LastOpened)
                : rows.OrderBy(r => r.LastOpened is null).ThenBy(r => r.LastOpened),
            "name" => descending
                ? rows.OrderByDescending(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                : rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => descending ? rows.OrderByDescending(r => r.Added) : rows.OrderBy(r => r.Added),
        };
        return ordered.ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void ApplySort()
    {
        var ordered = SortRows(Installs, _selectedSort.Key, _sortDescending);
        for (var i = 0; i < ordered.Count; i++)
        {
            var current = Installs.IndexOf(ordered[i]);
            if (current != i)
            {
                Installs.Move(current, i);
            }
        }
    }

    private async Task PersistSortAsync()
    {
        var key = _selectedSort.Key;
        var descending = _sortDescending;
        try
        {
            await _settingsService.UpdateAsync(s =>
            {
                s.ProjectSort = key;
                s.ProjectSortDescending = descending;
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Saving the project sort order", ex);
        }
    }

    /// <summary>Records that a project was just opened in Unity, for the Last opened sort.</summary>
    public async Task MarkOpenedAsync(BasisInstall install)
    {
        var row = Installs.FirstOrDefault(r => string.Equals(r.RepoRoot, install.RepoRoot, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return;
        }
        row.LastOpened = DateTimeOffset.UtcNow;
        if (_selectedSort.Key == "opened")
        {
            ApplySort();
        }
        try
        {
            await PersistAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Saving when {row.RepoRoot} was opened", ex);
        }
    }

    private static DateTimeOffset FolderCreated(string root)
    {
        try
        {
            return new DateTimeOffset(Directory.GetCreationTimeUtc(root), TimeSpan.Zero);
        }
        catch (Exception)
        {
            return DateTimeOffset.MinValue;
        }
    }

    public async Task LoadAsync(UserSettings settings)
    {
        var activePath = _activeRow?.RepoRoot;
        Installs.Clear();
        _activeRow = null;
        OnPropertyChanged(nameof(ActiveRow));
        _selectedSort = SortOptions.FirstOrDefault(o => o.Key == settings.ProjectSort) ?? DefaultSort;
        OnPropertyChanged(nameof(SelectedSort));
        SetSortDescending(settings.ProjectSortDescending ?? DefaultDescending(_selectedSort.Key));
        foreach (var root in settings.Installs.ToList())
        {
            if (!Directory.Exists(root)) continue;
            var install = await _installService.LoadAsync(root, settings.InstallAliases.GetValueOrDefault(root));
            if (!install.IsBasisProject) continue;
            var added = settings.InstallAdded.TryGetValue(root, out var stamp) ? stamp : FolderCreated(root);
            AddRow(install, activate: false, added, settings.InstallOpened.TryGetValue(root, out var opened) ? opened : null);
        }
        SyncPackageProjects();

        var next = Installs.FirstOrDefault(r => string.Equals(r.RepoRoot, activePath, StringComparison.OrdinalIgnoreCase)) ?? Installs.FirstOrDefault();
        if (next is not null) Activate(next, null);
        else _shell.ClearActiveInstall();
    }

    private async Task RefreshAsync()
    {
        var settings = await _settingsService.LoadAsync();
        await LoadAsync(settings);
        await CheckBasisUpdatesAsync(manual: true);
    }

    // Keeps the Packages tab's project dropdown in step with the installs list (editor projects only).
    private void SyncPackageProjects() =>
        _shell.PackagesVM.SetInstallOptions(Installs.Where(r => r.Install.HasProject).Select(r => r.Install).ToList());

    private InstallRow AddRow(BasisInstall install, bool activate, DateTimeOffset? added = null, DateTimeOffset? opened = null)
    {
        var row = new InstallRow(install) { Added = added ?? DateTimeOffset.UtcNow, LastOpened = opened };
        Installs.Add(row);
        ApplySort();
        SyncPackageProjects();
        _ = RefreshGitInfoAsync(row, fetch: false);
        _ = LoadPendingUpdateAsync(row);
        if (activate) Activate(row, null);
        return row;
    }

    private void Activate(InstallRow? row, string? navigateTo)
    {
        if (row is null) return;
        if (_activeRow is not null) _activeRow.IsActive = false;
        _activeRow = row;
        OnPropertyChanged(nameof(ActiveRow));
        row.IsActive = true;
        _shell.SetActiveInstall(row.Install);
        if (navigateTo is not null) _shell.NavigateTo(navigateTo);
    }

    public void ActivateInstall(BasisInstall install)
    {
        var row = Installs.FirstOrDefault(r => string.Equals(r.RepoRoot, install.RepoRoot, StringComparison.OrdinalIgnoreCase));
        if (row is not null) Activate(row, null);
        else _shell.SetActiveInstall(install);
    }

    /// <summary>
    /// Renames a project's card. The name is a label kept in settings and the folder isn't touched; an empty name, or the
    /// folder's own name, goes back to showing the folder name.
    /// </summary>
    public async Task RenameAsync(InstallRow row, string? name)
    {
        var trimmed = (name ?? "").Trim();
        var alias = trimmed.Length == 0 || trimmed == row.Install.Name ? null : trimmed;
        if (alias == row.Install.Alias) return;
        row.Install.Alias = alias;
        row.RefreshName();
        if (_selectedSort.Key == "name")
        {
            ApplySort();
        }
        SyncPackageProjects();
        if (row.IsActive) _shell.SetActiveInstall(row.Install);
        try
        {
            await PersistAsync();
            _shell.SetStatus(L.Tr("installs.status.renamed", row.Name), StatusKind.Success);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Saving the name of {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.renameFailed", ex.Message), StatusKind.Error, row.Name);
        }
    }

    public void MarkActive(BasisInstall install)
    {
        var row = Installs.FirstOrDefault(r => string.Equals(r.RepoRoot, install.RepoRoot, StringComparison.OrdinalIgnoreCase));
        if (row is null || ReferenceEquals(row, _activeRow)) return;
        if (_activeRow is not null) _activeRow.IsActive = false;
        _activeRow = row;
        OnPropertyChanged(nameof(ActiveRow));
        row.IsActive = true;
    }

    private Task Queued(InstallRow row, string label, Func<Task> work) =>
        _shell.Work.RunAsync(row.RepoRoot, label, work, running => _shell.SetStatus(L.Tr("shell.work.waiting", running), StatusKind.Info, row.Name));

    private Task UpdateBasisQueuedAsync(InstallRow row, string? basisBranch) =>
        Queued(row, L.Tr("installs.status.updatingBasis", row.Name), () => UpdateBasisAsync(row, basisBranch));

    private Task ChangeBranchQueuedAsync(InstallRow row) =>
        Queued(row, L.Tr("installs.status.loadingBranches", row.Name), () => ChangeBranchAsync(row));

    private Task CheckRemoteQueuedAsync(InstallRow row) =>
        Queued(row, L.Tr("installs.git.checkingRemote"), () => RefreshGitInfoAsync(row, fetch: true));

    private Task SyncQueuedAsync(InstallRow row) =>
        Queued(row, L.Tr("installs.status.syncing", row.Name), () => SyncAsync(row));

    /// <summary>Pulls the project's own remote and restores its packages. Returns whether the pull went through, so a
    /// caller can carry on even when a package restore after it failed (that failure is reported on its own).
    /// <paramref name="resume"/> runs after a later Fix from the status bar gets a blocked pull through.</summary>
    private async Task<bool> SyncAsync(InstallRow row, Func<Task>? resume = null)
    {
        var key = "sync|" + row.RepoRoot;
        var activity = _shell.BeginActivity(L.Tr("installs.status.syncing", row.Name), row.Name);
        var ok = false;
        var pulled = false;
        ProjectSyncResult? blocked = null;
        try
        {
            var result = await _shell.PackagesVM.SyncProjectAsync(row.Install, line => ReportActivity(activity, line));
            ok = result.PullDone;
            pulled = result.Pulled;
            if (result.IsBlocked)
            {
                blocked = result;
            }
            else
            {
                ReportSync(row, result, resume);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Syncing {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.syncFailed", row.Name, ex.Message), StatusKind.Error, row.Name, () => SyncQueuedAsync(row), key);
        }
        finally { _shell.EndActivity(activity); }
        if (blocked is not null)
        {
            return await FixBlockedSyncAsync(row, blocked, resume);
        }
        await RefreshAfterSyncAsync(row, pulled);
        return ok;
    }

    private Task RefreshAfterSyncAsync(InstallRow row, bool pulled) => pulled ? ReloadRowAsync(row) : RefreshGitInfoAsync(row, fetch: false);

    private void ReportSync(InstallRow row, ProjectSyncResult result, Func<Task>? resume = null)
    {
        var key = "sync|" + row.RepoRoot;
        if (result.Ok) { _shell.SetStatus(L.Tr("installs.status.synced", row.Name, result.Message), StatusKind.Success, row.Name, key: key); return; }
        Func<Task>? fix = result.HasConflicts ? () => Queued(row, L.Tr("installs.status.fixingConflicts", row.Name), () => FixSyncConflictsAsync(row))
            : result.IsBlocked ? async () =>
            {
                var through = false;
                await Queued(row, L.Tr("installs.status.syncing", row.Name), async () => through = await FixBlockedSyncAsync(row, result, resume));
                if (through && resume is not null)
                {
                    await resume();
                }
            }
            : null;
        _shell.SetStatus(L.Tr("installs.status.syncFailed", row.Name, result.Message), StatusKind.Error, row.Name, () => SyncQueuedAsync(row), key, fix,
            result.IsBlocked ? L.Tr("dialog.syncBlocked.tooltip.fix") : null);
    }

    private async Task<bool> FixBlockedSyncAsync(InstallRow row, ProjectSyncResult blocked, Func<Task>? resume = null)
    {
        var keepMine = await BasisPM.App.Services.Dialogs.ShowSyncBlockedAsync(new SyncBlockedViewModel(row.Name, blocked.Upstream ?? "", blocked.Blocking));
        if (keepMine is null)
        {
            ReportSync(row, blocked, resume);
            await RefreshGitInfoAsync(row, fetch: false);
            return false;
        }
        var ok = false;
        var pulled = false;
        var activity = _shell.BeginActivity(L.Tr("installs.status.syncing", row.Name), row.Name);
        try
        {
            var result = await _shell.PackagesVM.SyncProjectSettingAsideAsync(row.Install, blocked.Blocking, keepMine, line => ReportActivity(activity, line));
            ok = result.PullDone;
            pulled = result.Pulled;
            ReportSync(row, result, resume);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Syncing {row.RepoRoot} with edits set aside", ex);
            _shell.SetStatus(L.Tr("installs.status.syncFailed", row.Name, ex.Message), StatusKind.Error, row.Name, () => SyncQueuedAsync(row), "sync|" + row.RepoRoot);
        }
        finally { _shell.EndActivity(activity); }
        await RefreshAfterSyncAsync(row, pulled);
        return ok;
    }

    private async Task BackupQueuedAsync(InstallRow row)
    {
        string? zip = null;
        await Queued(row, L.Tr("installs.status.backingUp", row.Name), async () => zip = await BackupAsync(row));
        if (zip is not null) await OfferToShowBackupAsync(row, zip);
    }

    private async Task RefreshGitInfoAsync(InstallRow? row, bool fetch)
    {
        if (row is null) return;
        ApplyBpmPin(row);
        if (!row.Install.IsGitRepo) { row.GitSummary = L.Tr("installs.git.notGitRepo"); return; }
        row.IsBusy = true;
        var (activity, cancel) = fetch ? _shell.BeginCancellableActivity(L.Tr("installs.git.checkingRemote"), row.Name) : (Guid.Empty, CancellationToken.None);
        var fetchFailed = false;
        try
        {
            if (fetch)
            {
                row.GitSummary = L.Tr("installs.git.checkingRemote");
                var fetched = await _git.FetchRemotesAsync(row.RepoRoot, line => ReportActivity(activity, line), cancel);
                if (fetchFailed = !fetched.Ok)
                {
                    var message = fetched.Failed.Count == 0
                        ? L.Tr("installs.status.fetchFailed", row.Name, Tail(fetched.Output))
                        : string.Join('\n', fetched.Failed.Select(f => L.Tr("installs.status.remoteFetchFailed", row.Name, f.Remote, f.Url ?? f.Remote, f.Reason)));
                    _shell.SetStatus(message, StatusKind.Error, row.Name, () => CheckRemoteQueuedAsync(row), "fetch|" + row.RepoRoot);
                }
                else _shell.ClearFailure("fetch|" + row.RepoRoot);
            }
            var status = await _git.GetStatusAsync(row.RepoRoot);
            row.Branch = status.Branch;
            row.Commit = status.ShortCommit;
            row.GitSummary = DescribeStatus(status);
            row.ChangeCount = status.ChangeCount;
            row.RemoteBehind = status.Upstream.HasUpstream ? status.Upstream.Behind : 0;
            row.LeftOutParts = await _parts.LeftOutAsync(row.RepoRoot, row.ProjectPath);
            if (fetch && !fetchFailed)
                _shell.SetStatus(L.Tr("installs.status.rowSummary", row.Name, row.GitSummary), StatusKind.Info);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            row.GitSummary = L.Tr("installs.git.checkCancelled");
            _shell.SetStatus(L.Tr("installs.status.fetchCancelled", row.Name), StatusKind.Info, row.Name);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Refreshing Git state for {row.RepoRoot}", ex);
            row.GitSummary = L.Tr("installs.git.error", ex.Message);
        }
        finally
        {
            row.IsBusy = false;
            if (fetch) _shell.EndActivity(activity);
        }
    }

    private static string DescribeStatus(GitStatus status)
    {
        var parts = new List<string>();
        if (status.Upstream.HasUpstream)
        {
            var remote = status.Upstream.Name;
            if (status.Upstream.Behind > 0) parts.Add(remote is null ? L.Tr("installs.git.behindUpstream", status.Upstream.Behind) : L.Tr("installs.git.behindRemote", status.Upstream.Behind, remote));
            if (status.Upstream.Ahead > 0) parts.Add(L.Tr("installs.git.ahead", status.Upstream.Ahead));
            if (status.Upstream.IsUpToDate) parts.Add(remote is null ? L.Tr("installs.git.upToDate") : L.Tr("installs.git.upToDateWith", remote));
        }
        else parts.Add(L.Tr("installs.git.noUpstream"));
        if (status.ChangeCount > 0) parts.Add(L.Tr("installs.git.localChanges", status.ChangeCount, status.ChangeCount == 1 ? "" : "s"));
        return string.Join("  ·  ", parts);
    }

    /// <summary>Shows which Basis branch and commit a project that takes Basis from bpm-manifest.json is pinned to.</summary>
    private static void ApplyBpmPin(InstallRow row)
    {
        if (!row.Install.TakesBasisFromBpm)
        {
            return;
        }
        try
        {
            var manifest = BpmStore.ReadManifest(row.Install.Layout);
            var name = BpmService.DefaultCheckout(manifest);
            var checkout = name is null ? null : manifest.Checkouts?.GetValueOrDefault(name);
            var commit = (name is null ? null : BpmStore.ReadLock(row.Install.Layout).Checkouts?.GetValueOrDefault(name)?.Commit) ?? checkout?.Commit;
            row.SetBpmPin(name, checkout?.Branch, BpmService.Short(commit));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DiagnosticLog.Write($"Reading the Basis pin of {row.ProjectPath}", ex);
            row.SetBpmPin(null, null, "");
        }
    }

    private async Task UpdateBpmBasisAsync(InstallRow row, string? basisBranch)
    {
        if (!_git.IsAvailable) { _shell.SetStatus(L.Tr("installs.status.gitNotFound"), StatusKind.Error); return; }
        ApplyBpmPin(row);
        if (row.BpmCheckout is not { } checkoutName) { _shell.SetStatus(L.Tr("installs.status.bpmNoCheckout", row.Name), StatusKind.Error, row.Name); return; }
        if ((basisBranch ?? row.BpmBranch) is not { } branch)
        {
            await ChangeBpmBranchAsync(row);
            return;
        }
        await MoveBpmPinAsync(row, checkoutName, branch);
    }

    private async Task ChangeBpmBranchAsync(InstallRow row)
    {
        if (!_git.IsAvailable) { _shell.SetStatus(L.Tr("installs.status.gitNotFound"), StatusKind.Error); return; }
        ApplyBpmPin(row);
        if (row.BpmCheckout is not { } checkoutName) { _shell.SetStatus(L.Tr("installs.status.bpmNoCheckout", row.Name), StatusKind.Error, row.Name); return; }
        var checkout = BpmStore.ReadManifest(row.Install.Layout).Checkouts![checkoutName];
        if (checkout.Kind != BpmHeld.Pinned || string.IsNullOrWhiteSpace(checkout.Url))
        {
            _shell.SetStatus(L.Tr("installs.status.bpmNotPinned", row.Name, checkoutName), StatusKind.Info, row.Name);
            return;
        }

        row.IsBusy = true;
        var activity = _shell.BeginActivity(L.Tr("installs.status.loadingBranches", row.Name), row.Name);
        IReadOnlyList<string> branches;
        try
        {
            var upstream = await _updates.UpstreamForAsync(row.RepoRoot);
            var heads = BasisUpdateService.IsSameRepository(checkout.Url, upstream.Url)
                ? await upstream.GetHeadsAsync(refresh: true)
                : await _git.ListRemoteHeadsAsync(checkout.Url);
            branches = BasisUpdateService.OrderBranches(heads.Keys);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Listing the branches of {checkout.Url} for {row.ProjectPath}", ex);
            _shell.SetStatus(L.Tr("installs.status.branchListFailed", ex.Message), StatusKind.Error, row.Name, () => ChangeBranchQueuedAsync(row), "branch|" + row.RepoRoot);
            return;
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
        if (branches.Count == 0) { _shell.SetStatus(L.Tr("installs.status.noBranches", row.Name), StatusKind.Info); return; }

        var current = checkout.Branch;
        var groups = new[]
        {
            new BranchGroup(L.Tr("dialog.branchPicker.basisGroup"), L.Tr("dialog.branchPicker.bpmHint"),
                branches.Select(b => new BranchChoice(b, b, null, true, b == current)).ToList()),
        };
        var picked = await BasisPM.App.Services.Dialogs.PickBranchAsync(L.Tr("installs.dialog.pickBranchTitle", row.Name),
            current is null ? L.Tr("dialog.branchPicker.subBpmCommit", row.Branch) : L.Tr("dialog.branchPicker.subBpm", current, row.Commit), groups);
        if (picked is null) return;
        await MoveBpmPinAsync(row, checkoutName, picked.Name);
    }

    private async Task MoveBpmPinAsync(InstallRow row, string checkoutName, string branch)
    {
        if (row.Install.IsEditorOpen())
        {
            _shell.SetStatus(L.Tr("installs.status.unityOpenSwitch", row.Name, row.Install.Engine.Name), StatusKind.Error, row.Name);
            return;
        }
        row.IsBusy = true;
        var activity = _shell.BeginActivity(L.Tr("installs.status.bpmSwitching", row.Name, branch), row.Name);
        BpmResult result;
        try
        {
            var catalog = await _shell.PackagesVM.CatalogForSetupAsync();
            result = await Task.Run(() => new BpmService(_git, _projects) { PackageLists = _shell.PackagesVM.RegistryPackageListsAsync, Catalogs = _ => _shell.PackagesVM.CatalogForSetupAsync() }.SwitchCheckoutAsync(row.ProjectPath, checkoutName, branch, catalog));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Switching {row.ProjectPath} to Basis {branch}", ex);
            result = new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, checkoutName, ex.Message) }, Array.Empty<string>());
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
        ApplyBpmPin(row);
        var key = "branch|" + row.RepoRoot;
        if (!result.Ok)
        {
            _shell.SetStatus(L.Tr("installs.status.bpmSwitchFailed", row.Name, string.Join(" ", result.Issues.Where(i => i.Level == BpmIssueLevel.Error).Select(i => i.Message))), StatusKind.Error, row.Name, () => MoveBpmPinAsync(row, checkoutName, branch), key);
            return;
        }
        await ReloadRowAsync(row);
        await RefreshBasisStateAsync(row, allowFetch: false);
        var kept = result.Issues.Count(i => i.Level == BpmIssueLevel.Warning);
        _shell.SetStatus(kept > 0 ? L.Tr("installs.status.bpmMovedKept", row.Name, branch, row.Commit, kept) : L.Tr("installs.status.bpmMoved", row.Name, branch, row.Commit), StatusKind.Success, row.Name, key: key);
    }

    private async Task ChangeBranchAsync(InstallRow? row)
    {
        if (row is null) return;
        if (row.Install.TakesBasisFromBpm && !row.Install.IsGitRepo) { await ChangeBpmBranchAsync(row); return; }
        if (!row.Install.IsGitRepo) { _shell.SetStatus(L.Tr("installs.status.notGitRepo", row.Name), StatusKind.Error); return; }
        if (!_git.IsAvailable) { _shell.SetStatus(L.Tr("installs.status.gitNotFound"), StatusKind.Error); return; }
        if (row.BasisUpdateInProgress) { _shell.SetStatus(L.Tr("installs.status.updateInProgressNoBranch", row.Name), StatusKind.Error); return; }

        row.IsBusy = true;
        _shell.SetStatus(L.Tr("installs.status.loadingBranches", row.Name));
        var fetchActivity = _shell.BeginActivity(L.Tr("installs.status.loadingBranches", row.Name), row.Name);
        IReadOnlyList<ProjectBranch> projectBranches;
        IReadOnlyList<string> basisBranches;
        string basisBranch;
        try
        {
            await _git.FetchAsync(row.RepoRoot, line => ReportActivity(fetchActivity, line));
            projectBranches = await _updates.ListProjectBranchesAsync(row.RepoRoot);
            var upstream = await _updates.UpstreamForAsync(row.RepoRoot);
            var heads = await upstream.GetHeadsAsync(refresh: true);
            basisBranches = BasisUpdateService.OrderBranches(heads.Keys, upstream.Basis.FallbackBranch);
            basisBranch = await _updates.ResolveBasisBranchAsync(row.RepoRoot, heads);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Loading branches for {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.branchListFailed", ex.Message), StatusKind.Error, row.Name, () => ChangeBranchQueuedAsync(row), "branch|" + row.RepoRoot);
            return;
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(fetchActivity);
        }

        var groups = BranchGroups(basisBranches, basisBranch, projectBranches);
        if (groups.Count == 0) { _shell.SetStatus(L.Tr("installs.status.noBranches", row.Name), StatusKind.Info); return; }
        var current = projectBranches.FirstOrDefault(b => b.IsCurrent)?.Name ?? row.Branch;
        var picked = await BasisPM.App.Services.Dialogs.PickBranchAsync(L.Tr("installs.dialog.pickBranchTitle", row.Name),
            L.Tr("dialog.branchPicker.subProject", current, basisBranch), groups);
        if (picked is null || (picked.IsCurrent && !picked.IsBasis)) return;
        if (picked.IsBasis && row.Install.TakesBasisFromBpm)
        {
            if (row.BpmCheckout is { } checkoutName) await MoveBpmPinAsync(row, checkoutName, picked.Name);
            else _shell.SetStatus(L.Tr("installs.status.bpmNoCheckout", row.Name), StatusKind.Error, row.Name);
        }
        else if (picked.IsBasis) await UpdateBasisAsync(row, picked.Name);
        else await SwitchProjectBranchAsync(row, new ProjectBranch(picked.Name, picked.Remote, false));
    }

    public static IReadOnlyList<BranchGroup> BranchGroups(IReadOnlyList<string> basisBranches, string basisBranch, IReadOnlyList<ProjectBranch> projectBranches)
    {
        var groups = new List<BranchGroup>();
        if (basisBranches.Count > 0)
            groups.Add(new BranchGroup(L.Tr("dialog.branchPicker.basisGroup"), L.Tr("dialog.branchPicker.basisHint"),
                basisBranches.Select(b => new BranchChoice(b, b, null, true, b == basisBranch)).ToList()));
        if (projectBranches.Count > 0)
            groups.Add(new BranchGroup(L.Tr("dialog.branchPicker.projectGroup"), L.Tr("dialog.branchPicker.projectHint"),
                projectBranches.Select(b => new BranchChoice(b.Display, b.Name, b.Remote, false, b.IsCurrent)).ToList()));
        return groups;
    }

    private async Task SwitchProjectBranchAsync(InstallRow row, ProjectBranch target)
    {
        var key = "branch|" + row.RepoRoot;
        Task Retry() => Queued(row, L.Tr("installs.status.switchingBranch", row.Name, target.Name), () => SwitchProjectBranchAsync(row, target));
        BranchSwitchPlan plan;
        row.IsBusy = true;
        try { plan = await _updates.PlanBranchSwitchAsync(row.RepoRoot, target); }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Checking a switch to {target.Display} for {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.switchBranchError", ex.Message), StatusKind.Error, row.Name, Retry, key);
            return;
        }
        finally { row.IsBusy = false; }

        if (plan.InProgress) { _shell.SetStatus(L.Tr("installs.status.updateInProgressNoBranch", row.Name), StatusKind.Error); return; }
        if (plan.BlockingPaths.Count > 0)
        {
            _shell.SetStatus(L.Tr("installs.status.switchBranchFailed", row.Name,
                BasisUpdateText.DescribeFailure(BasisUpdateFailure.IgnoredFilesInTheWay, string.Join('\n', plan.BlockingPaths))), StatusKind.Error, row.Name, Retry, key);
            return;
        }
        if (!plan.CanSwitch)
        {
            _shell.SetStatus(L.Tr("installs.status.switchBranchFailed", row.Name, BasisUpdateText.DescribeSwitchBlock(plan)), StatusKind.Error, row.Name, Retry, key);
            return;
        }
        if (row.Install.IsEditorOpen())
        {
            _shell.SetStatus(L.Tr("installs.status.unityOpenSwitch", row.Name, row.Install.Engine.Name), StatusKind.Error, row.Name, Retry, key);
            return;
        }
        if (plan.CollidingPaths.Count > 0 && !await BasisPM.App.Services.Dialogs.ConfirmAsync(
                L.Tr("installs.dialog.carryEditsTitle"), L.Tr("installs.dialog.carryEditsBody", plan.CollidingPaths.Count, target.Name)))
            return;
        var unityGate = await PromptUnityChangeBackupAsync(row, () => _updates.IncomingEditorVersionAsync(row.RepoRoot, row.ProjectPath, plan));
        if (unityGate == false)
        {
            _shell.SetStatus(L.Tr("installs.status.unityChangeStopped", row.Name), StatusKind.Info, row.Name);
            return;
        }
        if (unityGate is null && !await PromptBackupAsync(row, L.Tr("installs.action.changeBranch")))
            return;

        var info = new OperationInfo(BasisOperation.BranchSwitch, target.Name, plan.CurrentBranch);
        var editorBefore = row.EditorVersion;
        row.IsBusy = true;
        _shell.SetStatus(L.Tr("installs.status.switchingBranch", row.Name, target.Name));
        var activity = _shell.BeginActivity(L.Tr("installs.status.switchingBranch", row.Name, target.Name), row.Name);
        BasisUpdateResult result;
        try
        {
            result = await _updates.SwitchBranchAsync(row.RepoRoot, plan, line => ReportActivity(activity, line));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Switching branches for {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.switchBranchError", ex.Message), StatusKind.Error, row.Name, Retry, key);
            return;
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
        await HandleBasisUpdateResultAsync(row, result, editorBefore, info);
    }

    private sealed record OperationInfo(BasisOperation Operation, string Branch, string? FromBranch)
    {
        public bool IsBasisSwitch => Operation != BasisOperation.BranchSwitch && FromBranch is not null && FromBranch != Branch;

        public static OperationInfo From(BasisUpdatePlan plan) => new(plan.Kind == BasisUpdateKind.Apply ? BasisOperation.Apply : BasisOperation.Merge, plan.BasisBranch, plan.FromBranch);

        public static OperationInfo From(BasisUpdateState state) => state.Operation == BasisOperation.BranchSwitch
            ? new(state.Operation, state.TargetBranch ?? "", state.LocalBranch)
            : new(state.Operation, state.BasisBranch, null);
    }

    public async Task CheckBasisUpdatesAsync(bool manual)
    {
        if (_checkingBasis)
        {
            _recheckBasis = true;
            return;
        }
        var rows = Installs.ToList();
        if (rows.Count == 0) return;
        _checkingBasis = true;
        _recheckBasis = false;
        var activity = manual ? _shell.BeginActivity(L.Tr("installs.status.checkingBasis")) : Guid.Empty;
        try
        {
            _updates.InvalidateHeads();
            foreach (var row in rows)
                if (!_shell.Work.IsBusy(row.RepoRoot)) await RefreshBasisStateAsync(row, allowFetch: true);
            if (manual)
            {
                var available = rows.Count(r => r.BasisUpdateAvailable || r.BasisUpdateInProgress);
                _shell.SetStatus(available == 0
                    ? L.Tr("installs.status.basisAllUpToDate")
                    : L.Tr("installs.status.basisChecked", available, rows.Count), StatusKind.Info);
                _shell.ClearFailure("basischeck");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Checking projects for Basis updates", ex);
            if (manual) _shell.SetStatus(L.Tr("installs.status.basisCheckFailed", ex.Message), StatusKind.Error, null, () => CheckBasisUpdatesAsync(manual: true), "basischeck");
        }
        finally
        {
            _checkingBasis = false;
            if (manual) _shell.EndActivity(activity);
            _shell.RefreshBasisUpdateNotice();
        }
        if (_recheckBasis) await CheckBasisUpdatesAsync(manual: false);
    }

    public void CheckActiveBasisIfStale()
    {
        var row = _activeRow;
        if (row is null || _checkingBasis || row.IsCheckingBasis || row.BasisUpdateInProgress || _shell.Work.IsBusy(row.RepoRoot))
        {
            return;
        }
        if (row.BasisCheckedAt is { } checkedAt && DateTimeOffset.UtcNow - checkedAt < ProjectPageRecheck)
        {
            return;
        }
        _ = RefreshBasisStateAsync(row, allowFetch: true);
    }

    private static readonly TimeSpan ProjectPageRecheck = TimeSpan.FromMinutes(5);

    private async Task<BasisUpdateCheck?> CheckBpmBasisAsync(InstallRow row)
    {
        ApplyBpmPin(row);
        if (row.BpmCheckout is not { } name || row.BpmBranch is not { Length: > 0 } branch)
        {
            return null;
        }
        var checkout = BpmStore.ReadManifest(row.Install.Layout).Checkouts?.GetValueOrDefault(name);
        if (checkout is null || checkout.Kind != BpmHeld.Pinned || string.IsNullOrWhiteSpace(checkout.Url))
        {
            return null;
        }
        var pinned = BpmStore.ReadLock(row.Install.Layout).Checkouts?.GetValueOrDefault(name)?.Commit ?? checkout.Commit;
        var upstream = await _updates.UpstreamForAsync(row.RepoRoot);
        var heads = BasisUpdateService.IsSameRepository(checkout.Url, upstream.Url)
            ? await upstream.GetHeadsAsync()
            : await _git.ListRemoteHeadsAsync(checkout.Url);
        if (heads.Count == 0)
        {
            return new BasisUpdateCheck(BasisUpdateStatus.Error, branch, null, null, false, $"Couldn't reach {checkout.Url}.");
        }
        if (!heads.TryGetValue(branch, out var tip))
        {
            return new BasisUpdateCheck(BasisUpdateStatus.Error, branch, null, null, false, $"The Basis branch '{branch}' was not found.");
        }
        var current = pinned is { Length: >= 7 } && tip.StartsWith(pinned, StringComparison.OrdinalIgnoreCase);
        return current
            ? new BasisUpdateCheck(BasisUpdateStatus.UpToDate, branch, tip, 0, false, BaseSha: tip)
            : new BasisUpdateCheck(BasisUpdateStatus.UpdateAvailable, branch, tip, null, false, BaseSha: pinned);
    }

    private async Task RefreshBasisStateAsync(InstallRow row, bool allowFetch)
    {
        row.IsCheckingBasis = true;
        try
        {
            row.ApplyBasisCheck(row.Install.TakesBasisFromBpm ? await CheckBpmBasisAsync(row) : await _updates.CheckAsync(row.RepoRoot, allowFetch));
            row.BasisCheckedAt = DateTimeOffset.UtcNow;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Checking {row.RepoRoot} for a Basis update", ex);
            row.ApplyBasisCheck(new BasisUpdateCheck(BasisUpdateStatus.Error, "", null, null, false, ex.Message));
        }
        finally
        {
            row.IsCheckingBasis = false;
            _shell.RefreshBasisUpdateNotice();
        }
    }

    private async Task LoadPendingUpdateAsync(InstallRow row)
    {
        try
        {
            var state = await _updates.LoadStateAsync(row.RepoRoot);
            if (state is null || row.BasisCheck is not null) return;
            var info = OperationInfo.From(state);
            row.ApplyBasisCheck(new BasisUpdateCheck(BasisUpdateStatus.UpdateAvailable, info.Branch, state.UpstreamSha, null, true, null, state.Operation));
            _shell.RefreshBasisUpdateNotice();
        }
        catch (Exception ex) { DiagnosticLog.Write($"Reading the Basis update state for {row.RepoRoot}", ex); }
    }

    private async Task UpdateBasisAsync(InstallRow? row, string? basisBranch)
    {
        if (row is null) return;
        if (row.Install.TakesBasisFromBpm)
        {
            await UpdateBpmBasisAsync(row, basisBranch);
            return;
        }
        if (!_git.IsAvailable) { _shell.SetStatus(L.Tr("installs.status.gitNotFound"), StatusKind.Error); return; }

        var pulledTeam = false;
        if (!row.BasisUpdateInProgress && row.Install.IsGitRepo)
        {
            await RefreshGitInfoAsync(row, fetch: true);
            if (row.TeamHasUpdates)
            {
                var follows = row.BasisCheck?.BasisBranch ?? BasisInstallService.DefaultBranch;
                if (!await BasisPM.App.Services.Dialogs.ConfirmAsync(L.Tr("dialog.getUpdates.title", row.Name), L.Tr("dialog.getUpdates.body", row.RemoteBehind, follows)))
                {
                    return;
                }
                if (!await SyncAsync(row, () => UpdateBasisQueuedAsync(row, basisBranch)))
                {
                    return;
                }
                pulledTeam = true;
            }
        }

        var plan = await PlanBasisUpdateAsync(row, basisBranch);
        if (plan is null) return;
        if (pulledTeam && plan.Kind == BasisUpdateKind.UpToDate)
        {
            await RefreshBasisStateAsync(row, allowFetch: false);
            return;
        }
        if (plan.Kind == BasisUpdateKind.InProgress)
        {
            await ResolveBasisUpdateAsync(row, plan.State is { } state ? OperationInfo.From(state) : OperationInfo.From(plan));
            return;
        }

        var review = new BasisUpdateReviewViewModel(row.Name, plan, row.Install.IsEditorOpen(),
            branch => PlanBasisUpdateAsync(row, branch),
            async () => await (await _updates.UpstreamForAsync(row.RepoRoot)).ListBranchesAsync(), row.EngineName);
        switch (await BasisPM.App.Services.Dialogs.ReviewBasisUpdateAsync(review))
        {
            case BasisUpdateDecision.Update:
                await ApplyBasisUpdateAsync(row, review);
                break;
            case BasisUpdateDecision.Follow:
                await FollowBasisBranchAsync(row, review.Plan.BasisBranch);
                break;
            case BasisUpdateDecision.SetUpGit:
                await SetUpGitAsync(row);
                break;
            default:
                if (review.Plan.Kind == BasisUpdateKind.UpToDate) await RefreshBasisStateAsync(row, allowFetch: false);
                break;
        }
    }

    /// <summary>
    /// Brings every project up to date with the Basis branch it already follows, the way each row's Update would but
    /// behind one confirmation instead of a review per project. A project that needs a decision (a predicted conflict,
    /// a move to another Basis branch, a guessed Basis version, a paused update, Unity open) is listed and left for its
    /// own Update button.
    /// </summary>
    public async Task UpdateAllAsync(Func<string, string, Task<bool>> confirm)
    {
        if (!_git.IsAvailable) { _shell.SetStatus(L.Tr("installs.status.gitNotFound"), StatusKind.Error); return; }
        var rows = Installs.ToList();
        if (rows.Count == 0) return;

        var ready = new List<(InstallRow Row, BasisUpdatePlan Plan)>();
        var waiting = new List<(InstallRow Row, string Reason)>();
        var (checking, cancel) = _shell.BeginCancellableActivity(L.Tr("installs.updateAll.checking"));
        try
        {
            foreach (var row in rows)
            {
                if (cancel.IsCancellationRequested)
                {
                    break;
                }
                if (row.Install.TakesBasisFromBpm)
                {
                    continue;
                }
                if (row.IsBusy || _shell.Work.IsBusy(row.RepoRoot)) { waiting.Add((row, L.Tr("installs.updateAll.reason.busy"))); continue; }
                row.IsBusy = true;
                try
                {
                    var plan = await _shell.Work.RunAsync(row.RepoRoot, L.Tr("installs.updateAll.checking"), () => _updates.PlanAsync(row.RepoRoot, null, line => ReportActivity(checking, line, row.Name), cancel));
                    if (plan.Kind == BasisUpdateKind.UpToDate) continue;
                    if (WhyNotAutomatic(row, plan) is { } reason) waiting.Add((row, reason));
                    else if (row.HasUnityProject && await _updates.IncomingEditorVersionAsync(row.RepoRoot, plan, cancel) is { } next && !string.Equals(next, row.EditorVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        waiting.Add((row, L.Tr("installs.updateAll.reason.unityChange", row.EditorVersion, next)));
                    }
                    else ready.Add((row, plan));
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write($"Checking {row.RepoRoot} against the latest Basis", ex);
                    waiting.Add((row, ex.Message));
                }
                finally { row.IsBusy = false; }
            }
        }
        finally { _shell.EndActivity(checking); }
        if (cancel.IsCancellationRequested)
        {
            _shell.SetStatus(L.Tr("installs.updateAll.cancelled"), StatusKind.Info);
            return;
        }

        if (ready.Count == 0)
        {
            await ShowNeedsYouAsync(ReportUpdateAll(Array.Empty<string>(), waiting, Array.Empty<string>()));
            return;
        }
        var lines = new List<string> { L.Tr("installs.updateAll.confirmIntro"), "" };
        lines.AddRange(ready.Select(r => L.Tr("installs.updateAll.confirmItem", r.Row.Name, r.Plan.IncomingCount, r.Plan.BasisBranch)));
        if (waiting.Count > 0)
        {
            lines.Add("");
            lines.Add(L.Tr("installs.updateAll.confirmWaiting"));
            lines.AddRange(waiting.Select(w => L.Tr("installs.updateAll.waitingItem", w.Row.Name, w.Reason)));
        }
        if (!await confirm(L.Tr("installs.updateAll.confirmTitle"), string.Join("\n", lines))) return;

        var updated = new List<string>();
        var updatedItems = new List<UpdatedItem>();
        var notes = new List<string>();
        var applying = _shell.BeginActivity(L.Tr("installs.updateAll.confirmTitle"));
        try
        {
            for (var i = 0; i < ready.Count; i++)
            {
                var (row, plan) = ready[i];
                if (row.Install.IsEditorOpen())
                {
                    waiting.Add((row, L.Tr("installs.updateAll.reason.unityOpen", row.Install.Engine.Name)));
                    continue;
                }
                var editorBefore = row.EditorVersion;
                row.IsBusy = true;
                _shell.SetStatus(L.Tr("installs.updateAll.updating", row.Name, i + 1, ready.Count), StatusKind.Info, row.Name);
                BasisUpdateResult result;
                try
                {
                    result = await _shell.Work.RunAsync(row.RepoRoot, L.Tr("installs.updateAll.updating", row.Name, i + 1, ready.Count),
                        () => _updates.ApplyAsync(row.RepoRoot, plan, line => ReportActivity(applying, line, row.Name)),
                        running => _shell.SetStatus(L.Tr("shell.work.waiting", running), StatusKind.Info, row.Name));
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write($"Updating {row.RepoRoot} to the latest Basis", ex);
                    waiting.Add((row, ex.Message));
                    continue;
                }
                finally { row.IsBusy = false; }

                if (result.Kind == BasisUpdateResultKind.Conflicts)
                {
                    // Left paused like a single update closed mid-conflict; the row's Finish update picks it up.
                    var info = OperationInfo.From(plan);
                    row.ApplyBasisCheck(new BasisUpdateCheck(BasisUpdateStatus.UpdateAvailable, info.Branch, null, null, true, null, info.Operation));
                    waiting.Add((row, L.Tr("installs.updateAll.reason.stopped")));
                    continue;
                }
                if (result.Kind == BasisUpdateResultKind.Updated)
                {
                    updated.Add(row.Name);
                    await ReloadRowAsync(row);
                    var unityChanged = row.HasUnityProject && !string.Equals(editorBefore, row.EditorVersion, StringComparison.Ordinal);
                    if (unityChanged) notes.Add(L.Tr("installs.updateAll.unityChanged", row.Name, row.EditorVersion));
                    if (BasisUpdateText.DescribeLeftovers(row.Name, result.Leftovers) is { } leftovers)
                    {
                        notes.Add(leftovers);
                    }
                    updatedItems.Add(new UpdatedItem(row, unityChanged ? row.EditorVersion : null,
                        unityChanged && _shell.UnityVM.InstalledEditors.Any(e => string.Equals(e.Version, row.EditorVersion, StringComparison.OrdinalIgnoreCase))));
                }
                else waiting.Add((row, BasisUpdateText.DescribeFailure(result.Failure, result.Detail)));
                await RefreshBasisStateAsync(row, allowFetch: false);
            }
        }
        finally
        {
            _shell.EndActivity(applying);
            _shell.RefreshBasisUpdateNotice();
        }
        _shell.PackagesVM.VerifyAfterBasisChanges(updatedItems.Select(i => i.Row.RepoRoot).ToList());
        await ShowNeedsYouAsync(ReportUpdateAll(updated, waiting, notes), updatedItems);
    }

    private static string? WhyNotAutomatic(InstallRow row, BasisUpdatePlan plan) => plan.Kind switch
    {
        BasisUpdateKind.InProgress => L.Tr("installs.updateAll.reason.paused"),
        _ when row.TeamHasUpdates => L.Tr("installs.updateAll.reason.teamAhead"),
        BasisUpdateKind.NotGitRepo => L.Tr("installs.updateAll.reason.notGit"),
        BasisUpdateKind.Blocked when BasisUpdateText.DescribeBlock(plan) is { Length: > 0 } block => block,
        _ when !plan.CanApply => L.Tr("installs.updateAll.reason.review"),
        _ when plan.IsSwitch => L.Tr("installs.updateAll.reason.switch", plan.FromBranch ?? "", plan.BasisBranch),
        _ when plan.BaseSource == BasisBaseSource.Similarity => L.Tr("installs.updateAll.reason.firstUpdate"),
        _ when plan.PredictedConflicts is { Count: > 0 } => L.Tr("installs.updateAll.reason.conflicts"),
        _ when row.Install.IsEditorOpen() => L.Tr("installs.updateAll.reason.unityOpen", row.Install.Engine.Name),
        _ => null,
    };

    private IReadOnlyList<NeedsYouItem> ReportUpdateAll(IReadOnlyList<string> updated, IReadOnlyList<(InstallRow Row, string Reason)> waiting, IReadOnlyList<string> notes)
    {
        var needsYou = string.Join("; ", waiting.Select(w => L.Tr("installs.updateAll.waitingShort", w.Row.Name, w.Reason)));
        var message = (updated.Count, waiting.Count) switch
        {
            (0, 0) => L.Tr("installs.status.basisAllUpToDate"),
            (0, _) => L.Tr("installs.updateAll.nothing", needsYou),
            (_, 0) => L.Tr("installs.updateAll.done", string.Join(", ", updated)),
            _ => L.Tr("installs.updateAll.doneWaiting", string.Join(", ", updated), needsYou),
        };
        var items = waiting.DistinctBy(w => w.Row.RepoRoot).Select(w => NeedsYou(w.Row, w.Reason)).ToList();
        _shell.SetStatus(string.Join(" ", notes.Prepend(message)), waiting.Count == 0 ? StatusKind.Success : StatusKind.Info, key: "updateall",
            fix: items.Count == 0 ? null : () => ShowNeedsYouAsync(items), fixTip: L.Tr("installs.updateAll.fixTooltip"));
        RememberNeedsYou(items);
        return items;
    }

    private static NeedsYouItem NeedsYou(InstallRow row, string reason) => new(row, reason,
        row.BasisUpdateInProgress || reason == L.Tr("installs.updateAll.reason.paused") || reason == L.Tr("installs.updateAll.reason.stopped") ? NeedsYouKind.Paused
        : reason == L.Tr("installs.updateAll.reason.conflicts") ? NeedsYouKind.Conflicts : NeedsYouKind.Other);

    private void RememberNeedsYou(IReadOnlyList<NeedsYouItem> items)
    {
        foreach (var item in items.Where(i => !i.Row.BasisUpdateInProgress))
            _shell.AddFix("basis|" + item.Row.RepoRoot, item.Project, L.Tr("installs.updateAll.waitingShort", item.Project, item.Reason),
                () => ShowNeedsYouAsync(new[] { item }), L.Tr("installs.updateAll.fixOneTooltip"));
    }

    private async Task ShowNeedsYouAsync(IReadOnlyList<NeedsYouItem> items, IReadOnlyList<UpdatedItem>? updated = null)
    {
        var pending = items.Where(i => Installs.Contains(i.Row)).ToList();
        var results = (updated ?? Array.Empty<UpdatedItem>()).ToList();
        var acted = false;
        while (pending.Count > 0 || results.Count > 0)
        {
            var picked = await BasisPM.App.Services.Dialogs.ShowNeedsYouAsync(new NeedsYouViewModel(pending, results));
            if (picked is UpdatedItem unity)
            {
                _shell.NavigateTo("unity");
                _shell.UnityVM.SetRequiredVersion(unity.NewUnity);
                break;
            }
            if (picked is not NeedsYouItem chosen) break;
            acted = true;
            var at = pending.IndexOf(chosen);
            pending.RemoveAt(at);
            _shell.ClearFailure("basis|" + chosen.Row.RepoRoot);
            await UpdateBasisQueuedAsync(chosen.Row, null);
            if (await StillNeedsYouAsync(chosen.Row) is { } reason) pending.Insert(Math.Min(at, pending.Count), NeedsYou(chosen.Row, reason));
        }
        if (!acted) return;
        if (pending.Count == 0)
        {
            _shell.SetStatus(L.Tr("dialog.needsYou.allDone"), StatusKind.Success, key: "updateall");
            return;
        }
        _shell.SetStatus(L.Tr("installs.updateAll.nothing", string.Join("; ", pending.Select(p => L.Tr("installs.updateAll.waitingShort", p.Project, p.Reason)))),
            StatusKind.Info, key: "updateall", fix: () => ShowNeedsYouAsync(pending), fixTip: L.Tr("installs.updateAll.fixTooltip"));
        RememberNeedsYou(pending);
    }

    private async Task<string?> StillNeedsYouAsync(InstallRow row)
    {
        try
        {
            var plan = await _shell.Work.RunAsync(row.RepoRoot, L.Tr("installs.updateAll.checking"), () => _updates.PlanAsync(row.RepoRoot, null));
            return plan.Kind == BasisUpdateKind.UpToDate ? null : WhyNotAutomatic(row, plan);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Checking {row.RepoRoot} against the latest Basis", ex);
            return ex.Message;
        }
    }

    private async Task FollowBasisBranchAsync(InstallRow row, string basisBranch)
    {
        var set = await _updates.SetBasisBranchAsync(row.RepoRoot, basisBranch);
        _shell.SetStatus(set.Ok ? L.Tr("installs.status.basisFollowed", row.Name, basisBranch) : L.Tr("installs.status.basisFollowFailed", row.Name, basisBranch),
            set.Ok ? StatusKind.Success : StatusKind.Error);
        await RefreshBasisStateAsync(row, allowFetch: true);
    }

    private async Task<BasisUpdatePlan?> PlanBasisUpdateAsync(InstallRow row, string? basisBranch)
    {
        row.IsBusy = true;
        var (activity, cancel) = _shell.BeginCancellableActivity(L.Tr("installs.status.planningUpdate", row.Name), row.Name);
        try
        {
            return await _updates.PlanAsync(row.RepoRoot, basisBranch, line => ReportActivity(activity, line), cancel);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            _shell.SetStatus(L.Tr("installs.status.planningCancelled", row.Name), StatusKind.Info, row.Name);
            return null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Checking {row.RepoRoot} against the latest Basis", ex);
            _shell.SetStatus(L.Tr("installs.status.basisUpdateFailed", row.Name, ex.Message), StatusKind.Error, row.Name, () => UpdateBasisQueuedAsync(row, basisBranch), "basis|" + row.RepoRoot);
            return null;
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
    }

    private async Task ApplyBasisUpdateAsync(InstallRow row, BasisUpdateReviewViewModel review)
    {
        var plan = review.Plan;
        if (row.Install.IsEditorOpen())
        {
            _shell.SetStatus(L.Tr("installs.status.unityOpen", row.Name, row.Install.Engine.Name), StatusKind.Error, row.Name, () => UpdateBasisQueuedAsync(row, plan.BasisBranch), "basis|" + row.RepoRoot);
            return;
        }
        var unityGate = await PromptUnityChangeBackupAsync(row, () => _updates.IncomingEditorVersionAsync(row.RepoRoot, plan));
        if (unityGate == false)
        {
            _shell.SetStatus(L.Tr("installs.status.unityChangeStopped", row.Name), StatusKind.Info, row.Name);
            return;
        }
        if (unityGate is null && review.Backup && await BackupAsync(row) is null) return;

        var editorBefore = row.EditorVersion;
        row.IsBusy = true;
        _shell.SetStatus(L.Tr("installs.status.updatingBasis", row.Name));
        var activity = _shell.BeginActivity(L.Tr("installs.status.updatingBasis", row.Name), row.Name);
        BasisUpdateResult result;
        try
        {
            result = await _updates.ApplyAsync(row.RepoRoot, plan, line => ReportActivity(activity, line));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Updating {row.RepoRoot} to the latest Basis", ex);
            _shell.SetStatus(L.Tr("installs.status.basisUpdateFailed", row.Name, ex.Message), StatusKind.Error, row.Name, () => UpdateBasisQueuedAsync(row, plan.BasisBranch), "basis|" + row.RepoRoot);
            return;
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
        await HandleBasisUpdateResultAsync(row, result, editorBefore, OperationInfo.From(plan));
    }

    private async Task FixSyncConflictsAsync(InstallRow row)
    {
        var state = await _updates.LoadStateAsync(row.RepoRoot);
        if (state is null)
        {
            _shell.SetStatus(L.Tr("installs.status.conflictsOutsideUpdate", row.Name), StatusKind.Error, row.Name, () => SyncQueuedAsync(row), "sync|" + row.RepoRoot);
            return;
        }
        await ResolveBasisUpdateAsync(row, OperationInfo.From(state));
        if (await _updates.LoadStateAsync(row.RepoRoot) is null && (await _updates.GetConflictsAsync(row.RepoRoot)).Count == 0) await SyncAsync(row);
    }

    private async Task ResolveBasisUpdateAsync(InstallRow row, OperationInfo info, string? editorVersionBefore = null)
    {
        var root = await _updates.ResolveRepositoryRootAsync(row.RepoRoot) ?? row.RepoRoot;
        var editorBefore = editorVersionBefore ?? row.EditorVersion;
        var model = new MergeConflictsViewModel(row.Name, root,
            () => _updates.LoadStateAsync(row.RepoRoot),
            () => _updates.GetConflictsAsync(row.RepoRoot),
            (path, choice) => _updates.ResolveAsync(row.RepoRoot, path, choice),
            () => _updates.ContinueAsync(row.RepoRoot),
            () => _updates.AbortAsync(row.RepoRoot),
            () => row.Install.IsEditorOpen());
        await model.LoadAsync();
        var outcome = await BasisPM.App.Services.Dialogs.ResolveBasisConflictsAsync(model);
        if (outcome is null)
        {
            await RefreshBasisStateAsync(row, allowFetch: false);
            _shell.SetStatus(info.Operation == BasisOperation.BranchSwitch
                ? L.Tr("installs.status.switchPaused", row.Name, info.Branch)
                : L.Tr("installs.status.basisUpdatePaused", row.Name), StatusKind.Info);
            return;
        }
        await HandleBasisUpdateResultAsync(row, outcome, editorBefore, info);
    }

    private async Task HandleBasisUpdateResultAsync(InstallRow row, BasisUpdateResult result, string editorBefore, OperationInfo info)
    {
        var switching = info.Operation == BasisOperation.BranchSwitch;
        switch (result.Kind)
        {
            case BasisUpdateResultKind.Updated:
                await ReloadRowAsync(row);
                if (switching) SyncPackageProjects();
                var unityChanged = row.HasUnityProject && !string.Equals(editorBefore, row.EditorVersion, StringComparison.Ordinal);
                _shell.SetStatus(switching ? L.Tr("installs.status.switchedBranch", row.Name, info.Branch)
                    : unityChanged ? L.Tr("installs.status.basisUpdatedUnity", row.Name, info.Branch, row.EditorVersion, editorBefore)
                    : info.IsBasisSwitch ? L.Tr("installs.status.basisSwitched", row.Name, info.FromBranch ?? "", info.Branch)
                    : L.Tr("installs.status.basisUpdated", row.Name, info.Branch, ShortSha(result.NewHead)), StatusKind.Success, row.Name, key: switching ? "branch|" + row.RepoRoot : "basis|" + row.RepoRoot);
                if (BasisUpdateText.DescribeLeftovers(row.Name, result.Leftovers) is { } leftovers)
                {
                    _shell.SetStatus(leftovers, StatusKind.Success, row.Name);
                }
                _shell.PackagesVM.VerifyAfterBasisChange(row.RepoRoot);
                break;
            case BasisUpdateResultKind.Aborted:
                await ReloadRowAsync(row);
                _shell.SetStatus(switching ? L.Tr("installs.status.switchAborted", row.Name, info.FromBranch ?? "")
                    : L.Tr("installs.status.basisUpdateAborted", row.Name), StatusKind.Info);
                break;
            case BasisUpdateResultKind.Conflicts:
                row.ApplyBasisCheck(new BasisUpdateCheck(BasisUpdateStatus.UpdateAvailable, info.Branch, null, null, true, null, info.Operation));
                _shell.RefreshBasisUpdateNotice();
                await ResolveBasisUpdateAsync(row, info, editorBefore);
                return;
            default:
                if (result.Failure is BasisUpdateFailure.BuildFailed or BasisUpdateFailure.BuildCancelled)
                {
                    await ReloadRowAsync(row);
                    if (switching) SyncPackageProjects();
                    _shell.SetStatus(result.Detail ?? "Client build failed.",
                        StatusKind.Error, row.Name, () => RebuildClientAsync(row), "basis|" + row.RepoRoot);
                    break;
                }
                _shell.SetStatus(switching
                    ? L.Tr("installs.status.switchBranchFailed", row.Name, BasisUpdateText.DescribeFailure(result.Failure, result.Detail))
                    : L.Tr("installs.status.basisUpdateFailed", row.Name, BasisUpdateText.DescribeFailure(result.Failure, result.Detail)), StatusKind.Error, row.Name,
                    switching ? () => ChangeBranchQueuedAsync(row) : () => UpdateBasisQueuedAsync(row, info.Branch), switching ? "branch|" + row.RepoRoot : "basis|" + row.RepoRoot);
                break;
        }
        await RefreshBasisStateAsync(row, allowFetch: switching);
    }

    private async Task RebuildClientAsync(InstallRow row, ProjectService.CloneCheckout? checkout = null)
    {
        try
        {
            if (checkout is not null) await checkout.VerifyAsync(_git, row.Install);
            await row.Install.Engine.BuildClientAsync(row.Install.ProjectPath, CancellationToken.None);
            _shell.SetStatus($"{row.Name} client build completed.", StatusKind.Success, row.Name);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Building the {row.Name} client", ex);
            _shell.SetStatus($"{row.Name} client build failed. {ex.Message}", StatusKind.Error, row.Name,
                () => RebuildClientAsync(row, checkout), "basis-build|" + row.RepoRoot);
        }
    }

    private async Task SetUpGitAsync(InstallRow row)
    {
        row.IsBusy = true;
        _shell.SetStatus(L.Tr("installs.status.gitSetup", row.Name));
        var activity = _shell.BeginActivity(L.Tr("installs.status.gitSetup", row.Name), row.Name);
        BasisStepResult init;
        try { init = await _updates.InitializeRepositoryAsync(row.RepoRoot, row.ProjectPath, line => ReportActivity(activity, line)); }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Recording {row.RepoRoot} in a new git repository", ex);
            init = BasisStepResult.Fail(BasisUpdateFailure.InitFailed, ex.Message);
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
        if (!init.Ok)
        {
            _shell.SetStatus(L.Tr("installs.status.gitSetupFailed", row.Name, BasisUpdateText.DescribeFailure(init.Failure, init.Detail)), StatusKind.Error, row.Name,
                () => Queued(row, L.Tr("installs.status.gitSetup", row.Name), () => SetUpGitAsync(row)), "gitsetup|" + row.RepoRoot);
            return;
        }
        _shell.SetStatus(DescribeGitSetup(row, init), init.LargeFiles.Count > 0 ? StatusKind.Info : StatusKind.Success);
        await ReloadRowAsync(row);
        await UpdateBasisAsync(row, null);
    }

    private static string DescribeGitSetup(InstallRow row, BasisStepResult init)
    {
        var parts = new List<string> { L.Tr("installs.status.gitSetupDone", row.Name) };
        if (init.AddedFiles.Count > 0) parts.Add(L.Tr("installs.status.gitSetupAdded", string.Join(", ", init.AddedFiles)));
        if (init.Unhidden.Count > 0) parts.Add(L.Tr("installs.status.gitSetupUnhidden", init.Unhidden.Count));
        if (init.LeftOut.Count > 0) parts.Add(L.Tr("installs.status.gitSetupLeftOut", string.Join(", ", init.LeftOut)));
        if (init.LargeFiles.Count > 0) parts.Add(L.Tr("installs.status.gitSetupLargeFiles", init.LargeFiles.Count));
        return string.Join(" ", parts);
    }

    private async Task ReloadRowAsync(InstallRow row)
    {
        var reloaded = await _installService.LoadAsync(row.RepoRoot, row.Install.Alias);
        row.UpdateInstall(reloaded);
        if (row.IsActive) _shell.SetActiveInstall(reloaded);
        await RefreshGitInfoAsync(row, fetch: false);
    }

    private static string ShortSha(string? sha) => string.IsNullOrEmpty(sha) ? "" : sha.Length > 9 ? sha[..9] : sha;

    private async Task<string?> BackupAsync(InstallRow? row, string? destDir = null)
    {
        if (row is null) return null;
        if (!row.Install.Layout.CanBackUp)
        {
            _shell.SetStatus(L.Tr("installs.status.noUnityToBackup", row.Name), StatusKind.Error);
            return null;
        }
        row.IsBusy = true;
        _shell.SetStatus(L.Tr("installs.status.backingUp", row.Name));
        var (activity, cancel) = _shell.BeginCancellableActivity(L.Tr("installs.status.backingUp", row.Name), row.Name);
        var folder = destDir ?? DefaultBackupDir(row);
        var created = !Directory.Exists(folder);
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var zip = await BackupService.CreateBackupAsync(row.Install.Layout, folder, stamp,
                msg => Dispatcher.UIThread.Post(() =>
                {
                    if (cancel.IsCancellationRequested)
                    {
                        return;
                    }
                    _shell.SetStatus(msg, StatusKind.Info, row.Name);
                    _shell.ReportActivity(activity, msg);
                }), cancel);
            _shell.SetStatus(L.Tr("installs.status.backedUp", row.Name, zip), StatusKind.Success, row.Name, key: "backup|" + row.RepoRoot);
            return zip;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (created)
            {
                BackupService.RemoveIfEmpty(folder);
            }
            _shell.SetStatus(L.Tr("installs.status.backupCancelled", row.Name), StatusKind.Info, row.Name, key: "backup|" + row.RepoRoot);
            return null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Backing up Basis installation {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.backupFailed", ex.Message), StatusKind.Error, row.Name, () => BackupQueuedAsync(row), "backup|" + row.RepoRoot);
            return null;
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
    }

    private async Task OfferToShowBackupAsync(InstallRow row, string zip)
    {
        var file = new FileInfo(zip);
        if (!file.Exists || !await BasisPM.App.Services.Dialogs.AskShowBackupAsync(row.Name, DiskSpace.Human(file.Length), zip)) return;
        if (!await BasisPM.App.Services.ExternalLink.RevealAsync(zip))
            _shell.SetStatus(L.Tr("installs.status.showBackupFailed", zip, BasisPM.App.Services.ExternalLink.FileManagerName), StatusKind.Error, row.Name);
    }

    /// <summary>
    /// Offers a backup before a project-mutating action. Returns false only if the user cancels;
    /// true means proceed (having optionally taken a backup first).
    /// </summary>
    private async Task<bool> PromptBackupAsync(InstallRow row, string action)
    {
        if (!row.HasProject) return true; // nothing to back up
        var window = GetMainWindow();
        if (window is null) return true;

        var message = L.Tr("installs.dialog.backupPrompt", action, row.Name);
        var choice = await new BackupPromptDialog(message).ShowDialog<BackupChoice>(window);
        if (choice == BackupChoice.Cancel) return false;
        if (choice == BackupChoice.Backup && await BackupAsync(row) is null)
        {
            return false;
        }
        return true;
    }

    private async Task<bool?> PromptUnityChangeBackupAsync(InstallRow row, Func<Task<string?>> incoming)
    {
        if (!row.HasUnityProject)
        {
            return null;
        }
        string? next;
        try
        {
            next = await incoming();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write($"Reading the incoming Unity version for {row.RepoRoot}", ex);
            return null;
        }
        if (next is null || string.Equals(next, row.EditorVersion, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var window = GetMainWindow();
        if (window is null)
        {
            return null;
        }
        var result = await new UnityChangeBackupDialog(row.Name, row.EditorVersion, next, DefaultBackupDir(row)).ShowDialog<UnityChangeBackupResult?>(window);
        if (result is null || result.Choice == BackupChoice.Cancel)
        {
            return false;
        }
        if (result.Choice == BackupChoice.Continue)
        {
            return true;
        }
        return await BackupAsync(row, result.Folder) is not null;
    }

    private static string DefaultBackupDir(InstallRow row) =>
        Path.Combine(Path.GetDirectoryName(row.RepoRoot) ?? row.RepoRoot, "BasisBackups");

    private async Task AddExistingAsync()
    {
        var window = GetMainWindow();
        if (window is null) return;
        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.Tr("installs.picker.selectExistingClone"),
            AllowMultiple = false,
        });
        var picked = folders?.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(picked)) return;

        if (Installs.Any(r => string.Equals(r.RepoRoot, picked, StringComparison.OrdinalIgnoreCase)))
        {
            _shell.SetStatus(L.Tr("installs.status.alreadyInList"), StatusKind.Info);
            return;
        }

        var install = await _installService.LoadAsync(picked);
        if (!install.IsBasisProject)
        {
            _shell.SetStatus(L.Tr("installs.status.notBasisCheckout"), StatusKind.Error);
            return;
        }
        var alias = await BasisPM.App.Services.Dialogs.PromptAliasAsync(L.Tr("installs.dialog.nameThisInstall"), picked, install.Name);
        install.Alias = string.IsNullOrWhiteSpace(alias) ? null : alias;
        var row = AddRow(install, activate: true);
        await PersistAsync();
        _ = RefreshBasisStateAsync(row, allowFetch: true);
        var note = install.HasProject ? "" : L.Tr("installs.status.noUnityDetectedNote");
        _shell.SetStatus(L.Tr("installs.status.added", install.Name, note), install.HasProject ? StatusKind.Success : StatusKind.Info);
    }

    private async Task FindProjectsAsync()
    {
        var window = GetMainWindow();
        if (window is null) return;
        var startIn = Installs.Select(r => Path.GetDirectoryName(r.RepoRoot)).FirstOrDefault(Directory.Exists);
        if (await FindProjectsWindow.PickFolderAsync(window, startIn) is not { Length: > 0 } folder) return;
        var search = new FindProjectsViewModel(_installService, Installs.Select(r => r.Install).ToList());
        _ = search.SearchAsync(folder);
        var picked = await new FindProjectsWindow { DataContext = search }.ShowDialog<IReadOnlyList<FoundProject>?>(window);
        if (picked is { Count: > 0 }) await AddFoundAsync(picked);
    }

    public async Task<int> AddFoundAsync(IReadOnlyList<FoundProject> projects)
    {
        var added = new List<InstallRow>();
        foreach (var project in projects)
        {
            if (Installs.Any(r => Platform.PathsEqual(r.RepoRoot, project.RepoRoot) || Platform.PathsEqual(r.Install.ProjectPath, project.ProjectPath))) continue;
            var alias = string.Equals(project.Name, Path.GetFileName(project.RepoRoot), StringComparison.Ordinal) ? null : project.Name;
            var install = await _installService.LoadAsync(project.RepoRoot, alias);
            if (install.IsBasisProject) added.Add(AddRow(install, activate: _activeRow is null));
        }
        if (added.Count == 0) return 0;
        await PersistAsync();
        _ = RefreshBasisStatesAsync(added);
        _shell.SetStatus(added.Count == 1 ? L.Tr("installs.status.foundAddedOne", added[0].Name) : L.Tr("installs.status.foundAdded", added.Count), StatusKind.Success);
        return added.Count;
    }

    private async Task RefreshBasisStatesAsync(IReadOnlyList<InstallRow> rows)
    {
        foreach (var row in rows) await RefreshBasisStateAsync(row, allowFetch: true);
    }

    private async Task NewProjectAsync()
    {
        if (!_git.IsAvailable)
        {
            _shell.SetStatus(L.Tr("installs.status.gitNotFound"), StatusKind.Error);
            return;
        }

        var choice = await ChooseNewProjectAsync(await Task.Run(UnityEditorLocator.DefaultProjectsFolder));
        if (choice is null || string.IsNullOrEmpty(choice.Folder))
        {
            return;
        }
        var picked = choice.Folder;
        if (Installs.Any(r => string.Equals(r.RepoRoot, picked, StringComparison.OrdinalIgnoreCase)))
        {
            _shell.SetStatus(L.Tr("installs.status.alreadyInList"), StatusKind.Info);
            return;
        }
        if (Directory.Exists(picked) && Directory.EnumerateFileSystemEntries(picked).Any())
        {
            _shell.SetStatus(L.Tr("installs.status.cloneFolderNotEmpty"), StatusKind.Error);
            return;
        }
        if (DiskSpace.ForPath(picked) is { } space && space.FreeBytes < DiskSpace.NewProjectBytes
            && !await BasisPM.App.Services.Dialogs.ConfirmAsync(L.Tr("dialog.newProject.lowSpaceTitle"), L.Tr("dialog.newProject.lowSpaceBody", DiskSpace.Human(space.FreeBytes), space.DriveName, DiskSpace.Human(DiskSpace.NewProjectBytes))))
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(picked);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            DiagnosticLog.Write($"Creating the new project folder {picked}", ex);
            _shell.SetStatus(L.Tr("installs.status.setupFailed", ex.Message), StatusKind.Error, Path.GetFileName(picked));
            return;
        }
        if (choice.UsesBpm)
        {
            await SetUpBpmProjectAsync(picked, choice);
            return;
        }
        await CloneNewProjectAsync(picked, choice.LeaveOut, choice.Url, choice.At, choice.DisplayName, choice.Engine);
    }

    private async Task SetUpBpmProjectAsync(string picked, NewProjectChoice choice)
    {
        var key = "setup|" + picked;
        Task Retry() => SetUpBpmProjectAsync(picked, choice);
        if (Directory.Exists(picked) && Directory.EnumerateFileSystemEntries(picked).Any())
        {
            _shell.SetStatus(L.Tr("installs.status.cloneFolderNotEmpty"), StatusKind.Error);
            return;
        }
        var label = L.Tr("installs.status.settingUpProject");
        _shell.SetStatus(label, StatusKind.Info, Path.GetFileName(picked));
        var (activity, cancel) = _shell.BeginCancellableActivity(label, Path.GetFileName(picked));
        var bpm = new BpmService(_git, _projects) { PackageLists = _shell.PackagesVM.RegistryPackageListsAsync, Catalogs = _ => _shell.PackagesVM.CatalogForSetupAsync() };
        BpmResult result;
        try
        {
            void Progress(string line) => ReportActivity(activity, line);
            result = await Task.Run(() => bpm.InitAsync(choice.Initialization with { ProjectPath = picked }, Progress, cancel));
            if (result.Ok && choice.PackageLists is { Count: > 0 } lists)
            {
                var added = await AddPackageListsAsync(bpm, picked, lists, Progress, cancel);
                result = new BpmResult(added.Ok, result.Issues.Concat(added.Issues).ToList(), result.Done.Concat(added.Done).ToList());
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            _shell.SetStatus(L.Tr("installs.status.setupCancelled", picked), StatusKind.Info, Path.GetFileName(picked));
            return;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Setting up a project from bpm-manifest.json", ex);
            _shell.SetStatus(L.Tr("installs.status.setupFailed", ex.Message), StatusKind.Error, Path.GetFileName(picked), Retry, key);
            return;
        }
        finally
        {
            _shell.EndActivity(activity);
        }
        if (!result.Ok)
        {
            var first = result.Issues.FirstOrDefault(i => i.Level == BpmIssueLevel.Error)?.Message ?? result.Summary;
            var layout = choice.Engine?.Layout(picked) ?? _projects.Layout(picked);
            _shell.SetStatus(L.Tr("installs.status.setupFailed", first), StatusKind.Error, Path.GetFileName(picked), BpmStore.Exists(layout) ? null : Retry, key);
            if (!BpmStore.Exists(layout))
            {
                return;
            }
        }
        else
        {
            _shell.ClearFailure(key);
        }
        var install = await _installService.LoadAsync(picked);
        if (!install.IsBasisProject)
        {
            _shell.SetStatus(L.Tr("installs.status.cloneMissingProject"), StatusKind.Error, Path.GetFileName(picked));
            return;
        }
        install.Alias = choice.DisplayName;
        AddRow(install, activate: true, opened: DateTimeOffset.UtcNow);
        await PersistAsync();
        if (result.Ok)
        {
            _shell.SetStatus(L.Tr("installs.status.projectSetUp", install.DisplayName), StatusKind.Success);
        }
        _shell.NavigateTo("packages");
    }

    /// <summary>Adds each chosen package list to a new project as a preset, then locks, restores and mounts once for all of them.</summary>
    private async Task<BpmResult> AddPackageListsAsync(BpmService bpm, string picked, IReadOnlyList<string> lists, Action<string> progress, CancellationToken cancel)
    {
        var issues = new List<BpmIssue>();
        var done = new List<string>();
        bool Step(BpmResult step)
        {
            issues.AddRange(step.Issues);
            done.AddRange(step.Done);
            return step.Ok;
        }
        var any = false;
        foreach (var list in lists)
        {
            progress(L.Tr("installs.status.addingPackageList", list));
            any |= Step(await Task.Run(() => bpm.AddPresetAsync(picked, list, cancel)));
        }
        if (any)
        {
            var catalog = await _shell.PackagesVM.CatalogForSetupAsync();
            if (Step(await Task.Run(() => bpm.ResolveAsync(picked, catalog, false, progress, cancel))) && Step(await Task.Run(() => bpm.RestoreAsync(picked, progress, cancel))))
            {
                Step(await bpm.MountAsync(picked, cancel));
            }
        }
        return new BpmResult(!issues.Any(i => i.Level == BpmIssueLevel.Error), issues, done);
    }

    public async Task CloneNewProjectAsync(string picked, IReadOnlyList<BasisPart> leaveOut, string? url = null, string? branch = null, string? displayName = null, ProjectEngine? selected = null)
    {
        var key = "clone|" + picked;
        Task Retry() => CloneNewProjectAsync(picked, leaveOut, url, branch, displayName, selected);
        try
        {
            if (Directory.Exists(picked) && Directory.EnumerateFileSystemEntries(picked).Any())
            {
                _shell.SetStatus(L.Tr("installs.status.cloneFolderNotEmpty"), StatusKind.Error);
                return;
            }
            var cloningText = L.Tr("installs.status.cloningBasis");
            _shell.SetStatus(cloningText, StatusKind.Info, Path.GetFileName(picked));
            var (activity, cancel) = _shell.BeginCancellableActivity(cloningText, Path.GetFileName(picked));
            ProjectService.CloneOutcome outcome;
            try
            {
                outcome = await _projects.CloneBasisWithBuildAsync(_git, picked, url ?? (selected ?? _projects.DefaultEngine).Basis.Url,
                    branch, leaveOut, line => ReportActivity(activity, line), cancel, selected);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                var cleaned = !_projects.IsProject(picked) && await Task.Run(() => EmptyFolder(picked));
                _shell.SetStatus(L.Tr(cleaned ? "installs.status.cloneCancelled" : "installs.status.cloneCancelledLeftovers", picked), StatusKind.Info, Path.GetFileName(picked));
                return;
            }
            finally
            {
                _shell.EndActivity(activity);
            }
            if (!outcome.CheckoutCompleted)
            {
                _shell.SetStatus(L.Tr("installs.status.cloneFailed", Tail(outcome.Result.Output)), StatusKind.Error, Path.GetFileName(picked), Retry, key);
                return;
            }
            _shell.ClearFailure(key);

            var install = await _installService.LoadAsync(picked);
            if (!install.IsBasisCheckout)
            {
                _shell.SetStatus(L.Tr("installs.status.cloneMissingProject"), StatusKind.Error, Path.GetFileName(picked));
                return;
            }

            install.Alias = displayName;
            var row = AddRow(install, activate: true, opened: DateTimeOffset.UtcNow);
            await PersistAsync();
            if (outcome.BuildIncomplete)
            {
                var message = outcome.BuildCancelled
                    ? "Clone completed; the client build was cancelled. The checkout is still available."
                    : $"Clone completed, but the client build failed. {outcome.BuildError}";
                _shell.SetStatus(message, StatusKind.Error, row.Name, () => RebuildClientAsync(row, outcome.Checkout), key);
                return;
            }
            _shell.SetStatus(leaveOut.Count == 0
                ? L.Tr("installs.status.basisCloned", install.DisplayName)
                : L.Tr("installs.status.basisClonedWithout", install.DisplayName, PartsText.Names(leaveOut)), StatusKind.Success);
            _shell.NavigateTo("packages");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Cloning a Basis installation", ex);
            _shell.SetStatus(L.Tr("installs.status.cloneError", ex.Message), StatusKind.Error, Path.GetFileName(picked), Retry, key);
        }
    }

    private static bool EmptyFolder(string folder)
    {
        try
        {
            FileRetry.DeleteDirectory(folder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Removing a cancelled clone from {folder}", ex);
            return false;
        }
    }

    private async Task<NewProjectChoice?> ChooseNewProjectAsync(string location)
    {
        var settings = await _settingsService.LoadAsync();
        if (settings.NewProjectLocation is { Length: > 0 } remembered && Directory.Exists(remembered))
        {
            location = remembered;
        }
        var choice = await BasisPM.App.Services.Dialogs.ChooseNewProjectAsync(new CloneBasisViewModel(location, settings.CloneLeaveOut, _git.ListRemoteBranchesAsync, _git.GetRemoteDefaultBranchAsync, _shell.PackagesVM.RegistryPackageListsAsync, _projects, _git));
        if (choice is null)
        {
            return null;
        }
        var used = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(choice.Folder));
        try { await _settingsService.UpdateAsync(s => { s.NewProjectLocation = used; if (!choice.UsesBpm) { s.CloneLeaveOut = choice.LeaveOut.Select(p => p.Id).ToList(); } }); }
        catch (Exception ex) { DiagnosticLog.Write("Remembering where new projects go and the parts to leave out", ex); }
        return choice;
    }

    private async Task EditPartsAsync(InstallRow? row)
    {
        if (row is null) return;
        if (!row.Install.IsGitRepo) { _shell.SetStatus(L.Tr("installs.status.notGitRepo", row.Name), StatusKind.Error); return; }
        if (!_git.IsAvailable) { _shell.SetStatus(L.Tr("installs.status.gitNotFound"), StatusKind.Error); return; }
        if (row.IsBusy) { _shell.SetStatus(L.Tr("installs.status.partsBusy", row.Name), StatusKind.Info, row.Name); return; }
        var model = new ProjectPartsViewModel(row.Name, () => _parts.ScanAsync(row.RepoRoot, row.ProjectPath));
        _ = model.LoadAsync();
        if (await BasisPM.App.Services.Dialogs.EditPartsAsync(model) is { } choice) await SetPartsAsync(row, choice.LeaveOut, choice.DeleteIgnored);
    }

    public async Task IncludePartAsync(BasisInstall install, BasisPart part)
    {
        var row = Installs.FirstOrDefault(r => Platform.PathsEqual(r.RepoRoot, install.RepoRoot));
        if (row is null) return;
        IReadOnlyList<BasisPart> leftOut;
        try { leftOut = await _parts.LeftOutAsync(row.RepoRoot, row.ProjectPath); }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Reading the parts left out of {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.partsFailed", row.Name, ex.Message), StatusKind.Error, row.Name);
            return;
        }
        await SetPartsAsync(row, leftOut.Where(p => p != part).ToList(), deleteIgnored: false);
    }

    public Task<BasisPartsResult?> SetPartsAsync(InstallRow row, IReadOnlyCollection<BasisPart> leaveOut, bool deleteIgnored) =>
        _shell.Work.RunAsync(row.RepoRoot, L.Tr("installs.status.changingParts", row.Name), () => SetPartsNowAsync(row, leaveOut, deleteIgnored),
            running => _shell.SetStatus(L.Tr("shell.work.waiting", running), StatusKind.Info, row.Name));

    private async Task<BasisPartsResult?> SetPartsNowAsync(InstallRow row, IReadOnlyCollection<BasisPart> leaveOut, bool deleteIgnored)
    {
        if (row.IsBusy) { _shell.SetStatus(L.Tr("installs.status.partsBusy", row.Name), StatusKind.Info, row.Name); return null; }
        var key = "parts|" + row.RepoRoot;
        Task Retry() => SetPartsAsync(row, leaveOut, deleteIgnored);
        row.IsBusy = true;
        var changing = L.Tr("installs.status.changingParts", row.Name);
        _shell.SetStatus(changing, StatusKind.Info, row.Name);
        var activity = _shell.BeginActivity(changing, row.Name);
        BasisPartsResult result;
        try { result = await _parts.ApplyAsync(row.RepoRoot, row.ProjectPath, leaveOut, deleteIgnored); }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Changing the parts of {row.RepoRoot}", ex);
            _shell.SetStatus(L.Tr("installs.status.partsFailed", row.Name, ex.Message), StatusKind.Error, row.Name, Retry, key);
            return null;
        }
        finally
        {
            row.IsBusy = false;
            _shell.EndActivity(activity);
        }
        var kind = !result.Ok ? StatusKind.Error : result.Kept.Count > 0 ? StatusKind.Info : StatusKind.Success;
        _shell.SetStatus(PartsText.Describe(row.Name, result), kind, row.Name, kind == StatusKind.Error ? Retry : null, key);
        if (kind != StatusKind.Error) _shell.ClearFailure(key);
        await RefreshGitInfoAsync(row, fetch: false);
        if (result.Changed && row.IsActive) _shell.ServerVM.SetActiveInstall(row.Install);
        return result;
    }

    // Launches the install's Unity project — the resolved Basis/Basis subfolder (install.ProjectPath) —
    // in the editor matching its ProjectVersion, falling back to Unity Hub when that version isn't installed.
    // The shell method reports its own status and handles the "no Unity project" case.
    private void OpenInUnity(InstallRow? row)
    {
        if (row is null) return;
        _ = _shell.OpenProjectInUnityAsync(row.Install);
    }

    // Takes the project off the list once the user confirms; its files stay on disk.
    private async Task RemoveAsync(InstallRow? row)
    {
        if (row is null || !Installs.Contains(row))
        {
            return;
        }
        var confirmed = await BasisPM.App.Services.Dialogs.ConfirmAsync(
            L.Tr("installs.dialog.removeConfirmTitle"),
            L.Tr("installs.dialog.removeConfirmHeading", row.Name) + "\n\n" + L.Tr("installs.tooltip.remove"));
        if (!confirmed || !Installs.Contains(row))
        {
            return;
        }
        await ForgetAsync(row, deleted: false);
    }

    private async Task DeleteAsync(InstallRow? row)
    {
        if (row is null || !Installs.Contains(row))
        {
            return;
        }
        var confirmed = await BasisPM.App.Services.Dialogs.ConfirmAsync(
            L.Tr("installs.dialog.deleteConfirmTitle"),
            L.Tr("installs.dialog.deleteConfirmBody", row.Name, row.RepoRoot));
        if (!confirmed)
        {
            return;
        }
        await DeleteFromDiskAsync(row);
    }

    private Task DeleteFromDiskAsync(InstallRow row) =>
        Queued(row, L.Tr("installs.status.deleting", row.Name), async () =>
        {
            if (!Installs.Contains(row)) return;
            row.IsBusy = true;
            _shell.SetStatus(L.Tr("installs.status.deleting", row.Name), StatusKind.Info, row.Name);
            try
            {
                await BasisInstallService.DeleteFolderAsync(row.RepoRoot);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Deleting Basis installation {row.RepoRoot}", ex);
                row.IsBusy = false;
                // Leave the row in place so the user can retry (e.g. after closing Unity, which locks files).
                _shell.SetStatus(L.Tr("installs.status.deleteFailed", row.Name, ex.Message), StatusKind.Error, row.Name, () => DeleteFromDiskAsync(row), "delete|" + row.RepoRoot);
                return;
            }
            _shell.ClearFailure("delete|" + row.RepoRoot);
            await ForgetAsync(row, deleted: true);
        });

    private async Task ForgetAsync(InstallRow row, bool deleted)
    {
        Installs.Remove(row);
        SyncPackageProjects();
        _shell.RefreshBasisUpdateNotice();
        if (_activeRow == row)
        {
            _shell.CloseProject();
            _activeRow = null;
            OnPropertyChanged(nameof(ActiveRow));
            var next = Installs.FirstOrDefault();
            if (next is not null) Activate(next, null);
            else _shell.ClearActiveInstall();
        }
        await PersistAsync();
        _shell.SetStatus(deleted ? L.Tr("installs.status.deleted", row.Name) : L.Tr("installs.status.removed", row.Name), StatusKind.Info);
    }

    private async Task PersistAsync()
    {
        var installs = Installs.Select(r => r.RepoRoot).ToList();
        var aliases = Installs
            .Where(r => !string.IsNullOrWhiteSpace(r.Install.Alias))
            .ToDictionary(r => r.RepoRoot, r => r.Install.Alias!, StringComparer.OrdinalIgnoreCase);
        var added = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var opened = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Installs)
        {
            added[row.RepoRoot] = row.Added;
            if (row.LastOpened is { } at)
            {
                opened[row.RepoRoot] = at;
            }
        }
        await _settingsService.UpdateAsync(settings =>
        {
            settings.Installs = installs;
            settings.InstallAliases = aliases;
            settings.InstallAdded = added;
            settings.InstallOpened = opened;
        });
    }

    private static string Tail(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines.Length == 0 ? "" : lines[^1].Trim();
    }

    private void ReportActivity(Guid activity, string message, string? project = null) =>
        Dispatcher.UIThread.Post(() =>
        {
            _shell.SetStatus(message, StatusKind.Info, project ?? _shell.ProjectOf(activity));
            _shell.ReportActivity(activity, message);
        });

    private static Window? GetMainWindow() =>
        Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d ? d.MainWindow : null;
}

public sealed class InstallRow : ObservableObject
{
    private string _branch = "…";
    private string _commit = "";
    private string _gitSummary = L.Tr("installs.git.checking");
    private int _changeCount;
    private bool _isBusy;
    private bool _isActive;

    public BasisInstall Install { get; private set; }

    public InstallRow(BasisInstall install) => Install = install;

    // This project's failed tasks and fixes from Needs attention, so they show on the project and not only in Settings.
    public System.Collections.ObjectModel.ObservableCollection<BlockerItem> Problems { get; } = new();
    public bool HasProblems => Problems.Count > 0;

    public void SetProblems(IEnumerable<BlockerItem> problems)
    {
        Problems.Clear();
        foreach (var problem in problems)
        {
            Problems.Add(problem);
        }
        OnPropertyChanged(nameof(HasProblems));
    }

    public DateTimeOffset Added { get; init; }
    public DateTimeOffset? LastOpened { get; set; }

    public string Name => Install.DisplayName;
    public string FolderName => Install.Name;
    public string RepoRoot => Install.RepoRoot;
    public string ProjectPath => Install.ProjectPath;
    public string EditorVersion => Install.EditorVersion;
    public bool HasProject => Install.HasProject;
    public bool HasUnityProject => Install.HasUnityProject;
    public bool ShowsBasisChanges => Install.HasProject && !Install.IsContentProject;
    public bool IsGitRepo => Install.IsGitRepo;
    public bool CanChangeBranch => Install.IsGitRepo || Install.TakesBasisFromBpm;
    private bool ShowsBpmPin => Install.TakesBasisFromBpm && !Install.IsGitRepo;
    public string? BpmCheckout { get; private set; }
    public string? BpmBranch { get; private set; }
    public string ChangeBranchTooltip => L.Tr(ShowsBpmPin ? "installs.tooltip.changeBpmBranch" : "installs.tooltip.changeBranch", EngineName);

    public void SetBpmPin(string? checkout, string? branch, string commit)
    {
        BpmCheckout = checkout;
        BpmBranch = branch;
        if (ShowsBpmPin)
        {
            Branch = branch ?? commit;
            Commit = branch is null ? "" : commit;
            RaiseBranch();
        }
    }
    public string EditorLabel => Install.HasProject ? Install.EditorLabel : L.Tr("installs.row.noUnityProject");
    public string EngineName => Install.Engine.Name;
    public string EditorTooltip => HasUnityProject ? L.Tr("installs.tooltip.unityVersion") : EditorLabel;
    public string EditorVersionValue => Install.HasProject ? Install.EditorVersion : L.Tr("installs.row.noUnityProject");

    public string Branch { get => _branch; set { if (SetField(ref _branch, value)) RaiseBranch(); } }
    public string Commit { get => _commit; set { if (SetField(ref _commit, value)) RaiseBranch(); } }
    public string BranchCommit => string.IsNullOrEmpty(_commit) ? _branch : $"{_branch} · {_commit}";
    public string BranchCaption => L.Tr(ShowsBpmPin ? "installs.header.basisBranch" : "installs.header.projectBranch");
    public string BranchTooltip => ShowsBpmPin ? L.Tr("installs.tooltip.bpmBranch", BranchCommit) : IsGitRepo ? L.Tr("installs.tooltip.branch", BranchCommit) : L.Tr("installs.tooltip.branchNoGit");
    public string GitSummary { get => _gitSummary; set => SetField(ref _gitSummary, value); }
    public int ChangeCount { get => _changeCount; set { if (SetField(ref _changeCount, value)) OnPropertyChanged(nameof(HasLocalChanges)); } }
    public bool HasLocalChanges => _changeCount > 0;
    public bool IsBusy { get => _isBusy; set => SetField(ref _isBusy, value); }
    public bool IsActive { get => _isActive; set => SetField(ref _isActive, value); }
    private int _remoteBehind;
    public int RemoteBehind
    {
        get => _remoteBehind;
        set
        {
            if (SetField(ref _remoteBehind, value))
            {
                OnPropertyChanged(nameof(TeamHasUpdates));
                OnPropertyChanged(nameof(TeamPillText));
                OnPropertyChanged(nameof(HighlightUpdates));
                OnPropertyChanged(nameof(ShowsUpdateNotice));
                OnPropertyChanged(nameof(UpdateNoticeText));
            }
        }
    }
    public bool TeamHasUpdates => _remoteBehind > 0;
    public string TeamPillText => _remoteBehind == 1 ? L.Tr("installs.team.updateCountOne") : L.Tr("installs.team.updateCount", _remoteBehind);

    private IReadOnlyList<BasisPart> _leftOutParts = Array.Empty<BasisPart>();

    public IReadOnlyList<BasisPart> LeftOutParts
    {
        get => _leftOutParts;
        set
        {
            if (_leftOutParts.SequenceEqual(value)) return;
            _leftOutParts = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLeftOutParts));
            OnPropertyChanged(nameof(LeftOutText));
        }
    }

    public bool HasLeftOutParts => _leftOutParts.Count > 0;
    public string LeftOutText => HasLeftOutParts ? L.Tr("installs.row.leftOut", PartsText.Names(_leftOutParts)) : "";

    private BasisUpdateCheck? _basisCheck;
    private bool _isCheckingBasis;

    public BasisUpdateCheck? BasisCheck => _basisCheck;
    public DateTimeOffset? BasisCheckedAt { get; set; }
    public bool ShowsUpdateNotice => BasisUpdateAvailable || (TeamHasUpdates && !BasisUpdateInProgress);
    public string UpdateNoticeText => !BasisUpdateAvailable ? L.Tr("installs.team.tooltip")
        : _basisCheck!.Behind is > 1 and var behind ? L.Tr("project.notice.basisUpdateCount", _basisCheck.BasisBranch, behind)
        : L.Tr("project.notice.basisUpdate", _basisCheck.BasisBranch);
    public bool IsCheckingBasis { get => _isCheckingBasis; set { if (SetField(ref _isCheckingBasis, value)) RaiseBasisState(); } }
    public bool BasisUpdateInProgress => _basisCheck?.InProgress == true;
    public bool BranchSwitchInProgress => BasisUpdateInProgress && _basisCheck!.Operation == BasisOperation.BranchSwitch;
    public bool BasisUpdateAvailable => _basisCheck is { Status: BasisUpdateStatus.UpdateAvailable, InProgress: false };
    public bool HighlightUpdates => BasisUpdateAvailable || BasisUpdateInProgress || TeamHasUpdates;
    public bool BasisPillMuted => !BasisUpdateAvailable && !BasisUpdateInProgress && (_isCheckingBasis || _basisCheck?.Status is BasisUpdateStatus.UpToDate or BasisUpdateStatus.Error);
    public string? BasisRemoteSha => _basisCheck?.RemoteSha;
    public bool ShowsBasisVersion => ShowsBasisChanges && !ShowsBpmPin && _basisCheck is { Status: BasisUpdateStatus.UpToDate or BasisUpdateStatus.UpdateAvailable } && _basisCheck.BasisBranch.Length > 0;
    public string BasisVersionText => _basisCheck?.BaseSha is { Length: > 0 } sha ? $"{_basisCheck.BasisBranch} · {sha[..Math.Min(7, sha.Length)]}" : _basisCheck?.BasisBranch ?? "";
    public int? BasisBehind => _basisCheck?.Behind;

    public string BasisPillText
    {
        get
        {
            if (BranchSwitchInProgress) return L.Tr("installs.basis.switchInProgress");
            if (BasisUpdateInProgress) return L.Tr("installs.basis.inProgress");
            if (BasisUpdateAvailable)
                return _basisCheck!.Behind switch
                {
                    1 => L.Tr("installs.basis.updateCountOne"),
                    int n and > 1 => L.Tr("installs.basis.updateCount", n),
                    _ => L.Tr("installs.basis.updateAvailable"),
                };
            if (_isCheckingBasis) return L.Tr("installs.basis.checking");
            return _basisCheck?.Status switch
            {
                BasisUpdateStatus.UpToDate => L.Tr("installs.basis.upToDate", _basisCheck.BasisBranch),
                BasisUpdateStatus.Error => L.Tr("installs.basis.checkFailed"),
                _ => "",
            };
        }
    }

    public string BasisPillTooltip => _basisCheck?.Detail ?? (BasisUpdateAvailable ? L.Tr("installs.tooltip.basisUpdateAvailable", _basisCheck!.BasisBranch)
        : L.Tr("installs.basis.tooltip", _basisCheck?.BasisBranch ?? BasisInstallService.DefaultBranch));
    public string UpdateButtonLabel => BranchSwitchInProgress ? L.Tr("installs.button.finishSwitch")
        : BasisUpdateInProgress ? L.Tr("installs.button.finishUpdate") : L.Tr("installs.button.updateBasis");
    public string UpdateButtonTooltip => BranchSwitchInProgress ? L.Tr("installs.tooltip.finishSwitch")
        : BasisUpdateInProgress ? L.Tr("installs.tooltip.finishUpdate") : L.Tr("installs.tooltip.updateBasis", EngineName);

    public void ApplyBasisCheck(BasisUpdateCheck? check)
    {
        _basisCheck = check;
        RaiseBasisState();
    }

    private void RaiseBasisState()
    {
        OnPropertyChanged(nameof(BasisCheck));
        OnPropertyChanged(nameof(BasisUpdateInProgress));
        OnPropertyChanged(nameof(BranchSwitchInProgress));
        OnPropertyChanged(nameof(BasisUpdateAvailable));
        OnPropertyChanged(nameof(HighlightUpdates));
        OnPropertyChanged(nameof(BasisPillMuted));
        OnPropertyChanged(nameof(BasisRemoteSha));
        OnPropertyChanged(nameof(ShowsBasisVersion));
        OnPropertyChanged(nameof(BasisVersionText));
        OnPropertyChanged(nameof(BasisBehind));
        OnPropertyChanged(nameof(BasisPillText));
        OnPropertyChanged(nameof(BasisPillTooltip));
        OnPropertyChanged(nameof(UpdateButtonLabel));
        OnPropertyChanged(nameof(UpdateButtonTooltip));
        OnPropertyChanged(nameof(ShowsUpdateNotice));
        OnPropertyChanged(nameof(UpdateNoticeText));
    }

    public void RefreshName() => OnPropertyChanged(nameof(Name));

    private void RaiseBranch()
    {
        OnPropertyChanged(nameof(BranchCommit));
        OnPropertyChanged(nameof(BranchTooltip));
    }

    public void UpdateInstall(BasisInstall install)
    {
        Install = install;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(EditorVersion));
        OnPropertyChanged(nameof(EngineName));
        OnPropertyChanged(nameof(EditorTooltip));
        OnPropertyChanged(nameof(EditorLabel));
        OnPropertyChanged(nameof(EditorVersionValue));
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(HasUnityProject));
        OnPropertyChanged(nameof(IsGitRepo));
        OnPropertyChanged(nameof(CanChangeBranch));
        OnPropertyChanged(nameof(ChangeBranchTooltip));
        OnPropertyChanged(nameof(BranchCaption));
        OnPropertyChanged(nameof(ShowsBasisChanges));
        OnPropertyChanged(nameof(ShowsBasisVersion));
        RaiseBranch();
    }
}
