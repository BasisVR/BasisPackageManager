using BasisPM.Core.Models;

namespace BasisPM.Core.Services;

public enum BpmTemplateChangeKind { Add, Update, Delete, Conflict, Skip }

public record BpmTemplateChange(string Path, BpmTemplateChangeKind Kind, string Reason);

public sealed record BpmTemplatePlan(string Checkout, string From, string To, IReadOnlyList<BpmTemplateChange> Changes)
{
    public static readonly BpmTemplatePlan None = new("", "", "", Array.Empty<BpmTemplateChange>());
    public bool IsEmpty => Changes.Count == 0;
}

/// <summary>Optional support for copying and tracking project files from a pinned checkout.</summary>
public interface IProjectTemplates
{
    /// <summary>Repository-relative folder containing the template files. Defaults to the package project folder.</summary>
    string CheckoutProjectFolder(BpmCheckout checkout) => checkout.ProjectFolder;
    IReadOnlyList<string> Folders(BpmCheckout checkout);
    BpmResult Copy(string projectPath, string checkoutProject);
    Task<BpmTemplatePlan> PlanAsync(GitService git, ProjectLayout layout, string checkoutName, string toCommit, CancellationToken ct);
    BpmResult Apply(ProjectLayout layout, BpmTemplatePlan plan, BpmCheckout checkout);
}
