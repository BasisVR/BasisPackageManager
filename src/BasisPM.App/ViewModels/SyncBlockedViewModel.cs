using BasisPM.App.Localization;

namespace BasisPM.App.ViewModels;

public sealed class SyncBlockedViewModel : ObservableObject
{
    private bool _perFile;

    public SyncBlockedViewModel(string projectName, string upstream, IReadOnlyList<string> files)
    {
        ProjectName = projectName;
        Upstream = upstream;
        Files = files.Select(f => new SyncBlockedFile(f, !UnityRewrites(f))).ToList();
    }

    public string ProjectName { get; }
    public string Upstream { get; }
    public IReadOnlyList<SyncBlockedFile> Files { get; }
    public string Heading => Files.Count == 1 ? L.Tr("dialog.syncBlocked.headingOne", ProjectName) : L.Tr("dialog.syncBlocked.heading", ProjectName, Files.Count);
    public string Intro => L.Tr("dialog.syncBlocked.intro", Upstream);
    public bool CanChoosePerFile => Files.Count > 1 && !PerFile;
    public bool PerFile
    {
        get => _perFile;
        set
        {
            if (SetField(ref _perFile, value))
            {
                OnPropertyChanged(nameof(CanChoosePerFile));
            }
        }
    }

    public IReadOnlyList<string> KeepMinePaths(bool? all) => all switch
    {
        true => Files.Select(f => f.Path).ToList(),
        false => Array.Empty<string>(),
        null => Files.Where(f => f.KeepMine).Select(f => f.Path).ToList(),
    };

    /// <summary>Files Unity regenerates without being asked (package locks, project settings), where the incoming
    /// version is the likelier pick. Only seeds the per-file choice; both sides are backed up either way.</summary>
    public static bool UnityRewrites(string path) =>
        path.EndsWith("/packages-lock.json", StringComparison.OrdinalIgnoreCase)
        || path.Equals("packages-lock.json", StringComparison.OrdinalIgnoreCase)
        || (path.Contains("ProjectSettings/", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase));
}

public sealed class SyncBlockedFile : ObservableObject
{
    private bool _keepMine;

    public SyncBlockedFile(string path, bool keepMine)
    {
        Path = path;
        _keepMine = keepMine;
    }

    public string Path { get; }
    public bool KeepMine
    {
        get => _keepMine;
        set
        {
            if (SetField(ref _keepMine, value))
            {
                OnPropertyChanged(nameof(TakeTheirs));
            }
        }
    }
    public bool TakeTheirs
    {
        get => !_keepMine;
        set => KeepMine = !value;
    }
}
