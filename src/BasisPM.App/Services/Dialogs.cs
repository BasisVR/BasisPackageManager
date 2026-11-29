using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.App.Views;
using BasisPM.Core.Models;
using BasisPM.Core.Services;

namespace BasisPM.App.Services;

/// <summary>Modal prompts shown over the main window.</summary>
public static class Dialogs
{
    private static Window? Owner => Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d ? d.MainWindow : null;

    /// <summary>Shows an event reminder in the corner of the screen. It has no owner, so it appears even while the main window is minimized.</summary>
    public static void ShowEventReminder(EventCard card)
    {
        var window = new EventReminderWindow { DataContext = card };
        // A reminder left open must not keep the app running after the main window closes. A start made only to show reminders has no main window.
        if (Owner is { } main)
        {
            void CloseWithMain(object? sender, EventArgs e) => window.Close();
            main.Closed += CloseWithMain;
            window.Closed += (_, _) => main.Closed -= CloseWithMain;
        }
        window.Show();
    }

    private static FilePickerFileType PackageListFileType => new("Basis package list")
    {
        Patterns = new[] { "*.json" },
        MimeTypes = new[] { "application/json" },
    };

    /// <summary>Asks for a display name; returns the trimmed value, or null if cancelled/empty.</summary>
    public static async Task<string?> PromptAliasAsync(string title, string path, string suggested)
    {
        var owner = Owner;
        return owner is null ? null : await new AliasPromptWindow(title, path, suggested).ShowDialog<string?>(owner);
    }

    /// <summary>Asks which install to target; returns the chosen one, or null if cancelled.</summary>
    public static async Task<BasisInstall?> PickInstallAsync(string title, IReadOnlyList<BasisInstall> installs)
    {
        var owner = Owner;
        return owner is null ? null : await new InstallPickerWindow(title, installs).ShowDialog<BasisInstall?>(owner);
    }

    /// <summary>Shows the registry package-list picker; returns the chosen list, or null if cancelled.</summary>
    public static async Task<PackageList?> PickPackageListAsync(IReadOnlyList<PackageList> lists)
    {
        var owner = Owner;
        return owner is null ? null : await new PackageListPickerWindow(lists).ShowDialog<PackageList?>(owner);
    }

    public static async Task<bool> ReviewPackageAsync(PackageReviewViewModel model)
    {
        var owner = Owner;
        return owner is not null && await new PackageReviewWindow { DataContext = model }.ShowDialog<bool>(owner);
    }

    /// <summary>A yes/no prompt; returns true only if the user chose Yes.</summary>
    public static async Task<bool> ConfirmAsync(string title, string message)
    {
        var owner = Owner;
        return owner is not null && await new ConfirmWindow(title, message).ShowDialog<bool>(owner);
    }

    public static async Task<bool> AskShowBackupAsync(string project, string size, string zip)
    {
        var owner = Owner;
        return owner is not null && await new BackupDoneDialog(project, size, zip).ShowDialog<bool>(owner);
    }

    /// <summary>Shows the create-package-list dialog; returns the draft, or null if cancelled.</summary>
    public static async Task<PackageListDraft?> CreatePackageListAsync(string suggestedName, string basisLine, IReadOnlyList<PackageListEntry> candidates)
    {
        var owner = Owner;
        return owner is null ? null : await new CreatePackageListWindow(suggestedName, basisLine, candidates).ShowDialog<PackageListDraft?>(owner);
    }

    /// <summary>Prompts for a save location and writes the package-list JSON there; returns the saved path, or null if cancelled.</summary>
    public static async Task<string?> SavePackageListFileAsync(string suggestedFileName, string json)
    {
        var owner = Owner;
        if (owner is null)
        {
            return null;
        }

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.Tr("packages.picker.savePackageList"),
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "json",
            FileTypeChoices = new[] { PackageListFileType },
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        await File.WriteAllTextAsync(path, json);
        return path;
    }

    /// <summary>Prompts the user to pick a local package-list file; returns its path, or null if cancelled.</summary>
    public static async Task<string?> OpenPackageListFileAsync()
    {
        var owner = Owner;
        if (owner is null)
        {
            return null;
        }

        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.Tr("packages.picker.openPackageList"),
            AllowMultiple = false,
            FileTypeFilter = [PackageListFileType],
        });
        return files?.FirstOrDefault()?.TryGetLocalPath();
    }

    /// <summary>Shows a mounted package's changes and collects pull-request details; returns the signed-in request, or null if cancelled.</summary>
    public static async Task<SubmitPrDraft?> SubmitPrAsync(SubmitPrViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new SubmitPrWindow(model).ShowDialog<SubmitPrDraft?>(owner);
    }

    /// <summary>Shows the version picker; returns the chosen version, or null if cancelled.</summary>
    public static async Task<PackageVersionOption?> PickVersionAsync(string title, PackageVersions versions)
    {
        var owner = Owner;
        return owner is null ? null : await new VersionPickerWindow(title, versions).ShowDialog<PackageVersionOption?>(owner);
    }

    /// <summary>Shows the branch picker; returns the chosen branch, or null if cancelled.</summary>
    public static async Task<BranchChoice?> PickBranchAsync(string title, string subtitle, IReadOnlyList<BranchGroup> groups)
    {
        var owner = Owner;
        return owner is null ? null : await new BranchPickerWindow(title, subtitle, groups).ShowDialog<BranchChoice?>(owner);
    }

    public static async Task<BasisUpdateDecision> ReviewBasisUpdateAsync(BasisUpdateReviewViewModel model)
    {
        var owner = Owner;
        return owner is null
            ? BasisUpdateDecision.Cancel
            : await new BasisUpdateWindow(model).ShowDialog<BasisUpdateDecision>(owner);
    }

    public static async Task<BasisUpdateResult?> ResolveBasisConflictsAsync(MergeConflictsViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new MergeConflictsWindow(model).ShowDialog<BasisUpdateResult?>(owner);
    }

    public static async Task ShowBasisChangesAsync(BasisChangesViewModel model)
    {
        var owner = Owner;
        if (owner is not null) await new BasisChangesWindow(model).ShowDialog(owner);
    }

    public static async Task<NewProjectChoice?> ChooseNewProjectAsync(CloneBasisViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new CloneBasisWindow { DataContext = model }.ShowDialog<NewProjectChoice?>(owner);
    }

    public static async Task<ProjectPartsChoice?> EditPartsAsync(ProjectPartsViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new ProjectPartsWindow { DataContext = model }.ShowDialog<ProjectPartsChoice?>(owner);
    }

    public static async Task<bool> ReviewPackageUpdateAsync(PackageUpdateViewModel model)
    {
        var owner = Owner;
        return owner is not null && await new PackageUpdateWindow(model).ShowDialog<bool>(owner);
    }

    public static async Task<SharePackageDraft?> SharePackageAsync(SharePackageViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new SharePackageWindow(model).ShowDialog<SharePackageDraft?>(owner);
    }

    public static async Task<IReadOnlyList<string>?> ShowSyncBlockedAsync(SyncBlockedViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new SyncBlockedWindow { DataContext = model }.ShowDialog<IReadOnlyList<string>?>(owner);
    }

    public static async Task<object?> ShowNeedsYouAsync(NeedsYouViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new NeedsYouWindow { DataContext = model }.ShowDialog<object?>(owner);
    }

    public static async Task ShowProjectFilesAsync(ProjectFilesViewModel model)
    {
        var owner = Owner;
        if (owner is not null) await new ProjectFilesWindow { DataContext = model }.ShowDialog(owner);
    }

    public static async Task ShowLicensesAsync(LicensesViewModel model)
    {
        var owner = Owner;
        if (owner is not null) await new LicensesWindow { DataContext = model }.ShowDialog(owner);
    }

    public static async Task ShowSetupAsync(ProjectSetupViewModel model)
    {
        var owner = Owner;
        if (owner is not null) await new ProjectSetupWindow { DataContext = model }.ShowDialog(owner);
    }

    public static async Task ShowStorageAsync(ProjectStorageViewModel model)
    {
        var owner = Owner;
        if (owner is not null) await new ProjectStorageWindow { DataContext = model }.ShowDialog(owner);
    }

    public static async Task<NewPackageDraft?> NewPackageAsync(NewPackageViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new NewPackageWindow(model).ShowDialog<NewPackageDraft?>(owner);
    }

    public static async Task<PublishDraft?> PublishPackageAsync(PublishPackageViewModel model)
    {
        var owner = Owner;
        return owner is null ? null : await new PublishPackageWindow(model).ShowDialog<PublishDraft?>(owner);
    }
}