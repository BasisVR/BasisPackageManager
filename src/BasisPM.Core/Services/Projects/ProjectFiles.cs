namespace BasisPM.Core.Services;

internal static class ProjectFiles
{
    public static void CopyFolder(string from, string to, bool skipGit = false, Func<string, byte[], byte[]>? transform = null)
    {
        bool Skip(string path) => skipGit && Path.GetRelativePath(from, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0] == ".git";
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories).Where(d => !Skip(d))) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Where(f => !Skip(f)))
        {
            var destination = Path.Combine(to, Path.GetRelativePath(from, file));
            if (File.Exists(destination)) continue;
            if (transform is null) File.Copy(file, destination);
            else File.WriteAllBytes(destination, transform(Path.GetRelativePath(from, file).Replace('\\', '/'), File.ReadAllBytes(file)));
        }
    }
}
