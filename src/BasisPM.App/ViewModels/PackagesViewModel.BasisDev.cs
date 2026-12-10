using System.Collections.ObjectModel;
using BasisPM.App.Localization;
using BasisPM.App.Services;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed partial class PackagesViewModel
{
    private BasisDevService? _basisDevService;
    private BasisDevReport _basisDevReport = BasisDevReport.Empty;
    private Dictionary<string, BasisDevItem> _basisDevItems = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<BasisDevPackage> _basisDevStale = Array.Empty<BasisDevPackage>();
    private IReadOnlyList<string> _basisDevDownloads = Array.Empty<string>();
    private readonly HashSet<string> _basisDevAutoFixed = new(StringComparer.Ordinal);
    private BasisInstall? _basisDevItemsInstall;
    private string? _basisDevItemsLanguage;
    private bool _basisDevItemsDirty = true;
    private bool _scanningBasisDev;
    private bool _rescanBasisDev;
    private RelayCommand<BasisDevChoice>? _runBasisDevChoiceCommand;
    private RelayCommand? _fixBasisDevRecordsCommand;
    private RelayCommand? _restoreAllClonesCommand;
    private RelayCommand? _deleteAllClonesCommand;
    private RelayCommand<PackageRow>? _sendToBasisCommand;

    private BasisDevService BasisDev => _basisDevService ??= new BasisDevService(_gitService, _projectService, _mountRegistry, _mountService, Updates);

    public ObservableCollection<BasisDevItem> BasisDevIssues { get; } = new();
    public bool HasBasisDevIssues => BasisDevIssues.Count > 0 || _basisDevDownloads.Count > 0 || _basisDevStale.Count > 0;
    public bool HasBasisDevDecisions => BasisDevIssues.Count > 0;
    public bool HasBasisDevDownloads => _basisDevDownloads.Count > 0;
    public string BasisDevTitle => BasisDevIssues.Count > 0 ? L.Tr("basisdev.banner.titleDecide", BasisDevIssues.Count) : L.Tr("basisdev.banner.titleDownload", _basisDevDownloads.Count);
    public string BasisDevDownloadText => L.Tr("basisdev.banner.summaryDownload", string.Join(", ", _basisDevDownloads));
    public bool HasBasisDevStale => _basisDevStale.Count > 0;
    public int RestorableCloneCount => BasisDevIssues.Count(i => i.Package.Actions.Contains(BasisDevAction.UseClone));
    public int DeletableCloneCount => BasisDevIssues.Count(i => i.Package.Actions.Contains(BasisDevAction.Release));
    public bool CanRestoreAllClones => RestorableCloneCount > 1;
    public bool CanDeleteAllClones => DeletableCloneCount > 1;
    public string RestoreAllClonesLabel => L.Tr("basisdev.button.restoreClones", RestorableCloneCount);
    public string DeleteAllClonesLabel => L.Tr("basisdev.button.deleteClones", DeletableCloneCount);
    public bool CanFixBasisDevRecords => _basisDevReport.SafeFixes.Count > 0;
    public string BasisDevStaleText => L.Tr("basisdev.stale.summary", _basisDevStale.Count, string.Join(", ", _basisDevStale.Select(p => p.Id)));

    public RelayCommand<BasisDevChoice> RunBasisDevChoiceCommand => _runBasisDevChoiceCommand ??= new RelayCommand<BasisDevChoice>(RunBasisDevChoiceAsync);
    public RelayCommand FixBasisDevRecordsCommand => _fixBasisDevRecordsCommand ??= new RelayCommand(FixBasisDevRecordsAsync);
    public RelayCommand RestoreAllClonesCommand => _restoreAllClonesCommand ??= new RelayCommand(() => RunAllClonesAsync(BasisDevAction.UseClone));
    public RelayCommand DeleteAllClonesCommand => _deleteAllClonesCommand ??= new RelayCommand(() => RunAllClonesAsync(BasisDevAction.Release));
    public RelayCommand<PackageRow> SendToBasisCommand => _sendToBasisCommand ??= new RelayCommand<PackageRow>(row =>
        row is null || _install is null ? Task.CompletedTask : _shell.OpenBasisChangesAsync(_install, row.Name));

    private IEnumerable<MountRecord> ActiveMounts(BasisInstall install)
    {
        var report = BasisDev.Scan(install);
        foreach (var mount in _mountService.ListMounts(install.UnityProjectPath))
            if (report.Find(mount.PackageId) is { CloneActive: true }) yield return mount;
    }

    private void ClearBasisDevState()
    {
        _basisDevReport = BasisDevReport.Empty;
        _basisDevItemsDirty = true;
        ApplyBasisDevState();
    }

    private async Task ScanBasisDevAsync()
    {
        if (_scanningBasisDev) { _rescanBasisDev = true; return; }
        if (_install is null || !_install.HasUnityProject) { ClearBasisDevState(); return; }
        _scanningBasisDev = true;
        try
        {
            var install = _install;
            var report = await Task.Run(() => BasisDev.ScanAsync(install));
            if (report.SafeFixes.Count > 0 && !IsBusy && _basisDevAutoFixed.Add(install.UnityProjectPath + "|" + string.Join(",", report.SafeFixes.Select(p => p.Id).Order(StringComparer.Ordinal))))
            {
                var listing = report.Packages.Where(p => p.Issues.Contains(BasisDevIssueKind.Unlisted)).Select(p => p.Id).ToList();
                var fixedUp = await Task.Run(() => BasisDev.ReconcileAsync(install));
                if (fixedUp.Ok)
                {
                    report = await Task.Run(() => BasisDev.ScanAsync(install));
                    if (listing.Count > 0)
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => SetStatus(L.Tr("basisdev.status.autoListed", string.Join(", ", listing)), StatusKind.Info, install.DisplayName));
                }
                else DiagnosticLog.Write("Fixing .basisdev records", new InvalidOperationException(fixedUp.Message));
            }
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(install, _install)) return;
                _basisDevReport = report;
                _basisDevItemsDirty = true;
                ApplyBasisDevState();
            });
        }
        catch (Exception ex) { DiagnosticLog.Write("Scanning the project's package sources and .basisdev clones", ex); }
        finally
        {
            _scanningBasisDev = false;
            if (_rescanBasisDev) { _rescanBasisDev = false; _ = ScanBasisDevAsync(); }
        }
    }

    private void ApplyBasisDevState()
    {
        var install = _install;
        if (_basisDevItemsDirty || !ReferenceEquals(install, _basisDevItemsInstall) || _basisDevItemsLanguage != Localizer.Instance.CurrentCode)
            RebuildBasisDevItems(install);
        foreach (var row in Available) row.BasisDev = _basisDevItems.GetValueOrDefault(row.Name);
    }

    private void RebuildBasisDevItems(BasisInstall? install)
    {
        _basisDevItemsDirty = false;
        _basisDevItemsInstall = install;
        _basisDevItemsLanguage = Localizer.Instance.CurrentCode;
        _basisDevItems = new Dictionary<string, BasisDevItem>(StringComparer.OrdinalIgnoreCase);
        BasisDevIssues.Clear();
        var stale = new List<BasisDevPackage>();
        var downloads = new List<string>();
        if (install is not null && string.Equals(_basisDevReport.UnityProjectPath, install.UnityProjectPath, StringComparison.Ordinal))
        {
            foreach (var package in _basisDevReport.Packages)
            {
                var item = new BasisDevItem(package, install);
                _basisDevItems[package.Id] = item;
                if (package.Issues.Count == 1 && package.Issues[0] == BasisDevIssueKind.StaleRecord) stale.Add(package);
                else if (IsDownloadOnly(package)) downloads.Add(package.Id);
                else if (package.Issues.Count > 0) BasisDevIssues.Add(item);
            }
        }
        _basisDevStale = stale;
        _basisDevDownloads = downloads;
        OnPropertyChanged(nameof(HasBasisDevIssues));
        OnPropertyChanged(nameof(HasBasisDevDecisions));
        OnPropertyChanged(nameof(HasBasisDevDownloads));
        OnPropertyChanged(nameof(BasisDevTitle));
        OnPropertyChanged(nameof(BasisDevDownloadText));
        OnPropertyChanged(nameof(HasBasisDevStale));
        OnPropertyChanged(nameof(CanFixBasisDevRecords));
        OnPropertyChanged(nameof(BasisDevStaleText));
        OnPropertyChanged(nameof(CanRestoreAllClones));
        OnPropertyChanged(nameof(CanDeleteAllClones));
        OnPropertyChanged(nameof(RestoreAllClonesLabel));
        OnPropertyChanged(nameof(DeleteAllClonesLabel));
        OnPropertyChanged(nameof(CanRestoreAll));
        OnPropertyChanged(nameof(RestorableCount));
        OnPropertyChanged(nameof(RestoreAllLabel));
    }

    private static bool IsDownloadOnly(BasisDevPackage package) =>
        package.Issues.Count > 0 && package.Issues.All(i => i is BasisDevIssueKind.MissingClone or BasisDevIssueKind.VersionMismatch)
        && (package.Actions.Contains(BasisDevAction.Reclone) || package.Actions.Contains(BasisDevAction.Switch));

    private async Task RunBasisDevChoiceAsync(BasisDevChoice? choice)
    {
        if (choice is null || _install is null || !_install.HasUnityProject) return;
        await RunBasisDevChoiceAsync(_install, choice);
    }

    private Task RunBasisDevChoiceAsync(BasisInstall install, BasisDevChoice choice) =>
        PackageWorkAsync(install, choice.Item.Id, L.Tr("basisdev.status.working", choice.Item.Id), async () =>
        {
            var id = choice.Item.Id;
            var key = QueueKey(install, id);
            Task Retry() => RunBasisDevChoiceAsync(install, choice);
            IsBusy = true;
            SetStatus(L.Tr("basisdev.status.working", id), StatusKind.Info, install.DisplayName);
            try
            {
                void Progress(string line) => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(line, StatusKind.Info, install.DisplayName));
                BasisDev.ApproveUpdate = choice.Action == BasisDevAction.Switch ? ListedReview(install) : null;
                var result = await BasisDev.ApplyAsync(install, id, choice.Action, force: false, Progress);
                if (!result.Ok && result.NeedsForce)
                {
                    var confirmed = choice.Action == BasisDevAction.UseClone
                        ? await Dialogs.ConfirmAsync(L.Tr("basisdev.confirm.committedTitle"), L.Tr("basisdev.confirm.committedBody", id, choice.Item.Package.ManifestValue ?? ""))
                        : await Dialogs.ConfirmAsync(L.Tr("basisdev.confirm.localWorkTitle"), L.Tr("basisdev.confirm.localWorkBody", id, choice.Item.Clone ?? ""));
                    if (!confirmed)
                    {
                        SetStatus(L.Tr("basisdev.status.cancelled", id), StatusKind.Info, install.DisplayName);
                        return;
                    }
                    result = await BasisDev.ApplyAsync(install, id, choice.Action, force: true, Progress);
                }
                if (result.Ok)
                {
                    _mountEditedIds.Remove(id);
                    _mountEditSummaries.Remove(id);
                    SetStatus(SucceededText(choice.Action, id), StatusKind.Success, install.DisplayName, key: key);
                }
                else SetStatus(L.Tr("basisdev.status.failed", id, result.Message), StatusKind.Error, install.DisplayName, Retry, key);
                await ReloadInstalledAsync();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"Reconciling {id}", ex);
                SetStatus(L.Tr("basisdev.status.failed", id, ex.Message), StatusKind.Error, install.DisplayName, Retry, key);
            }
            finally
            {
                BasisDev.ApproveUpdate = null;
                IsBusy = false;
            }
        });

    private async Task RunAllClonesAsync(BasisDevAction action)
    {
        if (_install is not { HasUnityProject: true } install) return;
        var ids = BasisDevIssues.Where(i => i.Package.Actions.Contains(action)).Select(i => i.Id).ToList();
        if (ids.Count == 0) return;
        var delete = action == BasisDevAction.Release;
        if (delete && !await Dialogs.ConfirmAsync(L.Tr("basisdev.confirm.deleteAllTitle", ids.Count), L.Tr("basisdev.confirm.deleteAllBody", string.Join(", ", ids)))) return;
        await ProjectWorkAsync(install, delete ? DeleteAllClonesLabel : RestoreAllClonesLabel, async () =>
        {
            var key = "basisdev-all|" + install.UnityProjectPath;
            var done = new List<string>();
            var failed = new List<string>();
            var needsForce = new List<string>();
            IsBusy = true;
            try
            {
                async Task Apply(string id, bool force)
                {
                    SetStatus(L.Tr("basisdev.status.working", id), StatusKind.Info, install.DisplayName);
                    var result = await BasisDev.ApplyAsync(install, id, action, force);
                    if (result.Ok)
                    {
                        _mountEditedIds.Remove(id);
                        _mountEditSummaries.Remove(id);
                        done.Add(id);
                    }
                    else if (!force && result.NeedsForce)
                    {
                        needsForce.Add(id);
                    }
                    else
                    {
                        failed.Add(id + ": " + result.Message);
                    }
                }
                foreach (var id in ids)
                {
                    await Apply(id, false);
                }
                if (needsForce.Count > 0)
                {
                    var names = string.Join(", ", needsForce);
                    var confirmed = delete
                        ? await Dialogs.ConfirmAsync(L.Tr("basisdev.confirm.localWorkTitle"), L.Tr("basisdev.confirm.localWorkAllBody", names))
                        : await Dialogs.ConfirmAsync(L.Tr("basisdev.confirm.committedTitle"), L.Tr("basisdev.confirm.committedAllBody", names));
                    foreach (var id in needsForce.ToList())
                    {
                        if (confirmed)
                        {
                            await Apply(id, true);
                        }
                        else
                        {
                            failed.Add(L.Tr("basisdev.status.cancelled", id));
                        }
                    }
                }
                var summary = L.Tr(delete ? "basisdev.status.deletedClones" : "basisdev.status.restoredClones", done.Count);
                if (failed.Count == 0)
                {
                    SetStatus(summary, StatusKind.Success, install.DisplayName, key: key);
                }
                else
                {
                    SetStatus(L.Tr("basisdev.status.clonesFailed", summary, string.Join(" ", failed)), StatusKind.Error, install.DisplayName, () => RunAllClonesAsync(action), key);
                }
                await ReloadInstalledAsync();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write(delete ? "Deleting every unused clone" : "Restoring every unused clone", ex);
                SetStatus(L.Tr("basisdev.status.clonesFailed", L.Tr(delete ? "basisdev.status.deletedClones" : "basisdev.status.restoredClones", done.Count), ex.Message), StatusKind.Error, install.DisplayName, () => RunAllClonesAsync(action), key);
            }
            finally
            {
                IsBusy = false;
            }
        });
    }

    private async Task FixBasisDevRecordsAsync()
    {
        if (_install is null || !_install.HasUnityProject) return;
        await FixBasisDevRecordsAsync(_install);
    }

    private Task FixBasisDevRecordsAsync(BasisInstall install) =>
        ProjectWorkAsync(install, L.Tr("basisdev.button.fixRecords"), async () =>
        {
            var key = "basisdev|" + install.UnityProjectPath;
            var recorded = _basisDevReport.Packages.Count(p => p.Actions.Contains(BasisDevAction.Record));
            var forgotten = _basisDevReport.Packages.Count(p => p.Actions.Contains(BasisDevAction.Prune));
            IsBusy = true;
            try
            {
                var result = await BasisDev.ReconcileAsync(install);
                if (result.Ok) SetStatus(L.Tr("basisdev.status.reconciled", recorded, forgotten), StatusKind.Success, install.DisplayName, key: key);
                else SetStatus(L.Tr("basisdev.status.reconcileFailed", result.Message), StatusKind.Error, install.DisplayName, () => FixBasisDevRecordsAsync(install), key);
                RefreshInstalled();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("Reconciling .basisdev records", ex);
                SetStatus(L.Tr("basisdev.status.reconcileFailed", ex.Message), StatusKind.Error, install.DisplayName, () => FixBasisDevRecordsAsync(install), key);
            }
            finally { IsBusy = false; }
        });

    private static string SucceededText(BasisDevAction action, string id) => action switch
    {
        BasisDevAction.Record => L.Tr("basisdev.status.recorded", id),
        BasisDevAction.Prune => L.Tr("basisdev.status.forgotten", id),
        BasisDevAction.UseClone => L.Tr("basisdev.status.usingClone", id),
        BasisDevAction.Release => L.Tr("basisdev.status.released", id),
        BasisDevAction.Restore => L.Tr("basisdev.status.restored", id),
        BasisDevAction.Move => L.Tr("basisdev.status.moved", id),
        BasisDevAction.Switch => L.Tr("basisdev.status.switched", id),
        _ => L.Tr("basisdev.status.recloned", id),
    };
}

public sealed partial class PackageRow
{
    private BasisDevItem? _basisDev;

    public BasisDevItem? BasisDev
    {
        get => _basisDev;
        set
        {
            if (!SetField(ref _basisDev, value)) return;
            OnPropertyChanged(nameof(HasBasisDev));
            OnPropertyChanged(nameof(HasBasisDevIssue));
            OnPropertyChanged(nameof(BasisDevIssueLabel));
            OnPropertyChanged(nameof(CanSendToBasis));
        }
    }

    public bool CanSendToBasis => IsIncluded && !IsMounted && _basisDev?.Package is { EmbeddedTracked: true, CloneActive: false };

    public bool HasBasisDev => _basisDev is not null && _basisDev.Package.Source != PackageSourceKind.None;
    public bool HasBasisDevIssue => _basisDev?.HasIssue == true;
    public string? BasisDevIssueLabel => _basisDev?.IssueLabel;
}
