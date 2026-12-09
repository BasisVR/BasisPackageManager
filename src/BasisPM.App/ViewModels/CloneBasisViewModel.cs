using BasisPM.App.Localization;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed record NewProjectChoice(string Folder, BpmSetupKind Kind, IReadOnlyList<BasisPart> LeaveOut, string? Url, string? At, IReadOnlyList<string> Packages, string? Branch, IReadOnlyList<string> Edits, bool FollowsBasis, string? DisplayName = null, IReadOnlyList<string>? PackageLists = null)
{
    public bool UsesBpm => Kind != BpmSetupKind.Contributor;
    public bool Content => Kind == BpmSetupKind.Content || Kind == BpmSetupKind.Fork && FollowsBasis;
    public string TreeName => "Fork";
}

public sealed class CloneBasisViewModel : ObservableObject
{
    public const int ChooseStep = 0;
    public const int DetailsStep = 1;
    public const int ReviewStep = 2;

    private BpmSetupKind? _kind;
    private int _step;
    private bool _followsBasis = true;
    private string _url = "";
    private string _at = BasisInstallService.DefaultBranch;
    private string _packages = "";
    private string _branch = "";
    private string _edits = "";
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>>? _listBranches;
    private CancellationTokenSource? _branchLoad;
    private string _branchSource = "";
    private IReadOnlyList<string> _atOptions = new[] { BasisInstallService.DefaultBranch };
    private readonly Func<string, CancellationToken, Task<string?>>? _mainBranchOf;
    private string? _mainBranch = BasisInstallService.DefaultBranch;
    private string _projectName;
    private string _location;
    private string _displayName = "";
    private IReadOnlyList<PackageListOption> _packageListOptions = Array.Empty<PackageListOption>();

    public CloneBasisViewModel(string location, IEnumerable<string>? leaveOut, Func<string, CancellationToken, Task<IReadOnlyList<string>>>? listBranches = null, Func<string, CancellationToken, Task<string?>>? mainBranchOf = null,
        Func<CancellationToken, Task<IReadOnlyList<PackageList>?>>? packageLists = null)
    {
        _location = location;
        _projectName = FreeName(location, L.Tr("dialog.newProject.defaultName"));
        _listBranches = listBranches;
        _mainBranchOf = mainBranchOf;
        var skipped = BasisPartsService.FromIds(leaveOut);
        Parts = BasisPartsService.All.Select(p => new PartOption(p, !skipped.Contains(p))).ToList();
        Kinds = new[] { BpmSetupKind.Content, BpmSetupKind.Game, BpmSetupKind.Fork, BpmSetupKind.Contributor }.Select(k => new NewProjectKindOption(this, k)).ToList();
        BackCommand = new RelayCommand(() => Step--, () => _step > ChooseStep);
        NextCommand = new RelayCommand(() => Step++, () => _step < ReviewStep && CanLeaveStep);
        RefreshBranches();
        if (packageLists is not null)
        {
            _ = LoadPackageListsAsync(packageLists);
        }
    }

    public string ProjectName { get => _projectName; set { if (SetField(ref _projectName, value ?? "")) RaiseAll(); } }
    public string DisplayName { get => _displayName; set => SetField(ref _displayName, value ?? ""); }
    public string Location { get => _location; set { if (SetField(ref _location, value ?? "")) RaiseAll(); } }
    public string Folder => Blank(_location) is { } location && Blank(_projectName) is { } name && NameProblem is null ? Path.Combine(location, name) : "";

    public string? NameProblem
    {
        get
        {
            if (Blank(_location) is not { } location || !Path.IsPathFullyQualified(location) || location.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return L.Tr("dialog.newProject.problem.location");
            }
            if (Blank(_projectName) is not { } name)
            {
                return L.Tr("dialog.newProject.problem.nameEmpty");
            }
            if (!IsFolderName(name))
            {
                return L.Tr("dialog.newProject.problem.nameInvalid");
            }
            var folder = Path.Combine(location, name);
            if (Directory.Exists(folder) || File.Exists(folder))
            {
                return L.Tr("dialog.newProject.problem.nameTaken", name, location);
            }
            return null;
        }
    }

    public bool HasNameProblem => _step == ChooseStep && NameProblem is not null;

    public static bool IsFolderName(string name)
    {
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
        {
            return false;
        }
        if (name.EndsWith('.') || name.EndsWith(' ') || name.StartsWith(' '))
        {
            return false;
        }
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL") && !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
    }

    private static string FreeName(string location, string name)
    {
        try
        {
            for (var i = 1; i < 1000; i++)
            {
                var candidate = i == 1 ? name : $"{name} {i}";
                var folder = Path.Combine(location, candidate);
                if (!Directory.Exists(folder) && !File.Exists(folder))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Choosing a free project name in {location}", ex);
        }
        return name;
    }
    public IReadOnlyList<PartOption> Parts { get; }
    public IReadOnlyList<BasisPart> LeaveOut => Parts.Where(p => !p.IsIncluded).Select(p => p.Part).ToList();
    public IReadOnlyList<NewProjectKindOption> Kinds { get; }
    public IReadOnlyList<NewProjectKindOption> BasicKinds => Kinds.Where(k => !k.IsAdvanced).ToList();
    public IReadOnlyList<NewProjectKindOption> AdvancedKinds => Kinds.Where(k => k.IsAdvanced).ToList();

    public void HideAdvanced()
    {
        if (Kinds.Any(k => k.IsAdvanced && k.Kind == _kind))
        {
            Kind = null;
        }
    }
    public RelayCommand BackCommand { get; }
    public RelayCommand NextCommand { get; }

    public BpmSetupKind? Kind
    {
        get => _kind;
        set
        {
            if (!SetField(ref _kind, value))
            {
                return;
            }
            _url = "";
            OnPropertyChanged(nameof(Url));
            RefreshBranches();
            foreach (var option in Kinds)
            {
                option.Raise();
            }
            RaiseAll();
        }
    }

    public int Step
    {
        get => _step;
        set
        {
            if (SetField(ref _step, Math.Clamp(value, ChooseStep, ReviewStep)))
            {
                RaiseAll();
            }
        }
    }

    public bool OnChoose => _step == ChooseStep;
    public bool OnDetails => _step == DetailsStep;
    public bool OnReview => _step == ReviewStep;
    public string StepText => L.Tr("dialog.newProject.step", _step + 1, ReviewStep + 1);
    public string StepHeading => L.Tr(_step switch { ChooseStep => "dialog.newProject.chooseHeading", DetailsStep => "dialog.newProject.detailsHeading", _ => "dialog.newProject.reviewHeading" });
    public string KindName => _kind is { } k ? NewProjectKindOption.TitleOf(k) : "";

    public bool IsContent => _kind == BpmSetupKind.Content;
    public bool IsGame => _kind == BpmSetupKind.Game;
    public bool IsContributor => _kind == BpmSetupKind.Contributor;
    public bool IsFork => _kind == BpmSetupKind.Fork;
    public bool UsesBpm => _kind is { } k && k != BpmSetupKind.Contributor;
    public bool ShowPackages => _kind == BpmSetupKind.Game || IsFork && !_followsBasis;
    public bool ShowTree => IsFork;
    public bool ShowUrl => IsContributor || ShowTree;
    public string UrlLabel => L.Tr(IsContributor ? "dialog.newProject.contributorUrl" : "bpm.setup.forkUrl");
    public string BranchLabel => L.Tr("bpm.setup.forkBranch");
    public string EditLabel => L.Tr("bpm.setup.edit");
    public string AtLabel => L.Tr(IsContributor ? "dialog.newProject.contributorAt" : "dialog.newProject.at");
    public string DetailsIntro => _kind switch
    {
        BpmSetupKind.Content => L.Tr("dialog.newProject.details.content"),
        BpmSetupKind.Game => L.Tr("dialog.newProject.details.game"),
        BpmSetupKind.Contributor => L.Tr("dialog.newProject.details.contributor"),
        BpmSetupKind.Fork => L.Tr("dialog.newProject.details.fork"),
        _ => "",
    };

    public bool FollowsBasis { get => _followsBasis; set { if (SetField(ref _followsBasis, value)) RaiseAll(); } }
    public string Url
    {
        get => _url;
        set
        {
            if (SetField(ref _url, value))
            {
                RaiseAll();
                RefreshBranches();
            }
        }
    }

    public string At
    {
        get => _at;
        set
        {
            if (value is not null && SetField(ref _at, value))
            {
                RaiseAll();
            }
        }
    }

    public IReadOnlyList<string> AtOptions { get => _atOptions; private set => SetField(ref _atOptions, value); }
    public string? MainBranch => _mainBranch;
    public IReadOnlyList<BranchOptionItem> AtChoices => _atOptions.Select(b => new BranchOptionItem(b, b == _mainBranch)).ToList();

    public BranchOptionItem? SelectedAtChoice
    {
        get => AtChoices.FirstOrDefault(c => c.Name == _at);
        set
        {
            if (value is not null)
            {
                At = value.Name;
            }
        }
    }

    public void ApplyMainBranch(string? main)
    {
        _mainBranch = main;
        OnPropertyChanged(nameof(MainBranch));
        OnPropertyChanged(nameof(AtChoices));
        OnPropertyChanged(nameof(SelectedAtChoice));
    }

    public void ApplyBranches(IReadOnlyList<string> branches)
    {
        var list = branches.Where(GitUrlPolicy.IsSafeRef).Distinct(StringComparer.Ordinal)
            .OrderBy(b => b == BasisInstallService.DefaultBranch ? 0 : 1).ThenBy(b => b, StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
        {
            list.Add(BasisInstallService.DefaultBranch);
        }
        var current = Blank(_at) ?? BasisInstallService.DefaultBranch;
        var pick = list.Contains(current) ? current : list.Contains(BasisInstallService.DefaultBranch) ? BasisInstallService.DefaultBranch : list[0];
        AtOptions = list;
        OnPropertyChanged(nameof(AtChoices));
        _at = "";
        At = pick;
    }

    private void RefreshBranches()
    {
        if (_listBranches is null)
        {
            return;
        }
        var source = IsContributor && Blank(_url) is { } url && GitUrlPolicy.IsSafeUrl(url) ? url : BasisInstallService.BasisRepoUrl;
        if (source == _branchSource)
        {
            return;
        }
        _branchSource = source;
        _branchLoad?.Cancel();
        _branchLoad = new CancellationTokenSource();
        _ = LoadBranchesAsync(source, _branchLoad.Token);
    }

    private async Task LoadBranchesAsync(string source, CancellationToken ct)
    {
        try
        {
            if (source != BasisInstallService.BasisRepoUrl)
            {
                await Task.Delay(600, ct);
            }
            var mainTask = _mainBranchOf is null ? Task.FromResult<string?>(source == BasisInstallService.BasisRepoUrl ? BasisInstallService.DefaultBranch : null) : _mainBranchOf(source, ct);
            var branches = await _listBranches!(source, ct);
            string? main;
            try
            {
                main = await mainTask;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                main = null;
            }
            if (!ct.IsCancellationRequested)
            {
                ApplyMainBranch(main);
                ApplyBranches(branches);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Listing Basis branches for a new project", ex);
        }
    }
    /// <summary>The registry's package lists, offered on the details step so the new project can take some as presets. Preset lists come first.</summary>
    public IReadOnlyList<PackageListOption> PackageListOptions { get => _packageListOptions; private set => SetField(ref _packageListOptions, value); }
    public bool ShowPackageLists => UsesBpm && _packageListOptions.Count > 0;
    public IReadOnlyList<PackageListOption> ChosenPackageLists => UsesBpm ? _packageListOptions.Where(o => o.IsChosen).ToList() : Array.Empty<PackageListOption>();

    public void ApplyPackageLists(IReadOnlyList<PackageList> lists)
    {
        PackageListOptions = lists
            .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Id) && l.Packages.Count > 0)
            .OrderBy(l => l.Preset ? 0 : 1).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .Select(l => new PackageListOption(this, l))
            .ToList();
        RaiseAll();
    }

    internal void PackageListChosen() => RaiseAll();

    private async Task LoadPackageListsAsync(Func<CancellationToken, Task<IReadOnlyList<PackageList>?>> load)
    {
        try
        {
            if (await load(CancellationToken.None) is { } lists)
            {
                ApplyPackageLists(lists);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Loading package lists for a new project", ex);
        }
    }

    public string PackagesText { get => _packages; set { if (SetField(ref _packages, value)) RaiseAll(); } }
    public string Branch { get => _branch; set { if (SetField(ref _branch, value)) RaiseAll(); } }
    public string Edits { get => _edits; set { if (SetField(ref _edits, value)) RaiseAll(); } }

    public string? Problem
    {
        get
        {
            if (_kind is null)
            {
                return null;
            }
            var url = Blank(_url);
            if (url is not null && !GitUrlPolicy.IsSafeUrl(url))
            {
                return L.Tr("dialog.newProject.problem.url");
            }
            if (Blank(_at) is { } at && !GitUrlPolicy.IsSafeRef(at) || Blank(_branch) is { } branch && !GitUrlPolicy.IsSafeRef(branch))
            {
                return L.Tr("dialog.newProject.problem.ref");
            }
            if (IsFork && (url is null || Blank(_branch) is null || Split(_edits).Count == 0))
            {
                return L.Tr("bpm.setup.forkNeeds");
            }
            return null;
        }
    }

    public bool HasProblem => _step == DetailsStep && Problem is not null;
    public bool CanLeaveStep => _step == ChooseStep ? _kind is not null && NameProblem is null : Problem is null;
    public bool CanCreate => _step == ReviewStep && _kind is not null && Problem is null && NameProblem is null;

    public IReadOnlyList<string> Plan
    {
        get
        {
            if (_kind is not { } kind)
            {
                return Array.Empty<string>();
            }
            var at = Blank(_at) ?? BasisInstallService.DefaultBranch;
            var lines = new List<string>();
            if (kind == BpmSetupKind.Contributor)
            {
                lines.Add(L.Tr("dialog.newProject.plan.clone", Blank(_url) ?? BasisInstallService.BasisRepoUrl, at, Folder));
                var left = LeaveOut;
                if (left.Count > 0)
                {
                    lines.Add(L.Tr("dialog.newProject.plan.leaveOut", PartsText.Names(left)));
                }
                lines.Add(L.Tr("dialog.newProject.plan.contributorGit"));
                lines.Add(L.Tr("dialog.newProject.plan.contributorPackages"));
                return lines;
            }
            lines.Add(L.Tr("dialog.newProject.plan.pin", at));
            var choice = Choice;
            if (choice.Content)
            {
                lines.Add(L.Tr("dialog.newProject.plan.contentPackages", Folder));
                lines.Add(L.Tr("dialog.newProject.plan.contentTemplate"));
            }
            else
            {
                lines.Add(choice.Packages.Count == 0 ? L.Tr("dialog.newProject.plan.allPackages") : L.Tr("dialog.newProject.plan.gamePackages", string.Join(", ", choice.Packages)));
                lines.Add(L.Tr("dialog.newProject.plan.gameTemplate"));
                lines.Add(L.Tr("dialog.newProject.plan.config"));
            }
            if (choice.Edits.Count > 0)
            {
                var edits = string.Join(", ", choice.Edits);
                lines.Add(L.Tr("dialog.newProject.plan.fork", edits, choice.Branch ?? "", choice.Url ?? "", choice.TreeName));
                lines.Add(L.Tr("dialog.newProject.plan.push"));
            }
            foreach (var option in ChosenPackageLists)
            {
                lines.Add(L.Tr("dialog.newProject.plan.packageList", option.Name, option.List.Packages.Count));
            }
            lines.Add(L.Tr("dialog.newProject.plan.commit"));
            lines.Add(L.Tr("dialog.newProject.plan.restore"));
            return lines;
        }
    }

    public NewProjectChoice Choice => new(
        Folder,
        _kind ?? BpmSetupKind.Content,
        LeaveOut,
        Blank(_url),
        Blank(_at),
        ShowPackages ? Split(_packages) : Array.Empty<string>(),
        ShowTree ? Blank(_branch) : null,
        ShowTree ? Split(_edits) : Array.Empty<string>(),
        _followsBasis,
        Blank(_displayName) is { } shown && shown != Blank(_projectName) ? shown : null,
        ChosenPackageLists.Select(o => o.List.Id).ToList());

    public static IReadOnlyList<string> Split(string text) =>
        text.Split(new[] { ',', ' ', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private void RaiseAll()
    {
        foreach (var name in new[]
        {
            nameof(OnChoose), nameof(OnDetails), nameof(OnReview), nameof(StepText), nameof(StepHeading), nameof(KindName), nameof(IsContent), nameof(IsGame), nameof(IsContributor), nameof(IsFork),
            nameof(UsesBpm), nameof(ShowPackages), nameof(ShowTree), nameof(ShowUrl), nameof(UrlLabel), nameof(BranchLabel), nameof(EditLabel), nameof(AtLabel), nameof(DetailsIntro), nameof(SelectedAtChoice),
            nameof(Problem), nameof(HasProblem), nameof(CanLeaveStep), nameof(CanCreate), nameof(Plan), nameof(Folder), nameof(NameProblem), nameof(HasNameProblem),
            nameof(ShowPackageLists), nameof(ChosenPackageLists),
        })
        {
            OnPropertyChanged(name);
        }
        BackCommand.Raise();
        NextCommand.Raise();
    }
}

public sealed class NewProjectKindOption : ObservableObject
{
    private readonly CloneBasisViewModel _owner;

    public NewProjectKindOption(CloneBasisViewModel owner, BpmSetupKind kind)
    {
        _owner = owner;
        Kind = kind;
    }

    public BpmSetupKind Kind { get; }
    public string Title => TitleOf(Kind);
    public string Text => L.Tr(Key switch { "content" => "bpm.setup.contentText", "game" => "bpm.setup.gameText", var k => $"bpm.setup.{k}Text" });
    public string ForWho => L.Tr($"dialog.newProject.for.{Key}");
    public bool IsSelected { get => _owner.Kind == Kind; set { if (value) _owner.Kind = Kind; } }
    public bool IsContent => Kind == BpmSetupKind.Content;
    public bool IsGame => Kind == BpmSetupKind.Game;
    public bool IsContributor => Kind == BpmSetupKind.Contributor;
    public bool IsFork => Kind == BpmSetupKind.Fork;
    public bool IsAdvanced => Kind is BpmSetupKind.Fork or BpmSetupKind.Contributor;

    private string Key => KeyOf(Kind);

    public static string TitleOf(BpmSetupKind kind) => L.Tr("bpm.setup." + KeyOf(kind));

    private static string KeyOf(BpmSetupKind kind) => kind switch
    {
        BpmSetupKind.Content => "content",
        BpmSetupKind.Game => "game",
        BpmSetupKind.Fork => "fork",
        _ => "contributor",
    };

    public void Raise() => OnPropertyChanged(nameof(IsSelected));
}

public sealed class PackageListOption : ObservableObject
{
    private readonly CloneBasisViewModel _owner;
    private bool _isChosen;

    public PackageListOption(CloneBasisViewModel owner, PackageList list)
    {
        _owner = owner;
        List = list;
    }

    public PackageList List { get; }
    public string Name => string.IsNullOrWhiteSpace(List.Name) ? List.Id : List.Name;
    public string Description => List.Description ?? "";
    public bool HasDescription => !string.IsNullOrWhiteSpace(List.Description);
    public string CountText => L.Tr("dialog.newProject.packageList.count", List.Packages.Count);
    public bool IsPreset => List.Preset;

    public bool IsChosen
    {
        get => _isChosen;
        set
        {
            if (SetField(ref _isChosen, value))
            {
                _owner.PackageListChosen();
            }
        }
    }
}

public sealed record BranchOptionItem(string Name, bool IsMain)
{
    public string Label => IsMain ? L.Tr("dialog.newProject.mainBranch", Name) : Name;
}
