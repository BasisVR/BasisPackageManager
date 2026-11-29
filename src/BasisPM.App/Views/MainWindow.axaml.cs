using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Interactivity;
using BasisPM.App.Localization;
using BasisPM.App.Services;
using BasisPM.App.ViewModels;
using BasisPM.Core.Services;

namespace BasisPM.App.Views;

public partial class MainWindow : Window
{
    private bool _serverStopConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        // The ambient background (gradient pan + blurred blobs) animates forever, forcing a repaint
        // every frame. Pause it whenever the window isn't in the foreground so a backgrounded or
        // minimized app spends ~no CPU on rendering; it resumes the moment the window is focused.
        Closing += OnClosing;
        DataContextChanged += OnDataContextChanged;
    }

    private MainWindowViewModel? _statusVm;
    private DispatcherTimer? _statusHideTimer;

    // The status bar shows only while there is a message: it fades in, fades out, then leaves the layout.
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_statusVm is not null)
        {
            _statusVm.PropertyChanged -= OnStatusVmChanged;
        }
        _statusVm = DataContext as MainWindowViewModel;
        if (_statusVm is not null)
        {
            _statusVm.PropertyChanged += OnStatusVmChanged;
        }
        UpdateStatusBar();
    }

    private void OnStatusVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.CanCopyStatus))
        {
            Dispatcher.UIThread.Post(UpdateStatusBar);
        }
    }

    private void UpdateStatusBar()
    {
        bool show = _statusVm?.CanCopyStatus == true;
        _statusHideTimer?.Stop();
        if (show)
        {
            StatusBar.IsVisible = true;
            StatusBar.Opacity = 1;
            return;
        }
        StatusBar.Opacity = 0;
        _statusHideTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(220), DispatcherPriority.Normal, (_, _) =>
        {
            _statusHideTimer!.Stop();
            if (_statusVm?.CanCopyStatus != true)
            {
                StatusBar.IsVisible = false;
            }
        });
        _statusHideTimer.Start();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_serverStopConfirmed || DataContext is not MainWindowViewModel vm || !vm.ServerVM.IsServerRunning) return;
        e.Cancel = true;
        if (!await Dialogs.ConfirmAsync(L.Tr("server.console.closeTitle"), L.Tr("server.console.closeBody", vm.ServerVM.RunningProjectName))) return;
        await vm.ServerVM.StopServerAsync();
        _serverStopConfirmed = true;
        Close();
    }

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && DataContext is MainWindowViewModel vm)
            vm.NavigateTo(tag);
    }

    private async void OnCopyStatusClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var clipboard = Clipboard;
        if (clipboard is null || string.IsNullOrEmpty(vm.StatusMessage)) return;
        try
        {
            await clipboard.SetTextAsync(vm.StatusMessage);
            vm.SetStatus(L.Tr("shell.status.copied"), StatusKind.Success);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Copying diagnostic logs to the clipboard", ex);
            vm.SetStatus(L.Tr("shell.status.copyFailed", ex.Message), StatusKind.Error);
        }
    }

    private void OnDismissStatusClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.DismissStatus();
    }
}
