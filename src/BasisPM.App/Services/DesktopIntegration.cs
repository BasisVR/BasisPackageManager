using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Platform;
using BasisPM.Core.Services;

namespace BasisPM.App.Services;

public static class DesktopIntegration
{
    public const string MenuFile = "basispm.desktop";
    public const string InstalledFileName = "BasisPackageManager.AppImage";

    /// <summary>Set when the app moved itself: <c>Program.Main</c> starts this AppImage once the old one has shut down.</summary>
    public static string? RestartInto { get; set; }

    public static string? AppImagePath => OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } path ? path : null;

    public static string ApplicationsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "applications");

    public static string InstalledPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", InstalledFileName);

    public static string? MenuEntryFile => Path.Combine(ApplicationsFolder, MenuFile) is var file && File.Exists(file) ? file : null;

    /// <summary>True when installing would move the running AppImage rather than only add its menu entry.</summary>
    public static bool WouldMove => AppImagePath is { } exe && !IsSameFile(exe, InstalledPath);

    /// <summary>
    /// Moves the running AppImage to <see cref="InstalledPath"/> and adds it to the applications menu.
    /// Returns true when it moved: the app must then restart, because the updater still knows the old path.
    /// </summary>
    public static bool Install()
    {
        var exe = AppImagePath ?? throw new InvalidOperationException("Only the AppImage can be added to the applications menu.");
        var target = InstalledPath;
        if (IsSameFile(exe, target))
        {
            AddToApplicationsMenu(exe);
            return false;
        }

        var link = CommandLineTool.InstalledLink();
        CopyIntoPlace(exe, target);
        AddToApplicationsMenu(target);
        try
        {
            if (link is not null) CommandLineTool.InstallLink(target, new[] { Path.GetDirectoryName(link)! }, null);
        }
        catch (IOException ex) { DiagnosticLog.Write("Pointing the basispm command at the moved AppImage", ex); }

        // Last, so a failure anywhere above leaves the original working.
        try { File.Delete(exe); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Removing {exe} after installing", ex); }
        return true;
    }

    /// <summary>Copies next to the target, then renames over it, so a failed copy never damages an existing install.</summary>
    public static void CopyIntoPlace(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var staged = target + ".new";
        try
        {
            File.Copy(source, staged, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(staged, File.GetUnixFileMode(staged) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Move(staged, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(staged); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Removing {staged}", ex); }
            throw;
        }
    }

    /// <summary>
    /// Compares through symlinks. $APPIMAGE is already resolved, while the home folder may not be
    /// (/home is a link on Fedora Atomic), and mistaking the installed file for another one would delete it.
    /// </summary>
    public static bool IsSameFile(string a, string b) => string.Equals(RealPath(a), RealPath(b), StringComparison.Ordinal);

    private static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) return full;
        var buffer = new byte[4097];
        return realpath(full, buffer) == IntPtr.Zero ? full : Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
    }

    [DllImport("libc")]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] resolved);

    /// <summary>Starts the moved AppImage without the variables that describe the old one.</summary>
    public static void StartMoved(string exe)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var name in new[] { "APPIMAGE", "APPDIR", "ARGV0", "OWD" }) psi.Environment.Remove(name);
        if (ToolSearchPath.OriginalPath is { } path) psi.Environment["PATH"] = WithoutFolder(path, Environment.GetEnvironmentVariable("APPDIR"));
        // Started with --appimage-extract-and-run because this system can't mount it: do the same again.
        if (AppContext.BaseDirectory.Contains("/appimage_extracted_", StringComparison.Ordinal)) psi.Environment["APPIMAGE_EXTRACT_AND_RUN"] = "1";
        Process.Start(psi)?.Dispose();
    }

    /// <summary>Drops the entries the old AppImage added to PATH for its own mount, which is gone once it exits.</summary>
    public static string WithoutFolder(string path, string? folder) => string.IsNullOrEmpty(folder)
        ? path
        : string.Join(':', path.Split(':').Where(p => p != folder && !p.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal)));

    public static string ExecQuote(string path)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in path)
        {
            if (c is '"' or '`' or '$' or '\\') quoted.Append('\\');
            quoted.Append(c == '%' ? "%%" : c.ToString());
        }
        return quoted.Append('"').ToString().Replace("\\", "\\\\");
    }

    public static string MenuEntry(string exe, string? icon) =>
        "[Desktop Entry]\n" +
        "Type=Application\n" +
        "Name=Basis Package Manager\n" +
        "Comment=Clone Basis, add packages and keep them up to date\n" +
        $"Exec={ExecQuote(exe)} %u\n" +
        (icon is null ? "" : $"Icon={icon}\n") +
        "Terminal=false\n" +
        "Categories=Development;\n" +
        "StartupWMClass=BasisPM.App\n" +
        $"MimeType=x-scheme-handler/{DeepLink.Scheme};\n";

    private static void AddToApplicationsMenu(string exe)
    {
        Directory.CreateDirectory(ApplicationsFolder);
        File.WriteAllText(Path.Combine(ApplicationsFolder, MenuFile), MenuEntry(exe, WriteIcon()));
        DeepLink.RunQuiet("update-desktop-database", ApplicationsFolder);
    }

    public static void RefreshApplicationsMenu()
    {
        try
        {
            var file = Path.Combine(ApplicationsFolder, MenuFile);
            if (AppImagePath is not { } exe || !File.Exists(file)) return;
            var icon = Path.Combine(AppDataPaths.LocalRoot, "basispm.png");
            var entry = MenuEntry(exe, File.Exists(icon) ? icon : null);
            if (File.ReadAllText(file) != entry) File.WriteAllText(file, entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write("Updating the applications menu entry", ex); }
    }

    private static string? WriteIcon()
    {
        try
        {
            Directory.CreateDirectory(AppDataPaths.LocalRoot);
            var path = Path.Combine(AppDataPaths.LocalRoot, "basispm.png");
            using var source = AssetLoader.Open(new Uri("avares://BasisPM.App/Assets/BasisLogo.png"));
            using var target = File.Create(path);
            source.CopyTo(target);
            return path;
        }
        catch (Exception ex) { DiagnosticLog.Write("Saving the applications menu icon", ex); return null; }
    }
}
