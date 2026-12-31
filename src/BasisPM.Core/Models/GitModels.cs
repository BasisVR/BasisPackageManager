namespace BasisPM.Core.Models;

public enum GitChangeKind { Modified, Added, Deleted, Renamed, Untracked, Conflicted, Other }

public sealed record GitFileChange(string Code, string Path, GitChangeKind Kind, bool Staged)
{
    public string KindLabel => Kind switch
    {
        GitChangeKind.Modified => "modified",
        GitChangeKind.Added => "added",
        GitChangeKind.Deleted => "deleted",
        GitChangeKind.Renamed => "renamed",
        GitChangeKind.Untracked => "new",
        GitChangeKind.Conflicted => "conflict",
        _ => "changed",
    };
}

public sealed record GitStatus(string Branch, string ShortCommit, IReadOnlyList<GitFileChange> Changes, AheadBehind Upstream)
{
    public bool IsClean => Changes.Count == 0;
    public int ChangeCount => Changes.Count;
}

public sealed record AheadBehind(bool HasUpstream, int Ahead, int Behind, string? Name = null)
{
    public static readonly AheadBehind None = new(false, 0, 0);
    public bool IsUpToDate => HasUpstream && Ahead == 0 && Behind == 0;
}

public sealed record GitResult(bool Ok, int Code, string Output);

public sealed record GitRemoteFailure(string Remote, string? Url, string Reason);

public sealed record GitFetchResult(bool Ok, int Code, string Output, IReadOnlyList<GitRemoteFailure> Failed);

public sealed record GitTreeChange(string OldMode, string NewMode, string OldSha, string NewSha, char Status, string Path);

public sealed record GitPushEstimate(int Commits, long? Bytes);

public sealed record GitSparseCheckout(bool Enabled, bool Cone, IReadOnlyList<string> Patterns)
{
    public static readonly GitSparseCheckout Off = new(false, false, Array.Empty<string>());

    // Cone mode selects a set of directories. In pattern mode later rules can override earlier ones.
    public bool Matches(GitSparseCheckout other) =>
        Enabled == other.Enabled && (!Enabled || Cone == other.Cone && (Cone
            ? Patterns.ToHashSet(StringComparer.Ordinal).SetEquals(other.Patterns)
            : Patterns.SequenceEqual(other.Patterns, StringComparer.Ordinal)));
}
