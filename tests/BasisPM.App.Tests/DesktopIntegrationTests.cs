using BasisPM.App.Services;
using Xunit;

namespace BasisPM.App.Tests;

public sealed class DesktopIntegrationTests
{
    [Theory]
    [InlineData("/home/u/Apps/BasisPackageManager.AppImage", "\"/home/u/Apps/BasisPackageManager.AppImage\"")]
    [InlineData("/home/u/My Apps/Basis.AppImage", "\"/home/u/My Apps/Basis.AppImage\"")]
    [InlineData("/home/u/$cash/50%/a\"b`c\\d", "\"/home/u/\\\\$cash/50%%/a\\\\\"b\\\\`c\\\\\\\\d\"")]
    public void Exec_paths_survive_desktop_entry_escaping(string path, string expected) => Assert.Equal(expected, DesktopIntegration.ExecQuote(path));

    [Fact]
    public void The_menu_entry_launches_the_appimage_and_handles_basispm_links()
    {
        var entry = DesktopIntegration.MenuEntry("/home/u/Basis.AppImage", "/home/u/.local/share/BasisPM/basispm.png");
        Assert.StartsWith("[Desktop Entry]\n", entry);
        Assert.Contains("\nExec=\"/home/u/Basis.AppImage\" %u\n", entry);
        Assert.Contains("\nIcon=/home/u/.local/share/BasisPM/basispm.png\n", entry);
        Assert.Contains($"\nMimeType=x-scheme-handler/{DeepLink.Scheme};\n", entry);
        Assert.DoesNotContain("NoDisplay", entry);
    }

    [Fact]
    public void Installing_replaces_an_older_copy_and_makes_it_executable()
    {
        var root = Directory.CreateTempSubdirectory("basispm-install-").FullName;
        try
        {
            var source = Path.Combine(root, "download.AppImage");
            var target = Path.Combine(root, "Applications", DesktopIntegration.InstalledFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(source, "new");
            File.WriteAllText(target, "old");

            DesktopIntegration.CopyIntoPlace(source, target);

            Assert.Equal("new", File.ReadAllText(target));
            Assert.Equal(new[] { target }, Directory.GetFiles(Path.GetDirectoryName(target)!));
            if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(target).HasFlag(UnixFileMode.UserExecute));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void A_failed_install_leaves_the_existing_copy_alone()
    {
        var root = Directory.CreateTempSubdirectory("basispm-install-").FullName;
        try
        {
            var target = Path.Combine(root, DesktopIntegration.InstalledFileName);
            File.WriteAllText(target, "old");

            Assert.ThrowsAny<IOException>(() => DesktopIntegration.CopyIntoPlace(Path.Combine(root, "missing"), target));

            Assert.Equal("old", File.ReadAllText(target));
            Assert.Single(Directory.GetFiles(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void The_installed_file_is_recognised_through_a_linked_parent_folder()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("basispm-install-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "real", "Applications"));
            Directory.CreateSymbolicLink(Path.Combine(root, "home"), Path.Combine(root, "real"));
            var real = Path.Combine(root, "real", "Applications", "é.AppImage");
            File.WriteAllText(real, "");

            Assert.True(DesktopIntegration.IsSameFile(real, Path.Combine(root, "home", "Applications", "é.AppImage")));
            Assert.False(DesktopIntegration.IsSameFile(real, Path.Combine(root, "home", "other.AppImage")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("/tmp/.mount_a/usr/bin/:/usr/bin:/bin", "/tmp/.mount_a", "/usr/bin:/bin")]
    [InlineData("/tmp/.mount_ab/usr/bin:/usr/bin", "/tmp/.mount_a", "/tmp/.mount_ab/usr/bin:/usr/bin")]
    [InlineData("/usr/bin:/bin", null, "/usr/bin:/bin")]
    public void The_old_mount_is_dropped_from_path(string path, string? folder, string expected) => Assert.Equal(expected, DesktopIntegration.WithoutFolder(path, folder));

    [Fact]
    public void The_menu_entry_leaves_out_a_missing_icon() => Assert.DoesNotContain("Icon=", DesktopIntegration.MenuEntry("/x", null));
}
