using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.Core.Services;

namespace BasisPM.App.Views;

public partial class PackageReviewWindow : Window
{
    public PackageReviewWindow() => InitializeComponent();

    private void OnInstall(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PackageReviewViewModel { CanInstall: true }) Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private async void OnCopyIssues(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PackageReviewViewModel review || Clipboard is not { } clipboard)
        {
            return;
        }
        try
        {
            await clipboard.SetTextAsync(review.IssuesText());
            CopyIssuesLabel.Text = L.Tr("review.button.copiedIssues");
            DispatcherTimer.RunOnce(() => CopyIssuesLabel.Text = L.Tr("review.button.copyIssues"), TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"Copying the install check issues for {review.Review.PackageId}", ex);
        }
    }

    private void OnOpenFolder(object? sender, RoutedEventArgs e) => (DataContext as PackageReviewViewModel)?.OpenFolder();
}
