using Avalonia;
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

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is CloneBasisViewModel model)
        {
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(CloneBasisViewModel.OnChoose) or nameof(CloneBasisViewModel.OnReview))
                {
                    Footer.InvalidateMeasure();
                }
            };
        }
    }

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
        FitToScreen();
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void FitToScreen()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
        {
            return;
        }
        var area = screen.WorkingArea.ToRect(screen.Scaling);
        var frame = FrameSize ?? ClientSize;
        var chromeHeight = Math.Max(0, frame.Height - ClientSize.Height);
        var height = Math.Max(MinHeight, Math.Min(Height, area.Height - chromeHeight));
        if (height >= Height)
        {
            return;
        }
        Height = height;
        var origin = Position.ToPoint(screen.Scaling);
        var y = Math.Max(area.Y, Math.Min(origin.Y, area.Bottom - height - chromeHeight));
        Position = PixelPoint.FromPoint(new Point(origin.X, y), screen.Scaling);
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
