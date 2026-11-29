using Avalonia.Controls;
using Avalonia.Interactivity;
using BasisPM.App.ViewModels;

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

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnAdvancedChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { IsChecked: not true } && DataContext is CloneBasisViewModel model)
        {
            model.HideAdvanced();
        }
    }
}
