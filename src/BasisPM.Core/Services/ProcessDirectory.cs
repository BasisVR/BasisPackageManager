using System.Runtime.InteropServices;
using System.Text;

namespace BasisPM.Core.Services;

/// <summary>Platform-specific lookup of a process's current working directory.</summary>
internal static class ProcessDirectory
{
    private const int VnodePathInfo = 9, VnodeInfoSize = 152, MaxPath = 1024;

    internal static string? WorkingDirectory(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return new DirectoryInfo($"/proc/{pid}/cwd").LinkTarget;
            if (!OperatingSystem.IsMacOS()) return null;
            var buffer = new byte[2 * (VnodeInfoSize + MaxPath)];
            return CwdFromVnodePathInfo(buffer, ProcPidInfo(pid, VnodePathInfo, 0, buffer, buffer.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        { return null; }
    }

    internal static string? CwdFromVnodePathInfo(byte[] buffer, int length)
    {
        if (length < VnodeInfoSize + 1 || buffer.Length < length) return null;
        var end = Array.IndexOf(buffer, (byte)0, VnodeInfoSize, Math.Min(MaxPath, length - VnodeInfoSize));
        var count = end < 0 ? Math.Min(MaxPath, length - VnodeInfoSize) : end - VnodeInfoSize;
        return count > 0 ? Encoding.UTF8.GetString(buffer, VnodeInfoSize, count) : null;
    }

    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "proc_pidinfo")]
    private static extern int ProcPidInfo(int pid, int flavor, ulong argument, byte[] buffer, int bufferSize);
}
