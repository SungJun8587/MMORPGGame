using System;
using System.IO;

namespace Core.Util;

public static class GameDataPath
{
    /// <param name="path">설정에 적힌 데이터 경로.</param>
    /// <param name="preferExecutable">실행 파일 쪽 데이터 폴더를 현재 폴더보다 먼저 찾는다.</param>
    /// <param name="folderName">상위 폴더까지 찾아 볼 데이터 폴더 이름. path 가 이 이름과 다르면 전체 경로로만 바꾼다.</param>
    /// <param name="markerFile">데이터 폴더로 인정하는 표지 파일.</param>
    public static string Resolve(string path, bool preferExecutable = false, string folderName = "GameData", string markerFile = "Hero.json")
    {
        if (string.IsNullOrEmpty(path) || Path.IsPathRooted(path)) return path;
        if (!string.Equals(path, folderName, StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(path);
        string local = Path.GetFullPath(path);
        string deployed = Path.Combine(AppContext.BaseDirectory, path);
        bool Valid(string p) => File.Exists(Path.Combine(p, markerFile));
        if (preferExecutable && Valid(deployed)) return deployed;
        if (Valid(local)) return local;
        if (Valid(deployed)) return deployed;
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, path);
                if (Valid(candidate)) return candidate;
            }
        return local;
    }
}
