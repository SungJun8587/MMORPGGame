// DurableFile.cs : 전원 장애에도 유지되는 파일 교체.
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace Core.Util;

internal static class DurableFile
{
    private const uint MoveFileReplaceExisting = 0x1;
    private const uint MoveFileWriteThrough = 0x8;

    /// <summary>
    /// source 를 destination 위로 원자적으로 옮기고, 이름 변경 자체가 디스크에 남은 뒤 돌아온다. 두 경로는 같은 디렉터리여야 한다.
    /// source 의 내용은 호출 전에 Flush(true) 해 둔다.
    /// </summary>
    public static void Replace(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileExW(ToExtendedLength(source), ToExtendedLength(destination), MoveFileReplaceExisting | MoveFileWriteThrough))
                throw new IOException("File replace failed.", new Win32Exception(Marshal.GetLastWin32Error()));
            return;
        }

        File.Move(source, destination, true);

        // POSIX 에서 이름 변경은 디렉터리를 fsync 해야 확정된다.
        int fd = open(Path.GetDirectoryName(Path.GetFullPath(destination))!, 0 /* O_RDONLY */);
        if (fd < 0)
            throw new IOException("Directory open failed.", new Win32Exception(Marshal.GetLastWin32Error()));
        try
        {
            if (fsync(fd) != 0)
                throw new IOException("Directory sync failed.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { close(fd); }
    }

    /// <summary>Win32 직접 호출은 MAX_PATH(260) 를 넘는 경로에 확장 접두어가 필요하다. fullPath 는 정규화된 절대 경로여야 한다.</summary>
    internal static string ToExtendedLength(string fullPath)
    {
        if (fullPath.Length < 260 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath.Substring(2) : @"\\?\" + fullPath;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string source, string destination, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
