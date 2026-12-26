using BasisPM.App.Services;

namespace BasisPM.App.ViewModels;

public sealed partial class PackagesViewModel
{
    private RelayCommand? _licensesCommand;
    private RelayCommand? _projectFilesCommand;

    public RelayCommand LicensesCommand => _licensesCommand ??= new RelayCommand(ShowLicensesAsync);
    public RelayCommand ProjectFilesCommand => _projectFilesCommand ??= new RelayCommand(ShowProjectFilesAsync);

    private Task ShowProjectFilesAsync() => _install is { HasUnityProject: true } install ? ShowProjectFilesAsync(install) : Task.CompletedTask;

    /// <summary>Shows Project files for <paramref name="install"/>; <paramref name="start"/> runs once the window has loaded the project.</summary>
    public async Task ShowProjectFilesAsync(BasisPM.Core.Models.BasisInstall install, Func<ProjectFilesViewModel, Task>? start = null)
    {
        var model = new ProjectFilesViewModel(install.UnityProjectPath, install.DisplayName, _gitService, CatalogForSetupAsync, async progress =>
        {
            if (!install.HasUnityProject) return null;
            var result = await BasisDev.RestoreAllAsync(install, switchListed: true, progress);
            return result.Ok ? null : result.Message;
        }, async () =>
        {
            if (ReferenceEquals(install, _install)) await ReloadInstalledAsync();
        }, RegistryPackageListsAsync)
        {
            PackagesChanged = () =>
            {
                VerifyAfterBasisChange(install.RepoRoot);
                return Task.CompletedTask;
            },
        };
        _ = LoadThenStartAsync();
        await Dialogs.ShowProjectFilesAsync(model);

        async Task LoadThenStartAsync()
        {
            await model.LoadAsync();
            if (start is not null)
            {
                await start(model);
            }
        }
    }

    private async Task ShowLicensesAsync()
    {
        if (_install is not { HasUnityProject: true } install) return;
        var model = new LicensesViewModel(install.UnityProjectPath, install.DisplayName);
        _ = model.LoadAsync();
        await Dialogs.ShowLicensesAsync(model);
    }
}
