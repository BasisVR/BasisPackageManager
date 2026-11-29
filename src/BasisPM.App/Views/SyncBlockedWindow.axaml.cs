using Avalonia.Controls;
using Avalonia.Interactivity;
using BasisPM.App.ViewModels;

namespace BasisPM.App.Views;

public partial class SyncBlockedWindow : Window
{
    public SyncBlockedWindow() => InitializeComponent();

    private SyncBlockedViewModel Model => (SyncBlockedViewModel)DataContext!;

    private void OnKeepMine(object? sender, RoutedEventArgs e) => Close(Model.KeepMinePaths(true));

    private void OnTakeTheirs(object? sender, RoutedEventArgs e) => Close(Model.KeepMinePaths(false));

    private void OnApplyChoices(object? sender, RoutedEventArgs e) => Close(Model.KeepMinePaths(null));

    private void OnChoosePerFile(object? sender, RoutedEventArgs e) => Model.PerFile = true;

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
