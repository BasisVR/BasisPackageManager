using System.IO.Compression;

namespace BasisPM.Core.Services;

/// <summary>Writes the files selected by the project's layout into an atomic ZIP backup.</summary>
public sealed class BackupService
{
    public static bool CanBackUp(string projectPath) =>
        !string.IsNullOrWhiteSpace(projectPath) && ProjectLayout.For(projectPath).CanBackUp;

    /// <summary>
    /// Zips the backup-worthy folders of <paramref name="projectPath"/> into
    /// <paramref name="destDir"/> and returns the created .zip path. <paramref name="timestamp"/>
    /// names the file (pass e.g. <c>DateTime.Now.ToString("yyyyMMdd-HHmmss")</c>).
    /// </summary>
    public static Task<string> CreateBackupAsync(
        string projectPath, string destDir, string timestamp,
        Action<string>? onProgress = null, CancellationToken ct = default) =>
        CreateBackupAsync(ProjectLayout.For(projectPath), destDir, timestamp, onProgress, ct);

    public static async Task<string> CreateBackupAsync(
        ProjectLayout layout, string destDir, string timestamp,
        Action<string>? onProgress = null, CancellationToken ct = default)
    {
        var projectPath = layout.Root;
        if (!layout.CanBackUp) throw new InvalidOperationException("That folder has no project to back up.");

        Directory.CreateDirectory(destDir);
        var name = new DirectoryInfo(projectPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;
        var zipPath = Path.Combine(destDir, $"{name}-backup-{timestamp}.zip");
        var partialPath = zipPath + ".partial";

        try
        {
            await Task.Run(() =>
            {
                using (var zip = ZipFile.Open(partialPath, ZipArchiveMode.Create))
                {
                    foreach (var folder in layout.BackupFolders)
                    {
                        var src = Path.Combine(projectPath, folder);
                        if (!Directory.Exists(src) || (File.GetAttributes(src) & FileAttributes.ReparsePoint) != 0) continue;
                        onProgress?.Invoke($"Backing up {folder}…");
                        foreach (var file in EnumerateFilesWithoutLinks(src, layout))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (Platform.PathsEqual(file, zipPath) || Platform.PathsEqual(file, partialPath)) continue;
                            var rel = Path.GetRelativePath(projectPath, file).Replace('\\', '/');
                            try { zip.CreateEntryFromFile(file, rel, CompressionLevel.Fastest); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Skipping unreadable backup file {file}", ex); }
                        }
                    }
                }
                File.Move(partialPath, zipPath, overwrite: true);
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            try { if (File.Exists(partialPath)) File.Delete(partialPath); }
            catch (Exception ex) { DiagnosticLog.Write($"Deleting incomplete backup {partialPath}", ex); }
            throw;
        }

        return zipPath;
    }

    public static void RemoveIfEmpty(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Removing the empty backup folder {folder}", ex);
        }
    }

    private static IEnumerable<string> EnumerateFilesWithoutLinks(string root, ProjectLayout layout)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DiagnosticLog.Write($"Skipping unreadable backup folder {dir}", ex); continue; }
            foreach (var entry in entries)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || !layout.IncludeInBackup(entry)) continue;
                if (entry is DirectoryInfo) pending.Push(entry.FullName);
                else yield return entry.FullName;
            }
        }
    }
}
