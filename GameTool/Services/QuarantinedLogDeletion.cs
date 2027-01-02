using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Game.Tool;

// Explicit user-confirmed deletion, not automatic cleanup. Windows handle-based disposition
// prevents closing a verified file and later deleting a different file at that pathname.
internal static class QuarantinedLogDeletion
{
    internal sealed record Reviewed(string Path, string Relative, long Bytes, DateTime ModifiedUtc, DateTime CreatedUtc, uint Volume, uint IndexHigh, uint IndexLow);
    internal static Reviewed Preview(string root, string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows 전용");
        root = Path.GetFullPath(root);
        string drive = Path.GetPathRoot(root)!;
        if (drive.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(drive).DriveType != DriveType.Fixed)
            throw new IOException("로컬 고정 디스크만 지원합니다.");
        string quarantine = Path.Combine(root, "_LG09_Quarantine");
        path = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(quarantine, path);
        string[] parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.IsPathRooted(relative) || parts.Length < 2 || !Guid.TryParseExact(parts[0], "N", out _) ||
            parts.Any(p => p == ".." || p == "." || p.Contains(':') || p.Equals("_LG09_Quarantine", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("격리 범위 외부 파일");
        LogStorageService.CheckNoLinks(Path.GetDirectoryName(path)!);
        var info = new FileInfo(path);
        if (!info.Exists || !LogStorageService.Eligible(info, 1, 1))
            throw new IOException("관리된 로그만 삭제 가능: 최근 24시간, 활성 PID, 미확인 이름 및 연결 파일 제외");
        using var handle = CreateFileW(path, 0x80u, 7, IntPtr.Zero, 3, 0x00200000u, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "격리 파일 확인 실패");
        if (!GetFileInformationByHandle(handle, out var identity)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((identity.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) != 0 || identity.Links != 1 ||
            (((long)identity.SizeHigh << 32) | identity.SizeLow) != info.Length ||
            FileTime(identity.WriteHigh, identity.WriteLow) != info.LastWriteTimeUtc ||
            FileTime(identity.CreateHigh, identity.CreateLow) != info.CreationTimeUtc)
            throw new IOException("파일 정보 변경 또는 하드 링크 감지");
        CheckExactPath(handle, path);
        return new(path, relative, info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc, identity.Volume, identity.IndexHigh, identity.IndexLow);
    }

    internal static void Delete(string root, Reviewed reviewed)
    {
        var current = Preview(root, reviewed.Path);
        if (current != reviewed) throw new IOException("확인 후 파일이 변경되었습니다.");
        using var handle = CreateFileW(current.Path, 0x80000000u | 0x00010000u, 0, IntPtr.Zero, 3, 0x00200000u, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "파일 잠금/삭제 권한 확인 실패");
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        long bytes = ((long)info.SizeHigh << 32) | info.SizeLow;
        if ((info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) != 0 || info.Links != 1 ||
            bytes != current.Bytes || info.Volume != current.Volume || info.IndexHigh != current.IndexHigh || info.IndexLow != current.IndexLow ||
            FileTime(info.WriteHigh, info.WriteLow) != current.ModifiedUtc ||
            FileTime(info.CreateHigh, info.CreateLow) != current.CreatedUtc)
            throw new IOException("파일 정보 변경 또는 하드 링크 감지");
        CheckExactPath(handle, current.Path);
        LogStorageService.CheckNoLinks(Path.GetDirectoryName(current.Path)!);
        if (!LogStorageService.InactiveManagedName(current.Path)) throw new IOException("활성 프로세스 또는 미확인 파일");
        var disposition = new Disposition { DeleteFile = 1 };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<Disposition>()))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "삭제 실패");
        // Only the checked handle is marked for deletion; no pathname-based File.Delete.
    }
    private static void CheckExactPath(SafeFileHandle handle, string path)
    {
        var actual = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, 0);
        if (length == 0 || length >= actual.Capacity || !actual.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("실제 열린 경로가 검토 경로와 일치하지 않습니다.");
    }
    private static DateTime FileTime(uint high, uint low) => DateTime.FromFileTimeUtc(((long)high << 32) | low);
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Attributes, CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Disposition { public byte DeleteFile; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int type, ref Disposition info, uint size);
}
