using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

/// <summary>Local package inventory. Records are not signatures or live deployment state.</summary>
internal static class ReleaseVersionStore
{
    internal sealed record FileEntry(string Relative, long Bytes, string Sha256);
    internal sealed record Version(string Id, DateTimeOffset CreatedUtc, string Target, string Origin, string PackagePath,
        string[] Directories, FileEntry[] Files, string? RecoveredFrom = null);
    internal sealed record Listing(Version[] Versions, string[] Notes);
    internal sealed record Difference(int Added, int Removed, int Changed, string[] Details)
    {
        public bool Matches => Added == 0 && Removed == 0 && Changed == 0;
        public override string ToString() => $"추가 {Added:N0} / 누락 {Removed:N0} / 변경 {Changed:N0}";
    }
    private sealed record Tree(string[] Directories, string[] Files);
    private const int MaxEntries = 100000;
    private const int MaxRecordBytes = 64 * 1024 * 1024;
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    private static string Folder(string root) => DevelopmentWorkspaceService.StateDirectory(root, "ReleaseVersions");
    private static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Inside(string basePath, string path)
    {
        string relative = Path.GetRelativePath(basePath, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
    private static void NoLinks(string path)
    {
        for (DirectoryInfo? d = new DirectoryInfo(path); d != null; d = d.Parent)
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("연결 폴더는 지원하지 않습니다: " + d.FullName);
    }
    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    private static string Resolve(string root, string relative, bool checkDisk = true)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') || relative.Contains(':') ||
            relative.Split('/').Any(p => p.Length == 0 || p == "." || p == ".." || p.EndsWith(".") || p.EndsWith(" ") ||
                p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException("잘못된 상대 경로: " + relative);
        if (checkDisk) return ProjectHealthSettingsLoader.ResolveRelative(root, relative);
        string full = Path.GetFullPath(Path.Combine(root, relative));
        if (!Inside(Canonical(root), full) || Comparer.Equals(Canonical(root), full)) throw new InvalidDataException("기준 경로 밖 파일");
        return full;
    }
    private static Tree Enumerate(string root, CancellationToken token)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        NoLinks(root);
        var dirs = new List<string>(); var files = new List<string>();
        var pending = new Stack<string>(); pending.Push(root);
        var seen = new HashSet<string>(Comparer);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            foreach (string path in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                token.ThrowIfCancellationRequested();
                if (seen.Count >= MaxEntries) throw new IOException("패키지 항목 수 제한(100,000) 초과");
                var attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReparsePoint) != 0) throw new IOException("연결 파일/폴더 발견: " + path);
                string relative = Relative(root, path);
                Resolve(root, relative);
                if (!seen.Add(relative)) throw new IOException("중복 경로: " + relative);
                if ((attr & FileAttributes.Directory) != 0) { dirs.Add(relative); pending.Push(path); }
                else files.Add(relative);
            }
        }
        return new(dirs.OrderBy(p => p, Comparer).ToArray(), files.OrderBy(p => p, Comparer).ToArray());
    }
    private static FileEntry ReadHash(string root, string relative, CancellationToken token, string? copyTo = null)
    {
        token.ThrowIfCancellationRequested();
        string path = Resolve(root, relative);
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        using var dest = copyTo == null ? null : new FileStream(copyTo, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024); long bytes = 0; int n;
        try
        {
            while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, n); dest?.Write(buffer, 0, n); bytes += n;
            }
            if (bytes != source.Length) throw new IOException("파일 크기 변경: " + relative);
            return new FileEntry(relative, bytes, Convert.ToHexString(sha.GetHashAndReset()));
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
    private static Version Capture(string path, string target, string origin, CancellationToken token, string? from = null)
    {
        path = Canonical(path);
        var tree = Enumerate(path, token);
        if (tree.Files.Length == 0) throw new InvalidDataException("비어 있는 패키지는 등록할 수 없습니다.");
        var files = tree.Files.Select(f => ReadHash(path, f, token)).ToArray();
        var after = Enumerate(path, token);
        if (!tree.Files.SequenceEqual(after.Files, Comparer) || !tree.Directories.SequenceEqual(after.Directories, Comparer))
            throw new IOException("해시 계산 중 패키지 구조가 변경되었습니다.");
        return new Version(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, target, origin, path, tree.Directories, files, from);
    }
    private static void Save(string root, Version version, CancellationToken token)
    {
        string folder = Folder(root); Directory.CreateDirectory(folder); NoLinks(folder);
        string path = Path.Combine(folder, version.Id + ".json");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(version);
            if (data.Length > MaxRecordBytes) throw new IOException("버전 기록 크기 제한 초과");
            File.WriteAllBytes(temp, data); token.ThrowIfCancellationRequested(); File.Move(temp, path, false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    internal static Version Register(string root, string path, string target, string origin, CancellationToken token)
    {
        if (Inside(Canonical(path), Canonical(Folder(root))) || Inside(Canonical(path), Canonical(root)) || Inside(Canonical(Folder(root)), Canonical(path)))
            throw new IOException("저장소 전체 또는 버전 기록 폴더는 패키지로 등록할 수 없습니다.");
        var record = Capture(path, target, origin, token);
        Save(root, record, token); return record;
    }
    internal static async Task<string> RecordSuccessAsync(string root, string path, string target, string origin, CancellationToken token)
    {
        try
        {
            var record = await Task.Run(() => Register(root, path, target, origin, token), token);
            return $"버전 이력 등록: {record.Id[..12]} | {record.Files.Length:N0}개 파일";
        }
        catch (OperationCanceledException) { return "패키지는 생성되었으나 버전 이력 등록이 취소되었습니다. 수동 등록이 가능합니다."; }
        catch (Exception ex) { return "패키지는 생성되었으나 버전 이력 등록 실패: " + ex.Message; }
    }
    private static Version ReadRecord(string path)
    {
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxRecordBytes) throw new IOException("지원하지 않는 기록 파일");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var v = JsonSerializer.Deserialize<Version>(stream) ?? throw new InvalidDataException("기록 없음");
        if (!Guid.TryParseExact(v.Id, "N", out _) || !Comparer.Equals(Path.GetFileNameWithoutExtension(path), v.Id) ||
            !Path.IsPathFullyQualified(v.PackagePath) || string.IsNullOrWhiteSpace(v.Target) || v.Directories == null || v.Files == null ||
            v.Files.Length == 0 || v.Files.Length + (long)v.Directories.Length > MaxEntries) throw new InvalidDataException("버전 기록 오류");
        var names = new HashSet<string>(Comparer);
        foreach (string dir in v.Directories)
        {
            Resolve(v.PackagePath, dir, checkDisk: false);
            if (!names.Add(dir)) throw new InvalidDataException("중복 폴더");
        }
        foreach (var file in v.Files)
        {
            if (file == null || file.Bytes < 0 || file.Sha256 == null || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("파일 해시 오류");
            Resolve(v.PackagePath, file.Relative, checkDisk: false);
            if (!names.Add(file.Relative)) throw new InvalidDataException("중복 파일");
        }
        return v;
    }
    internal static Listing List(string root, CancellationToken token)
    {
        var versions = new List<Version>(); var notes = new List<string>();
        string folder = Folder(root);
        if (!Directory.Exists(folder)) return new(versions.ToArray(), notes.ToArray());
        NoLinks(folder);
        long loadedBytes = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(100))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                long candidateBytes = new FileInfo(path).Length;
                if (candidateBytes > MaxRecordBytes) throw new IOException("기록 크기 제한 초과");
                if (loadedBytes + candidateBytes > MaxRecordBytes) { notes.Add("기록 로드 합계 64 MiB 한도 도달"); break; }
                loadedBytes += candidateBytes;
                versions.Add(ReadRecord(path));
            }
            catch (Exception ex) { notes.Add(Path.GetFileName(path) + ": " + ex.Message); }
        }
        return new(versions.OrderByDescending(v => v.CreatedUtc).ToArray(), notes.ToArray());
    }
    internal static Difference Compare(Version old, Version newer)
    {
        var before = old.Files.ToDictionary(f => f.Relative, Comparer);
        var after = newer.Files.ToDictionary(f => f.Relative, Comparer);
        var details = new List<string>(); int added = 0, removed = 0, changed = 0;
        void Detail(string s) { if (details.Count < 100) details.Add(s); }
        foreach (var f in after.Values)
            if (!before.TryGetValue(f.Relative, out var previous)) { added++; Detail("+ " + f.Relative); }
            else if (previous.Bytes != f.Bytes || !Comparer.Equals(previous.Sha256, f.Sha256)) { changed++; Detail("~ " + f.Relative); }
        foreach (var f in before.Values) if (!after.ContainsKey(f.Relative)) { removed++; Detail("- " + f.Relative); }
        foreach (string dir in newer.Directories.Except(old.Directories, Comparer)) { added++; Detail("+ 폴더 " + dir); }
        foreach (string dir in old.Directories.Except(newer.Directories, Comparer)) { removed++; Detail("- 폴더 " + dir); }
        return new(added, removed, changed, details.ToArray());
    }
    internal static Difference Verify(Version version, CancellationToken token) => Compare(version, Capture(version.PackagePath, version.Target, "verify", token));

    internal static void ValidateRecoveryPath(string root, Version version, string destination)
    {
        if (!Path.IsPathFullyQualified(destination)) throw new IOException("절대 경로를 지정하세요.");
        destination = Canonical(destination); string source = Canonical(version.PackagePath);
        if (File.Exists(destination) || Directory.Exists(destination) || Inside(Canonical(root), destination) ||
            Inside(Canonical(Folder(root)), destination) || Inside(source, destination) || Inside(destination, source))
            throw new IOException("기존 경로, 저장소/기록 내부, 원본과 겹치는 위치는 사용할 수 없습니다.");
        string parent = Path.GetDirectoryName(destination) ?? throw new IOException("상위 폴더 필요");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        NoLinks(parent); NoLinks(source);
    }
    internal static string Recover(string root, Version version, string destination, CancellationToken token)
    {
        ValidateRecoveryPath(root, version, destination);
        destination = Canonical(destination);
        var sourceTree = Enumerate(version.PackagePath, token);
        if (!sourceTree.Files.ToHashSet(Comparer).SetEquals(version.Files.Select(f => f.Relative)) ||
            !sourceTree.Directories.ToHashSet(Comparer).SetEquals(version.Directories)) throw new IOException("원본 패키지 구성 변경");
        string staging = Path.Combine(Path.GetDirectoryName(destination)!, ".gtu10-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            foreach (string dir in version.Directories.OrderBy(p => p.Count(c => c == '/')))
            { token.ThrowIfCancellationRequested(); Directory.CreateDirectory(Resolve(staging, dir)); }
            foreach (var f in version.Files)
            {
                token.ThrowIfCancellationRequested();
                string target = Resolve(staging, f.Relative);
                var copied = ReadHash(version.PackagePath, f.Relative, token, target);
                if (copied.Bytes != f.Bytes || !Comparer.Equals(copied.Sha256, f.Sha256)) throw new IOException("원본 해시 불일치: " + f.Relative);
            }
            var check = Compare(version, Capture(staging, version.Target, "verify", token));
            if (!check.Matches) throw new IOException("복구 복사본 검증 실패: " + check);
            ValidateRecoveryPath(root, version, destination); token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        // Record verified bytes at the new location; source is never moved or overwritten.
        try
        {
            Save(root, version with { Id = Guid.NewGuid().ToString("N"), CreatedUtc = DateTimeOffset.UtcNow,
                PackagePath = destination, Origin = "복구 복사본", RecoveredFrom = version.Id }, CancellationToken.None);
            return "복구 복사 및 SHA-256 검증 완료: " + destination;
        }
        catch (Exception ex) { return "복구 복사 완료, 이력 등록 실패: " + ex.Message + " | " + destination; }
    }
}
