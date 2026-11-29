using BasisPM.App.Localization;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.ViewModels;

public sealed record NewProjectChoice(BpmSetupKind Kind, IReadOnlyList<BasisPart> LeaveOut, string? Url, string? At, IReadOnlyList<string> Packages, string? Branch, IReadOnlyList<string> Edits, bool FollowsBasis)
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
    private string _packages = "com.basis.sdk";
    private string _branch = "";
    private string _edits = "";
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>>? _listBranches;
    private CancellationTokenSource? _branchLoad;
    private string _branchSource = "";
    private IReadOnlyList<string> _atOptions = new[] { BasisInstallService.DefaultBranch };
    private readonly Func<string, CancellationToken, Task<string?>>? _mainBranchOf;
    private string? _mainBranch = BasisInstallService.DefaultBranch;

    public CloneBasisViewModel(string folder, IEnumerable<string>? leaveOut, Func<string, CancellationToken, Task<IReadOnlyList<string>>>? listBranches = null, Func<string, CancellationToken, Task<string?>>? mainBranchOf = null)
    {
        Folder = folder;
        _listBranches = listBranches;
        _mainBranchOf = mainBranchOf;
        var skipped = BasisPartsService.FromIds(leaveOut);
        Parts = BasisPartsService.All.Select(p => new PartOption(p, !skipped.Contains(p))).ToList();
        Kinds = new[] { BpmSetupKind.Content, BpmSetupKind.Game, BpmSetupKind.Fork, BpmSetupKind.Contributor }.Select(k => new NewProjectKindOption(this, k)).ToList();
        BackCommand = new RelayCommand(() => Step--, () => _step > ChooseStep);
        NextCommand = new RelayCommand(() => Step++, () => _step < ReviewStep && CanLeaveStep);
        RefreshBranches();
    }

    public string Folder { get; }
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
            if (ShowPackages && Split(_packages).Count == 0)
            {
                return L.Tr("dialog.newProject.problem.packages");
            }
            if (IsFork && (url is null || Blank(_branch) is null || Split(_edits).Count == 0))
            {
                return L.Tr("bpm.setup.forkNeeds");
            }
            return null;
        }
    }

    public bool HasProblem => _step == DetailsStep && Problem is not null;
    public bool CanLeaveStep => _step == ChooseStep ? _kind is not null : Problem is null;
    public bool CanCreate => _step == ReviewStep && _kind is not null && Problem is null;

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
                lines.Add(L.Tr("dialog.newProject.plan.gamePackages", string.Join(", ", choice.Packages)));
                lines.Add(L.Tr("dialog.newProject.plan.gameTemplate"));
                lines.Add(L.Tr("dialog.newProject.plan.config"));
            }
            if (choice.Edits.Count > 0)
            {
                var edits = string.Join(", ", choice.Edits);
                lines.Add(L.Tr("dialog.newProject.plan.fork", edits, choice.Branch ?? "", choice.Url ?? "", choice.TreeName));
                lines.Add(L.Tr("dialog.newProject.plan.push"));
            }
            lines.Add(L.Tr("dialog.newProject.plan.commit"));
            lines.Add(L.Tr("dialog.newProject.plan.restore"));
            return lines;
        }
    }

    public NewProjectChoice Choice => new(
        _kind ?? BpmSetupKind.Content,
        LeaveOut,
        Blank(_url),
        Blank(_at),
        ShowPackages ? Split(_packages) : Array.Empty<string>(),
        ShowTree ? Blank(_branch) : null,
        ShowTree ? Split(_edits) : Array.Empty<string>(),
        _followsBasis);

    public static IReadOnlyList<string> Split(string text) =>
        text.Split(new[] { ',', ' ', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private void RaiseAll()
    {
        foreach (var name in new[]
        {
            nameof(OnChoose), nameof(OnDetails), nameof(OnReview), nameof(StepText), nameof(StepHeading), nameof(KindName), nameof(IsContent), nameof(IsGame), nameof(IsContributor), nameof(IsFork),
            nameof(UsesBpm), nameof(ShowPackages), nameof(ShowTree), nameof(ShowUrl), nameof(UrlLabel), nameof(BranchLabel), nameof(EditLabel), nameof(AtLabel), nameof(DetailsIntro), nameof(SelectedAtChoice),
            nameof(Problem), nameof(HasProblem), nameof(CanLeaveStep), nameof(CanCreate), nameof(Plan),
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

public sealed record BranchOptionItem(string Name, bool IsMain)
{
    public string Label => IsMain ? L.Tr("dialog.newProject.mainBranch", Name) : Name;
}
