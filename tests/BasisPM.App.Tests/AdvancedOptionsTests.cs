using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using BasisPM.App.Localization;
using BasisPM.App.ViewModels;
using BasisPM.App.Views;
using BasisPM.Core.Models;
using BasisPM.Core.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class AdvancedOptionsTests
{
    [AvaloniaFact]
    public void Every_page_with_developer_tools_has_its_own_advanced_toggle_that_starts_off()
    {
        Localizer.Instance.SetLanguage("en");
        SectionState.Load(null, new UserSettings());
        try
        {
            var shell = new MainWindowViewModel();
            var pages = new (Control View, string Key)[]
            {
                (new UnityView { DataContext = shell.UnityVM }, "unity.advanced"),
                (new SettingsView { DataContext = shell.SettingsVM }, "settings.advanced"),
            };
            foreach (var (view, key) in pages)
            {
                var toggle = Toggle(Show(view));
                Assert.Equal(key, SectionState.GetKey(toggle));
                Assert.False(toggle.IsChecked);
            }
        }
        finally { SectionState.Load(null, new UserSettings()); }
    }

    [AvaloniaFact]
    public void Project_advanced_tools_live_in_the_advanced_tab_with_no_toggles_left_on_its_pages()
    {
        Localizer.Instance.SetLanguage("en");
        SectionState.Load(null, new UserSettings());
        try
        {
            var shell = new MainWindowViewModel();
            var packages = Show(new PackagesView { DataContext = shell.PackagesVM });
            var server = Show(new ServerView { DataContext = shell.ServerVM });
            var projects = Show(new InstallsView { DataContext = shell.InstallsVM });
            foreach (var view in new[] { packages, server, projects })
            {
                Assert.DoesNotContain(view.GetLogicalDescendants().OfType<ToggleButton>(), t => t.Name == "AdvancedToggle");
            }
            Assert.DoesNotContain(packages.GetLogicalDescendants().OfType<Button>(), b => ReferenceEquals(b.Command, shell.PackagesVM.NewPackageCommand));
            Assert.DoesNotContain(server.GetLogicalDescendants().OfType<Expander>(), e => SectionState.GetKey(e) == "server.packages");

            shell.ProjectVM.SelectedTab = ProjectViewModel.AdvancedTab;
            Assert.True(shell.ProjectVM.IsAdvancedTab);
            var advanced = Show(new ProjectAdvancedView { DataContext = shell.ProjectVM });
            Assert.Single(advanced.GetLogicalDescendants().OfType<Button>(), b => ReferenceEquals(b.Command, shell.PackagesVM.NewPackageCommand));
            Assert.True(Section(advanced, "server.packages").IsVisible);
        }
        finally { SectionState.Load(null, new UserSettings()); }
    }

    [AvaloniaFact]
    public void Developer_settings_wait_for_advanced()
    {
        Localizer.Instance.SetLanguage("en");
        SectionState.Load(null, new UserSettings());
        try
        {
            var shell = new MainWindowViewModel();
            var settings = Show(new SettingsView { DataContext = shell.SettingsVM });
            Assert.False(Section(settings, "settings.cloneCache").IsVisible);
            Assert.False(Section(settings, "settings.detected").IsVisible);
            Assert.True(Section(settings, "settings.general").IsVisible);

            Toggle(settings).IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(Section(settings, "settings.cloneCache").IsVisible);
            Assert.True(Section(settings, "settings.detected").IsVisible);
        }
        finally { SectionState.Load(null, new UserSettings()); }
    }

    private static Control Show(Control view)
    {
        _ = new Window { Content = view };
        Dispatcher.UIThread.RunJobs();
        return view;
    }

    private static ToggleButton Toggle(Control view) => view.GetLogicalDescendants().OfType<ToggleButton>().Single(t => t.Name == "AdvancedToggle");

    private static Expander Section(Control view, string key) => view.GetLogicalDescendants().OfType<Expander>().Single(e => SectionState.GetKey(e) == key);
}
