using System.Collections.ObjectModel;
using BasisPM.App.Localization;
using BasisPM.App.Services;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed class ProjectFilesViewModel : ObservableObject
{
    private readonly BpmService _bpm;
    private readonly ProjectService _projects;
    private readonly Func<Task<Catalog?>> _catalog;
    private readonly Func<Action<string>, Task<string?>> _restoreClones;
    private readonly Func<Task> _changed;
    private bool _isBusy;
    private bool _isLoaded;
    private bool _hasManifest;
    private bool _setupRetryAvailable;
    private string _progress = "";
    private string _basisDevRoot = "";
    private BpmSetupKind _setupKind;
    private bool _setupFollowsBasis = true;
    private bool _canContribute;
    private string _setupPackages = "";
    private string _setupBasisUrl = "";
    private string _setupAt = "";
    private string _setupForkUrl = "";
    private string _setupBranch = "";
    private string _setupEdit = "";
    private string _treeName = "Edits";
    private string _treeBranch = "";
    private string _treePackages = "";
    private string _treeUrl = "";
    private string _sourceName = "Extra";
    private string _sourceUrl = "";
    private string _sourceRevision = "";
    private string _sourcePackages = "";
    private PendingPin? _pending;

    public ProjectFilesViewModel(string projectPath, string projectName, GitService git, Func<Task<Catalog?>> catalog, Func<Action<string>, Task<string?>> restoreClones, Func<Task> changed,
        Func<CancellationToken, Task<IReadOnlyList<PackageList>?>>? packageLists = null, ProjectService? projects = null)
    {
        ProjectPath = projectPath;
        ProjectName = projectName;
        _projects = projects ?? ProjectService.Default;
        _bpm = new BpmService(git, _projects) { PackageLists = packageLists, Catalogs = _ => catalog() };
        _catalog = catalog;
        _restoreClones = restoreClones;
        _changed = changed;
        RefreshCommand = new RelayCommand(LoadAsync, () => !_isBusy);
        LockCommand = new RelayCommand(() => RunAsync(L.Tr("bpm.status.locking"), LockStepsAsync), () => CanAct);
        RestoreCommand = new RelayCommand(() => RunAsync(L.Tr("bpm.status.restoring"), RestoreStepsAsync), () => CanAct);
        MountCommand = new RelayCommand(() => RunAsync(L.Tr("bpm.status.mounting"), async log => log(await _bpm.MountAsync(ProjectPath))), () => CanAct);
        SetupCommand = new RelayCommand(() => RunAsync(L.Tr("bpm.status.settingUp"), SetupStepsAsync, isSetup: true), () => !_isBusy && (!_hasManifest || _setupRetryAvailable));
        ApplyPlanCommand = new RelayCommand(() => RunAsync(L.Tr("bpm.status.pinning"), ApplyPendingAsync), () => !_isBusy && _pending is not null);
        CancelPlanCommand = new RelayCommand(CancelPending, () => !_isBusy && _pending is not null);
        OpenBasisDevCommand = new RelayCommand(() => ExternalLink.OpenFolder(_basisDevRoot), () => Directory.Exists(_basisDevRoot));
        AddTreeCommand = new RelayCommand(() => AddTreeAsync(null), () => CanAct && _treeBranch.Trim().Length > 0 && CanAddTreeFolder);
        AddSourceCommand = new RelayCommand(AddSourceAsync, () => CanAddSource);
    }

    public string ProjectPath { get; }
    public string ProjectName { get; }
    public string Heading => L.Tr("bpm.heading", ProjectName);
    public string BasisDevRoot { get => _basisDevRoot; private set => SetField(ref _basisDevRoot, value); }
    public string BasisDevText => L.Tr("bpm.basisdev", _basisDevRoot);
    public ObservableCollection<BpmCheckoutItem> Checkouts { get; } = new();
    public ObservableCollection<BpmPackageItem> Packages { get; } = new();
    public ObservableCollection<BpmPresetItem> Presets { get; } = new();
    public ObservableCollection<BpmMessageItem> Messages { get; } = new();
    public ObservableCollection<BpmTemplateChange> PlanChanges { get; } = new();

    public RelayCommand RefreshCommand { get; }
    public RelayCommand LockCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public RelayCommand MountCommand { get; }
    public RelayCommand SetupCommand { get; }
    public RelayCommand ApplyPlanCommand { get; }
    public RelayCommand CancelPlanCommand { get; }
    public RelayCommand OpenBasisDevCommand { get; }
    public RelayCommand AddTreeCommand { get; }
    public RelayCommand AddSourceCommand { get; }

    public bool IsBusy { get => _isBusy; private set { if (SetField(ref _isBusy, value)) RaiseState(); } }
    public string Progress { get => _progress; private set => SetField(ref _progress, value); }
    public bool HasManifest => _hasManifest;
    public bool ShowSetup => _isLoaded && (!_hasManifest || _setupRetryAvailable);
    public bool ShowProject => _isLoaded && _hasManifest && !_setupRetryAvailable;
    public bool CanAct => !_isBusy && _hasManifest && !_setupRetryAvailable && _pending is null;
    public bool HasCheckouts => Checkouts.Count > 0;
    public bool HasPackages => Packages.Count > 0;
    public bool HasPresets => Presets.Count > 0;
    public bool HasMessages => Messages.Count > 0;
    public bool HasPlan => _pending is not null;
    public string PlanHeading => _pending is null ? "" : L.Tr("bpm.plan.heading", _pending.Checkout, BpmService.Short(_pending.To));

    public bool SetupGame { get => _setupKind == BpmSetupKind.Game; set => PickSetup(BpmSetupKind.Game, value); }
    public bool SetupContent { get => _setupKind == BpmSetupKind.Content; set => PickSetup(BpmSetupKind.Content, value); }
    public bool SetupFork { get => _setupKind == BpmSetupKind.Fork; set => PickSetup(BpmSetupKind.Fork, value); }
    public bool SetupContributor { get => _setupKind == BpmSetupKind.Contributor; set => PickSetup(BpmSetupKind.Contributor, value); }
    public bool SetupFollowsBasis { get => _setupFollowsBasis; set { if (SetField(ref _setupFollowsBasis, value)) OnPropertyChanged(nameof(ShowSetupPackages)); } }
    public bool CanContribute => _canContribute;
    public bool SetupSupportsTemplates { get; private set; } = true;
    public bool SetupAllowsContent { get; private set; } = true;
    public bool ShowSetupTracking => SetupFork && SetupSupportsTemplates;
    public bool ShowSetupPackages => SetupGame || SetupFork && !_setupFollowsBasis;
    public bool ShowSetupTree => SetupFork;
    private bool _setupAdvanced;
    public bool SetupAdvanced
    {
        get => _setupAdvanced;
        set
        {
            if (SetField(ref _setupAdvanced, value)) OnPropertyChanged(nameof(ShowSetupBasisUrl));
        }
    }
    public bool ShowSetupAdvanced => !SetupContributor;
    public bool ShowSetupBasisUrl => SetupAdvanced && !SetupContributor;
    public string SetupForkLabel => L.Tr("bpm.setup.forkUrl");
    public string SetupBranchLabel => L.Tr("bpm.setup.forkBranch");
    public string SetupEditLabel => L.Tr("bpm.setup.edit");
    public string SetupPackages { get => _setupPackages; set => SetField(ref _setupPackages, value); }
    public string SetupBasisUrl { get => _setupBasisUrl; set => SetField(ref _setupBasisUrl, value); }
    public string SetupAt { get => _setupAt; set => SetField(ref _setupAt, value); }
    public string SetupForkUrl { get => _setupForkUrl; set => SetField(ref _setupForkUrl, value); }
    public string SetupBranch { get => _setupBranch; set => SetField(ref _setupBranch, value); }
    public string SetupEdit { get => _setupEdit; set => SetField(ref _setupEdit, value); }
    public string TreeName { get => _treeName; set { if (SetField(ref _treeName, value)) RaiseTree(); } }
    public string TreeBranch { get => _treeBranch; set { if (SetField(ref _treeBranch, value)) RaiseTree(); } }
    public string TreePackages { get => _treePackages; set { if (SetField(ref _treePackages, value)) RaiseTree(); } }
    public string TreeUrl { get => _treeUrl; set => SetField(ref _treeUrl, value); }
    public bool CanAddTreeFolder => CanAct && BpmService.IsCheckoutName(_treeName.Trim()) && SplitIds(_treePackages).Length > 0;
    public string SourceName { get => _sourceName; set { if (SetField(ref _sourceName, value)) RaiseSource(); } }
    public string SourceUrl { get => _sourceUrl; set { if (SetField(ref _sourceUrl, value)) RaiseSource(); } }
    public string SourceRevision { get => _sourceRevision; set { if (SetField(ref _sourceRevision, value)) RaiseSource(); } }
    public string SourcePackages { get => _sourcePackages; set { if (SetField(ref _sourcePackages, value)) RaiseSource(); } }
    public bool CanAddSource => CanAct && BpmService.IsCheckoutName(_sourceName.Trim()) && !string.IsNullOrWhiteSpace(_sourceUrl) && SplitIds(_sourcePackages).Length > 0;

    private void PickSetup(BpmSetupKind kind, bool picked)
    {
        if (!picked || _setupKind == kind)
        {
            return;
        }
        _setupKind = kind;
        foreach (var name in new[] { nameof(SetupGame), nameof(SetupContent), nameof(SetupFork), nameof(SetupContributor), nameof(ShowSetupPackages), nameof(ShowSetupTree), nameof(ShowSetupTracking), nameof(ShowSetupAdvanced), nameof(ShowSetupBasisUrl), nameof(SetupForkLabel), nameof(SetupBranchLabel), nameof(SetupEditLabel) })
        {
            OnPropertyChanged(name);
        }
    }

    private void RaiseTree()
    {
        AddTreeCommand.Raise();
        OnPropertyChanged(nameof(CanAddTreeFolder));
    }

    private void RaiseSource()
    {
        AddSourceCommand.Raise();
        OnPropertyChanged(nameof(CanAddSource));
    }

    private static string[] SplitIds(string text) => text.Split(new[] { ',', ' ', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    public void ReportProblem(string text)
    {
        Messages.Add(new BpmMessageItem(BpmIssueLevel.Error, text, true));
        OnPropertyChanged(nameof(HasMessages));
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        try { await ReloadAsync(); }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Reading {BpmStore.ManifestFileName} of {ProjectName}", ex);
            Messages.Add(new BpmMessageItem(BpmIssueLevel.Error, ex.Message));
        }
        finally { IsBusy = false; }
    }

    private async Task ReloadAsync()
    {
        var engine = _projects.Resolve(ProjectPath);
        var layout = engine.Layout(ProjectPath);
        SetupSupportsTemplates = engine.Templates is not null;
        SetupAllowsContent = true;
        if (string.IsNullOrWhiteSpace(engine.Basis.Url)) SetupBasisUrl = engine.Basis.Url;
        SetupFollowsBasis = SetupSupportsTemplates && SetupFollowsBasis;
        OnPropertyChanged(nameof(SetupSupportsTemplates));
        OnPropertyChanged(nameof(SetupAllowsContent));
        OnPropertyChanged(nameof(ShowSetupTracking));
        OnPropertyChanged(nameof(ShowSetupAdvanced));
        OnPropertyChanged(nameof(ShowSetupBasisUrl));
        _hasManifest = BpmStore.Exists(layout);
        BasisDevRoot = layout.Workspace;
        var couldContribute = _canContribute;
        _canContribute = _bpm.BasisCloneRoot(ProjectPath) is not null;
        if (_canContribute && !couldContribute && !_isLoaded)
        {
            PickSetup(BpmSetupKind.Contributor, true);
        }
        else if (!_canContribute && SetupContributor)
        {
            PickSetup(BpmSetupKind.Game, true);
        }
        Checkouts.Clear();
        Packages.Clear();
        Presets.Clear();
        if (_hasManifest)
        {
            var report = await Task.Run(() => _bpm.StatusAsync(ProjectPath));
            var manifest = BpmStore.ReadManifest(layout);
            var locked = BpmStore.ReadLock(layout);
            var overrides = BpmStore.ReadLocal(layout).Overrides ?? new Dictionary<string, string>();
            var defaultName = BpmService.DefaultCheckout(manifest);
            foreach (var state in report.Checkouts) Checkouts.Add(new BpmCheckoutItem(this, state, state.Held != BpmHeld.Pinned && state.Name != defaultName));
            var mounts = report.Mounts.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            var ids = manifest.Packages.Keys.Concat(locked.Packages.Keys).Concat(overrides.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal);
            foreach (var id in ids)
                Packages.Add(new BpmPackageItem(this, id, manifest.Packages.GetValueOrDefault(id), locked.Packages.GetValueOrDefault(id), mounts.GetValueOrDefault(id), overrides.GetValueOrDefault(id)));
            ReplaceMessages(report.Issues.Select(i => new BpmMessageItem(i.Level, i.Message)), keepRun: true);
            IReadOnlyList<BpmPreset> presets;
            try
            {
                presets = await Task.Run(() => _bpm.ListPresetsAsync(ProjectPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Listing the presets of {ProjectName}", ex);
                presets = Array.Empty<BpmPreset>();
            }
            var unlisted = (manifest.Presets ?? new List<string>()).Where(p => presets.All(found => BpmService.FindPresetEntry(ProjectPath, manifest, found.Reference) != p.Trim()));
            foreach (var preset in presets)
                Presets.Add(new BpmPresetItem(this, preset.Reference, preset.Name, preset.List.Description, preset.List.Packages.Count, BpmService.FindPresetEntry(ProjectPath, manifest, preset.Reference)));
            foreach (var reference in unlisted)
                Presets.Add(new BpmPresetItem(this, reference, reference, "", null, reference.Trim()));
        }
        _isLoaded = true;
        RaiseState();
    }

    private void ReplaceMessages(IEnumerable<BpmMessageItem> items, bool keepRun)
    {
        var run = keepRun ? Messages.Where(m => m.FromRun).ToList() : new List<BpmMessageItem>();
        Messages.Clear();
        foreach (var item in run.Concat(items)) Messages.Add(item);
        OnPropertyChanged(nameof(HasMessages));
    }

    private async Task RunAsync(string label, Func<Action<BpmResult>, Task> steps, bool isSetup = false)
    {
        if (_isBusy) return;
        IsBusy = true;
        Progress = label;
        Messages.Clear();
        var failed = false;
        void Log(BpmResult result)
        {
            foreach (var line in result.Done.Where(d => d.Length > 0)) Messages.Add(new BpmMessageItem(BpmIssueLevel.Info, line, true, true));
            foreach (var issue in result.Issues) Messages.Add(new BpmMessageItem(issue.Level, issue.Message, true));
            failed |= !result.Ok;
            OnPropertyChanged(nameof(HasMessages));
        }
        try
        {
            await steps(r => Avalonia.Threading.Dispatcher.UIThread.Post(() => Log(r)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failed = true;
            if (isSetup)
            {
                var layout = _projects.Layout(ProjectPath);
                _setupRetryAvailable = SetupFork && BpmStore.Exists(layout) &&
                    BpmStore.ReadManifest(layout).Checkouts?.ContainsKey(ProjectFork.CheckoutName) != true;
            }
            DiagnosticLog.Write($"{label} {ProjectName}", ex);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Messages.Add(new BpmMessageItem(BpmIssueLevel.Error, ex.Message, true)));
        }
        finally
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });
            Progress = failed ? L.Tr("bpm.status.failed") : "";
            try { await ReloadAsync(); }
            catch (Exception ex) { DiagnosticLog.Write($"Reading {BpmStore.ManifestFileName} of {ProjectName}", ex); }
            IsBusy = false;
            try { await _changed(); }
            catch (Exception ex) { DiagnosticLog.Write("Refreshing the package list", ex); }
        }
    }

    private Action<string> ProgressLine => line => Avalonia.Threading.Dispatcher.UIThread.Post(() => Progress = line);

    private async Task<bool> LockStepsAsync(Action<BpmResult> log)
    {
        var catalog = await _catalog();
        var result = await Task.Run(() => _bpm.ResolveAsync(ProjectPath, catalog, false, ProgressLine));
        log(result);
        return result.Ok;
    }

    private async Task RestoreStepsAsync(Action<BpmResult> log)
    {
        var checkouts = await Task.Run(() => _bpm.RestoreAsync(ProjectPath, ProgressLine));
        log(checkouts);
        var clones = await _restoreClones(ProgressLine);
        if (clones is not null) log(new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, "clones", clones) }, Array.Empty<string>()));
        log(await _bpm.MountAsync(ProjectPath));
    }

    public Func<Task>? PackagesChanged { get; init; }

    private async Task<bool> RelockAsync(Action<BpmResult> log, bool restore)
    {
        if (!await LockStepsAsync(log)) return false;
        if (restore)
        {
            var restored = await Task.Run(() => _bpm.RestoreAsync(ProjectPath, ProgressLine));
            log(restored);
            if (!restored.Ok) return false;
        }
        var mounted = await _bpm.MountAsync(ProjectPath);
        log(mounted);
        return mounted.Ok;
    }

    private static BpmResult Problem(string subject, string message) => new(false, new[] { new BpmIssue(BpmIssueLevel.Error, subject, message) }, Array.Empty<string>());

    private async Task SetupStepsAsync(Action<BpmResult> log)
    {
        var kind = _setupKind;
        if (kind == BpmSetupKind.Contributor)
        {
            log(_bpm.InitContributor(ProjectPath));
            return;
        }
        var packages = SplitIds(_setupPackages);
        var edits = SplitIds(_setupEdit);
        var at = Blank(_setupAt);
        var url = Blank(_setupForkUrl);
        var branch = Blank(_setupBranch);
        if (kind == BpmSetupKind.Fork && (url is null || branch is null || edits.Length == 0))
        {
            log(Problem("fork", L.Tr("bpm.setup.forkNeeds")));
            return;
        }
        var content = kind == BpmSetupKind.Content || kind == BpmSetupKind.Fork && _setupFollowsBasis;
        var request = ProjectInitialization.Create(ProjectPath, null, ShowSetupBasisUrl ? Blank(_setupBasisUrl) : null, at,
            content ? null : packages, content, fork: SetupFork ? new ProjectFork(url, branch, edits) : null);
        var result = await Task.Run(() => _bpm.InitAsync(request, ProgressLine));
        log(result);
        var layout = _projects.Layout(ProjectPath);
        _setupRetryAvailable = !result.Ok && SetupFork && BpmStore.Exists(layout) &&
            BpmStore.ReadManifest(layout).Checkouts?.ContainsKey(ProjectFork.CheckoutName) != true;
        if (result.Ok) _setupRetryAvailable = false;
    }

    internal Task AddTreeAsync(string? folder) => RunAsync(L.Tr("bpm.status.addingTree", _treeName.Trim()), async log =>
    {
        var name = _treeName.Trim();
        var packages = SplitIds(_treePackages);
        var url = folder is null ? Blank(_treeUrl) : null;
        var branch = folder is null ? Blank(_treeBranch) : null;
        var result = await Task.Run(() => _bpm.AddWorkingTreeAsync(ProjectPath, name, url, branch, packages, folder, ProgressLine));
        log(result);
        if (result.Ok)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                TreeBranch = "";
                TreePackages = "";
                TreeUrl = "";
            });
        }
    });

    private Task AddSourceAsync() => RunAsync(L.Tr("bpm.status.addingSource", _sourceName.Trim()), async log =>
    {
        var name = _sourceName.Trim();
        var result = await Task.Run(() => _bpm.AddPinnedSourceAsync(ProjectPath, name, _sourceUrl.Trim(), Blank(_sourceRevision), SplitIds(_sourcePackages), ProgressLine));
        log(result);
        if (result.Ok)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                SourceName = "Extra";
                SourceUrl = "";
                SourceRevision = "";
                SourcePackages = "";
            });
        }
    });

    internal Task RemoveTreeAsync(BpmCheckoutItem item) => RunAsync(L.Tr("bpm.status.removingTree", item.Name), async log =>
        log(await Task.Run(() => _bpm.RemoveWorkingTreeAsync(ProjectPath, item.Name, ProgressLine))));

    internal Task AddLocalAsync(string folder) => RunAsync(L.Tr("bpm.status.mounting"), async log =>
    {
        var id = _bpm.AddLocalPackage(ProjectPath, folder);
        log(new BpmResult(true, Array.Empty<BpmIssue>(), new[] { L.Tr("bpm.override.set", id, folder) }));
        log(await _bpm.MountAsync(ProjectPath));
    });

    /// <summary>Adds the preset <paramref name="reference"/> (an id or a .json file) to bpm-manifest.json, then locks, restores and mounts.</summary>
    public Task AddPresetAsync(string reference) => RunAsync(L.Tr("bpm.status.addingPreset", reference), async log =>
    {
        var added = await Task.Run(() => _bpm.AddPresetAsync(ProjectPath, reference));
        log(added);
        if (added.Ok && await RelockAsync(log, true) && PackagesChanged is not null)
        {
            await PackagesChanged();
        }
    });

    internal Task RemovePresetAsync(BpmPresetItem item) => RunAsync(L.Tr("bpm.status.removingPreset", item.Name), async log =>
    {
        var removed = _bpm.RemovePresetForEngine(ProjectPath, item.Entry ?? item.Reference);
        log(removed);
        if (removed.Ok) await RelockAsync(log, false);
    });

    internal Task SetEnabledAsync(BpmPackageItem item, bool enabled) => RunAsync(L.Tr("bpm.status.locking"), async log =>
    {
        var catalog = await _catalog();
        var result = await Task.Run(() => _bpm.ApplyEnabledAsync(ProjectPath, item.Id, enabled, catalog, ProgressLine));
        log(result);
        if (result.Ok && enabled && PackagesChanged is not null) await PackagesChanged();
    });

    internal Task EmbedAsync(BpmPackageItem item) => RunAsync(L.Tr("bpm.status.embedding", item.Id), async log =>
    {
        var embedded = _bpm.Embed(ProjectPath, item.Id);
        log(embedded);
        if (embedded.Ok) await RelockAsync(log, true);
    });

    internal Task SetOverrideAsync(BpmPackageItem item, string? folder) => RunAsync(L.Tr("bpm.status.mounting"), async log =>
    {
        _bpm.SetOverride(ProjectPath, item.Id, folder);
        log(new BpmResult(true, Array.Empty<BpmIssue>(), new[] { folder is null ? L.Tr("bpm.override.cleared", item.Id) : L.Tr("bpm.override.set", item.Id, folder) }));
        log(await _bpm.MountAsync(ProjectPath));
    });

    /// <summary>Moves the pin of checkout <paramref name="name"/> to <paramref name="rev"/>, as the Pin button does.</summary>
    public Task PinCheckoutAsync(string name, string rev)
    {
        if (Checkouts.FirstOrDefault(c => c.Name == name && c.IsPinned) is { } item)
        {
            return PinAsync(item, rev);
        }
        ReportProblem(L.Tr("bpm.pin.notPinned", name));
        return Task.CompletedTask;
    }

    internal Task PinAsync(BpmCheckoutItem item, string rev) => RunAsync(L.Tr("bpm.status.pinning"), async log =>
    {
        rev = rev.Trim();
        if (!GitUrlPolicy.IsSafeRef(rev)) { log(new BpmResult(false, new[] { new BpmIssue(BpmIssueLevel.Error, rev, L.Tr("bpm.pin.badRef", rev)) }, Array.Empty<string>())); return; }
        var layout = _projects.Layout(ProjectPath);
        var beforeCheckout = BpmStore.ReadManifest(layout).Checkouts?.GetValueOrDefault(item.Name);
        var moved = await Task.Run(() => _bpm.MovePinAsync(ProjectPath, item.Name, rev, ProgressLine));
        log(moved);
        if (!moved.Ok) return;
        var after = BpmStore.ReadManifest(layout).Checkouts![item.Name].Commit!;
        var plan = await Task.Run(() => _bpm.PlanTemplateAsync(ProjectPath, item.Name, after));
        if (!plan.IsEmpty)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                _pending = new PendingPin(item.Name, beforeCheckout?.Commit, beforeCheckout?.Branch, after, plan);
                PlanChanges.Clear();
                foreach (var change in plan.Changes) PlanChanges.Add(change);
                RaiseState();
            });
            return;
        }
        if (await RelockAsync(log, true) && PackagesChanged is not null)
        {
            await PackagesChanged();
        }
    });

    private async Task ApplyPendingAsync(Action<BpmResult> log)
    {
        if (_pending is not { } pending) return;
        ClearPending();
        if (!await LockStepsAsync(log)) return;
        var restored = await Task.Run(() => _bpm.RestoreAsync(ProjectPath, ProgressLine));
        log(restored);
        if (!restored.Ok) return;
        log(_bpm.ApplyTemplate(ProjectPath, pending.Plan));
        var mounted = await _bpm.MountAsync(ProjectPath);
        log(mounted);
        if (mounted.Ok && PackagesChanged is not null)
        {
            await PackagesChanged();
        }
    }

    private void CancelPending()
    {
        if (_pending is not { } pending) return;
        try
        {
            BpmStore.Update(_projects.Layout(ProjectPath), (manifest, _) =>
            {
                manifest.Checkouts![pending.Checkout].Commit = pending.Before;
                manifest.Checkouts[pending.Checkout].Branch = pending.BeforeBranch;
            });
            Messages.Add(new BpmMessageItem(BpmIssueLevel.Info, L.Tr("bpm.plan.cancelled", pending.Checkout, BpmService.Short(pending.Before)), true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Messages.Add(new BpmMessageItem(BpmIssueLevel.Error, ex.Message, true)); }
        ClearPending();
        _ = LoadAsync();
    }

    private void ClearPending()
    {
        _pending = null;
        PlanChanges.Clear();
        RaiseState();
    }

    private void RaiseState()
    {
        foreach (var name in new[] { nameof(HasManifest), nameof(ShowSetup), nameof(ShowProject), nameof(CanAct), nameof(HasCheckouts), nameof(HasPackages), nameof(HasPresets), nameof(HasMessages), nameof(HasPlan), nameof(PlanHeading), nameof(BasisDevText), nameof(CanContribute), nameof(CanAddTreeFolder), nameof(CanAddSource) })
            OnPropertyChanged(name);
        foreach (var command in new[] { RefreshCommand, LockCommand, RestoreCommand, MountCommand, SetupCommand, ApplyPlanCommand, CancelPlanCommand, OpenBasisDevCommand, AddTreeCommand, AddSourceCommand }) command.Raise();
        foreach (var checkout in Checkouts) checkout.Raise();
        foreach (var package in Packages) package.Raise();
        foreach (var preset in Presets) preset.Raise();
    }

    private sealed record PendingPin(string Checkout, string? Before, string? BeforeBranch, string To, BpmTemplatePlan Plan);
}

public enum BpmSetupKind { Game, Content, Fork, Contributor }

public sealed class BpmCheckoutItem : ObservableObject
{
    private readonly ProjectFilesViewModel _owner;
    private string _pinTarget = "";

    public BpmCheckoutItem(ProjectFilesViewModel owner, BpmCheckoutState state, bool canRemove)
    {
        _owner = owner;
        State = state;
        CanRemove = canRemove;
        RemoveCommand = new RelayCommand(() => _owner.RemoveTreeAsync(this), () => _owner.CanAct && CanRemove);
        PinCommand = new RelayCommand(() => _owner.PinAsync(this, _pinTarget), () => _owner.CanAct && IsPinned && _pinTarget.Trim().Length > 0);
        OpenFolderCommand = new RelayCommand(() => ExternalLink.OpenFolder(State.Folder), () => State.Exists);
    }

    public BpmCheckoutState State { get; }
    public string Name => State.Name;
    public bool IsPinned => State.Held == BpmHeld.Pinned;
    public string HeldText => L.Tr(State.Held switch { BpmHeld.Pinned => "bpm.held.pinned", BpmHeld.WorkingTree => "bpm.held.workingTree", _ => "bpm.held.inline" });
    public string WhereText => !State.Exists ? L.Tr("bpm.checkout.missing")
        : State.Branch is { } branch ? L.Tr("bpm.checkout.onBranch", branch, BpmService.Short(State.Head)) : BpmService.Short(State.Head);
    public string LockedText => State.Locked is null ? "" : L.Tr("bpm.checkout.locked", BpmService.Short(State.Locked));
    public bool HasChanges => State.Changes > 0;
    public string ChangesText => L.Tr("bpm.checkout.changes", State.Changes);
    public string Folder => State.Folder;
    public string PinTarget { get => _pinTarget; set { if (SetField(ref _pinTarget, value)) PinCommand.Raise(); } }
    public RelayCommand PinCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public bool CanRemove { get; }

    public void Raise()
    {
        RemoveCommand.Raise();
        PinCommand.Raise();
        OpenFolderCommand.Raise();
    }
}

public sealed class BpmPackageItem : ObservableObject
{
    private readonly ProjectFilesViewModel _owner;
    private readonly BpmManifestPackage? _listed;
    private readonly BpmLockPackage? _locked;
    private readonly BpmMountLine? _mount;

    public BpmPackageItem(ProjectFilesViewModel owner, string id, BpmManifestPackage? listed, BpmLockPackage? locked, BpmMountLine? mount, string? overridePath)
    {
        _owner = owner;
        Id = id;
        _listed = listed;
        _locked = locked;
        _mount = mount;
        OverridePath = overridePath;
        ToggleCommand = new RelayCommand(() => _owner.SetEnabledAsync(this, !IsEnabled), () => _owner.CanAct && CanToggle);
        EmbedCommand = new RelayCommand(() => _owner.EmbedAsync(this), () => _owner.CanAct && CanEmbed);
        ClearOverrideCommand = new RelayCommand(() => _owner.SetOverrideAsync(this, null), () => _owner.CanAct && HasOverride);
    }

    public string Id { get; }
    public string? OverridePath { get; }
    public bool HasOverride => OverridePath is not null;
    public bool IsListed => _listed is not null;
    public bool CanToggle => _listed is not null || _locked?.Preset is not null;
    public bool IsEnabled => _listed?.IsEnabled ?? true;
    public string ToggleText => L.Tr(IsEnabled ? "bpm.package.turnOff" : "bpm.package.turnOn");
    public bool IsLocalOnly => _listed is null && _locked is null && HasOverride;
    public string Requested => _listed is { Version.Length: > 0 } ? _listed.Version
        : _listed is not null ? L.Tr("bpm.package.presetOff")
        : _locked?.Preset is { } preset ? L.Tr("bpm.package.fromPreset", preset, _locked.Requested ?? _locked.Version)
        : IsLocalOnly ? L.Tr("bpm.package.localOnly") : L.Tr("bpm.package.dependency", _locked?.Depth ?? 1);
    public string LockedText => IsLocalOnly ? "" : _locked is null ? L.Tr(IsEnabled ? "bpm.package.notLocked" : "bpm.package.off") : _locked.PackageVersion is { } v ? L.Tr("bpm.package.lockedVersion", v) : "";
    public string MountText => HasOverride ? L.Tr("bpm.package.override", OverridePath!) : _mount is null ? "" : _mount.Line ?? L.Tr("bpm.package.embedded");
    public bool HasCopiedFrom => !string.IsNullOrWhiteSpace(_listed?.CopiedFrom);
    public string CopiedFromText => L.Tr("bpm.package.copiedFrom", _listed?.CopiedFrom ?? "");
    public bool CanEmbed => _locked is not null && BpmVersion.Parse(_locked.Version) is { Kind: BpmVersionKind.Checkout } or { Kind: BpmVersionKind.Git } && _mount?.Line is not null && !HasOverride;
    public bool CanOverride => _locked is not null;
    public RelayCommand ToggleCommand { get; }
    public RelayCommand EmbedCommand { get; }
    public RelayCommand ClearOverrideCommand { get; }

    internal Task SetOverrideAsync(string folder) => _owner.SetOverrideAsync(this, folder);

    public void Raise()
    {
        ToggleCommand.Raise();
        EmbedCommand.Raise();
        ClearOverrideCommand.Raise();
        OnPropertyChanged(nameof(CanSetOverrideNow));
    }

    public bool CanSetOverrideNow => _owner.CanAct && CanOverride;
}

public sealed class BpmPresetItem : ObservableObject
{
    private readonly ProjectFilesViewModel _owner;

    public BpmPresetItem(ProjectFilesViewModel owner, string reference, string name, string? description, int? packages, string? entry)
    {
        _owner = owner;
        Reference = reference;
        Name = name;
        Description = description ?? "";
        PackagesText = packages is { } count ? L.Tr("bpm.preset.packages", count) : "";
        Entry = entry;
        AddCommand = new RelayCommand(() => _owner.AddPresetAsync(Reference), () => _owner.CanAct && !InUse);
        RemoveCommand = new RelayCommand(() => _owner.RemovePresetAsync(this), () => _owner.CanAct && InUse);
    }

    public string Reference { get; }
    public string Name { get; }
    public string Description { get; }
    public bool HasDescription => Description.Length > 0;
    public string PackagesText { get; }
    public string? Entry { get; }
    public bool InUse => Entry is not null;
    public RelayCommand AddCommand { get; }
    public RelayCommand RemoveCommand { get; }

    public void Raise()
    {
        AddCommand.Raise();
        RemoveCommand.Raise();
    }
}

public sealed record BpmMessageItem(BpmIssueLevel Level, string Text, bool FromRun = false, bool Done = false)
{
    public bool IsError => Level == BpmIssueLevel.Error;
    public bool IsWarning => Level == BpmIssueLevel.Warning;
    public bool IsInfo => Level == BpmIssueLevel.Info && !Done;
    public bool IsDone => Done;
}
