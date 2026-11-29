using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Services;

namespace BasisPM.App.Views;

public partial class CloneBasisWindow : Window
{
    public CloneBasisWindow() => InitializeComponent();

    private void OnCreate(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CloneBasisViewModel { CanCreate: true } model)
        {
            Close(model.Choice);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private async void OnBrowseLocation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not CloneBasisViewModel model)
        {
            return;
        }
        try
        {
            var start = Directory.Exists(model.Location) ? await StorageProvider.TryGetFolderFromPathAsync(model.Location) : null;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = L.Tr("installs.picker.newProjectFolder"),
                AllowMultiple = false,
                SuggestedStartLocation = start,
            });
            if (folders?.FirstOrDefault()?.TryGetLocalPath() is { Length: > 0 } picked)
            {
                model.Location = picked;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Choosing where to keep a new project", ex);
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnAdvancedChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { IsChecked: not true } && DataContext is CloneBasisViewModel model)
        {
            model.HideAdvanced();
        }
    }
}
