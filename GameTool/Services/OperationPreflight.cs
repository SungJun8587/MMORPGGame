using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Game.Tool;

/// <summary>Read-only check of concrete operation inputs. Does not execute build, restore or publish.</summary>
internal sealed class OperationPreflight
{
    internal sealed record Check(string Level, string Name, string Detail);
    private readonly List<Check> checks = new();
    private readonly string root;
    private readonly HashSet<string> inspected = new(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyList<Check> Checks => checks;
    internal bool Blocked => checks.Any(c => c.Level == "차단");
    internal OperationPreflight(string repositoryRoot) { root = Path.GetFullPath(repositoryRoot); }
    internal void Pass(string name, string detail) => checks.Add(new("통과", name, detail));
    internal void Warn(string name, string detail) => checks.Add(new("주의", name, detail));
    internal void Block(string name, string detail) => checks.Add(new("차단", name, detail));
    internal void RequireFile(string path, string name)
    {
        if (File.Exists(path)) Pass(name, path); else Block(name, "파일 없음: " + path);
    }

    internal void Tool(string file)
    {
        // The actual operations use executable names, so availability on PATH is relevant.
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p => p.Trim().Trim('"')).Where(p => p.Length > 0).ToList();
        if (file.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            paths.Add(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0"));
        foreach (string dir in paths)
        {
            try
            {
                string full = Path.Combine(dir, file);
                if (File.Exists(full)) { Pass(file, full + " (버전/실행 가능 여부 미검증)"); return; }
            }
            catch (ArgumentException) { }
        }
        Block(file, "실행 파일을 PATH에서 찾을 수 없습니다.");
    }

    internal void Settings(bool required)
    {
        try
        {
            var loader = ProjectHealthSettingsLoader.Load(root);
            loader.ValidateBuildSettings(); ProjectBuildPlanner.ValidateHierarchy(loader);
            Pass("빌드 설정", loader.SettingsPath);
        }
        catch (Exception ex)
        {
            if (required) Block("빌드 설정", ex.Message);
            else Warn("빌드 설정", "스크립트 경로 기준 실행: " + ex.Message);
        }
    }

    internal void Disk(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
            long free = drive.AvailableFreeSpace;
            string detail = $"{free / (1024.0 * 1024 * 1024):F1} GiB 여유 (예상 필요량 미산정)";
            if (free < 1024L * 1024 * 1024) Warn("디스크 여유", detail); else Pass("디스크 여유", detail);
        }
        catch (Exception ex) { Warn("디스크 여유", "확인 불가: " + ex.Message); }
    }

    internal void Output(string path, bool outsideRepository, string? allowedNewParent = null)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)) { Block("출력 폴더", "절대 경로가 필요합니다."); return; }
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (File.Exists(output) || Directory.Exists(output)) Block("출력 폴더", "기존 경로 덮어쓰기 금지: " + output);
            else Pass("신규 출력 경로", output);
            string relative = Path.GetRelativePath(root, output);
            bool inside = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            if (inside)
            {
                if (outsideRepository || relative == ".") Block("출력 위치", "저장소 외부 경로 필요");
                else Warn("출력 위치", "저장소 내부: 생성 결과물이 소스 관리/빌드 탐색에 포함될 수 있습니다.");
            }
            string? parent = Path.GetDirectoryName(output);
            if (parent == null || (!Directory.Exists(parent) && !(allowedNewParent != null && parent.Equals(allowedNewParent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.GetDirectoryName(parent)))))
                Block("출력 상위 폴더", "존재하는 상위 폴더가 필요합니다.");
            for (var d = parent == null ? null : new DirectoryInfo(parent); d != null; d = d.Parent)
                if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) { Block("출력 경로", "연결 폴더 경유 금지: " + d.FullName); break; }
            Disk(parent ?? output);
            Warn("출력 권한", "읽기 전용 검사: 실제 쓰기 권한/용량은 작업 시작 시 확인됩니다.");
        }
        catch (Exception ex) { Block("출력 경로", ex.Message); }
    }

    internal void Project(string path, bool required = true)
    {
        try
        {
            path = Path.GetFullPath(path);
            if (inspected.Contains(path)) return;
            if (inspected.Count >= 200)
            {
                if (inspected.Count == 200) { Warn("프로젝트 참조", "200개 검사 한도 도달: 나머지는 실제 빌드에서 확인"); inspected.Add(path); }
                return;
            }
            inspected.Add(path);
            if (!File.Exists(path))
            {
                if (required) Block("프로젝트", "파일 없음: " + path); else Warn("조건부 참조", "파일 없음: " + path);
                return;
            }
            if (!Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                Warn("솔루션", path + " (전체 MSBuild 구성/솔루션 내부 참조는 실제 빌드에서 확인)");
                return;
            }
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
            var doc = XDocument.Load(reader);
            if (doc.Root?.Name.LocalName != "Project") { Block("프로젝트 XML", path); return; }
            Pass("프로젝트 XML", path);
            foreach (var reference in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                string? include = reference.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(include)) continue;
                if (include.IndexOfAny(new[] { '$', '@', '%', '*', '?', ';' }) >= 0)
                { Warn("동적 프로젝트 참조", path + " (MSBuild 평가 필요)"); continue; }
                string referenced = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, include));
                bool conditional = reference.AncestorsAndSelf().Any(e => e.Attribute("Condition") != null);
                // Conditional references may not participate in this configuration.
                if (conditional) { if (!File.Exists(referenced)) Warn("조건부 참조", referenced); continue; }
                Project(referenced);
            }
        }
        catch (Exception ex) { if (required) Block("프로젝트 검사", ex.Message); else Warn("프로젝트 검사", ex.Message); }
    }

    internal void JsonConfig(string relative, string kind)
    {
        try
        {
            var entry = new UnifiedSettingsService.Entry("사전 검증", relative, kind, false);
            string path = UnifiedSettingsService.PathFor(root, entry);
            UnifiedSettingsService.Validate(root, entry, UnifiedSettingsService.Read(path));
            Pass("설정 JSON", relative + (kind == "syntax" ? " (구문만)" : ""));
        }
        catch (Exception ex) { Block("설정 JSON", relative + " | " + ex.Message); }
    }
    internal void ViewerInputs()
    {
        // The client publisher requires source-config output as well as the manifest script.
        JsonConfig("GameViewer/Config/GameViewer.json", ClientSettingsStore.ViewerFile);
        JsonConfig("GameViewer/Config/EngineSettings.json", ClientSettingsStore.EngineFile);
        RequireFile(Path.Combine(root, "GameTool", "Scripts", "Client", "Data", "Manifest", "manage_asset_manifest.py"), "리소스 Manifest 스크립트");
    }
    internal void ServerInputs()
    {
        RequireFile(Path.Combine(root, "GameTool", "Scripts", "Client", "Deployment", "Patch", "Verify-ServerPackage.py"), "서버 패키지 검사 스크립트");
    }

    internal void PublicKey(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 16384) throw new InvalidDataException("공개키 파일 없음 또는 크기 초과");
            string pem = File.ReadAllText(path).Trim();
            if (!Regex.IsMatch(pem, @"\A-----BEGIN PUBLIC KEY-----\r?\n[A-Za-z0-9+/=\r\n]+-----END PUBLIC KEY-----\z"))
                throw new InvalidDataException("공개 SPKI PEM만 허용합니다 (비밀키 금지).");
            using var rsa = RSA.Create(); rsa.ImportFromPem(pem);
            if (rsa.KeySize < 2048) throw new InvalidDataException("RSA 2048비트 이상 필요");
            Pass("공개키", "RSA " + rsa.KeySize + "비트 SPKI");
        }
        catch (Exception ex) { Block("공개키", ex.Message); }
    }

    internal static OperationPreflight Build(string root, IEnumerable<BuildPlanItem> plan, string config, string operation, bool restore)
    {
        var value = new OperationPreflight(root); value.Settings(true); value.Tool("dotnet.exe"); value.Disk(root);
        foreach (var item in plan) value.Project(item.Path);
        if (operation == "clean") value.Warn("정리 작업", "선택된 빌드 출력이 삭제됩니다.");
        if (!restore && operation != "clean") value.Warn("NuGet 복원 비활성", "기존 복원 결과가 필요합니다.");
        if (plan.Any(p => p.Selection.AreaId.Equals("GameTool", StringComparison.OrdinalIgnoreCase)))
            value.Warn("실행 중 GameTool", "현재 실행 파일과 출력 경로가 겹치면 파일 잠금으로 실패할 수 있습니다.");
        value.Warn("검증 범위", "SDK 버전, MSBuild 평가, NuGet 복원 및 실제 컴파일은 실행 단계에서 확인됩니다.");
        return value;
    }

    internal static OperationPreflight Publish(string root, string output, IEnumerable<string> projects, string? script = null,
        bool outside = true, string? newParent = null, bool python = false, string? pem = null)
    {
        var value = new OperationPreflight(root); value.Settings(script == null); value.Tool("dotnet.exe");
        if (script != null) { value.Tool("powershell.exe"); value.RequireFile(script, "배포 스크립트"); }
        if (python) value.Tool("python.exe");
        if (pem != null) { value.Tool("openssl.exe"); value.PublicKey(pem); }
        foreach (var project in projects) value.Project(project);
        value.Output(output, outside, newParent);
        value.Warn("배포 검증 범위", "사전 검증은 패키지 생성/실행/운영 환경 준비 완료를 보증하지 않습니다.");
        return value;
    }

    internal static string ViewerProject(string root) => Path.Combine(root, "GameViewer", "App", "GameViewer.App.csproj");
    internal static string ServerProject(string root, string role) => Path.Combine(root, "GameServer", role, "Game." + role + ".csproj");
}
