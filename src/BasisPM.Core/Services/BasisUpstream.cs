namespace BasisPM.Core.Services;

/// <summary>Branch cache shared only by projects using the same engine and upstream URL.</summary>
public sealed class BasisUpstream
{
    private static readonly TimeSpan HeadsCacheLifetime = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim _headsGate = new(1, 1);
    private readonly GitService _git;
    private IReadOnlyDictionary<string, string>? _heads;
    private DateTime _headsFetchedUtc;

    internal BasisUpstream(GitService git, ProjectEngine engine, string url)
    {
        _git = git;
        Engine = engine;
        Url = url;
    }

    public ProjectEngine Engine { get; }
    public BasisRepository Basis => Engine.Basis;
    public string Url { get; }

    internal void Invalidate() => _headsFetchedUtc = default;

    public async Task<IReadOnlyDictionary<string, string>> GetHeadsAsync(bool refresh = false, CancellationToken ct = default)
    {
        await _headsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _heads is { Count: > 0 } && DateTime.UtcNow - _headsFetchedUtc < HeadsCacheLifetime) return _heads;
            var heads = await _git.ListRemoteHeadsAsync(Url, ct).ConfigureAwait(false);
            if (heads.Count == 0) return _heads ?? heads;
            _heads = heads;
            _headsFetchedUtc = DateTime.UtcNow;
            return heads;
        }
        finally { _headsGate.Release(); }
    }

    public async Task<IReadOnlyList<string>> ListBranchesAsync(CancellationToken ct = default) =>
        BasisUpdateService.OrderBranches((await GetHeadsAsync(false, ct).ConfigureAwait(false)).Keys, Basis.FallbackBranch);
}
