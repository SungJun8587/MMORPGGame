using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text;

namespace Game.Tool;

internal sealed record BuildExecutionResult(int? ExitCode, bool Cancelled, double Seconds, string? Error, bool LifecycleUncertain = false)
{
    public bool Success => ExitCode == 0 && !Cancelled && Error == null;
}

internal static class ProjectBuildService
{
    internal static async Task<BuildExecutionResult> RunAsync(string path, string config, string operation,
        bool restore, Action<string> output, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var recent = new Queue<string>();
        var gate = new object();
        void Report(string line)
        {
            // Retain only a bounded, masked tail for a failed build; successful builds create no new log.
            lock (gate)
            {
                try { recent.Enqueue(IncidentAnalysisService.Redact(line)); }
                catch (Exception) { /* Diagnostic capture must never fail a build. */ }
                while (recent.Count > 400) recent.Dequeue();
            }
            output(line);
        }
        void SaveFailure(int? code, string? reason)
        {
            try
            {
                if (!ToolLogPaths.WriteFiles) return;
                string name = $"unified-build-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.log";
                using var writer = ToolLogPaths.OpenNew("Execution", name, new UTF8Encoding(true));
                if (writer == null) { output("[경고] 실패 로그 저장 위치 없음"); return; }
                string[] tail; lock (gate) tail = recent.ToArray();
                var header = new[] { $"{DateTimeOffset.Now:O} [START] dotnet", $"{DateTimeOffset.Now:O} [META] project={Path.GetFileName(path)};config={config};operation={operation}" };
                var footer = new List<string>();
                if (reason != null) footer.Add("[ERROR] " + IncidentAnalysisService.Redact(reason));
                footer.Add($"{DateTimeOffset.Now:O} [END] exit={code ?? -1}, elapsed={watch.Elapsed}");
                foreach (string line in header.Concat(tail).Concat(footer)) writer.WriteLine(line);
                writer.Flush();
                output("[INFO] 실패 로그 저장: " + (writer.BaseStream as FileStream)?.Name);
            }
            catch (Exception ex) { output("[경고] 실패 로그 저장 실패: " + ex.Message); }
        }
        try
        {
            token.ThrowIfCancellationRequested();
            var info = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Path.GetDirectoryName(path)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false)
            };
            info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "ko-KR";
            info.Environment["DOTNET_CLI_FORCE_UTF8_ENCODING"] = "1";
            info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            info.ArgumentList.Add(operation == "rebuild" ? "build" : operation);
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("--configuration");
            info.ArgumentList.Add(config);
            info.ArgumentList.Add("--nologo");
            if (operation == "rebuild") info.ArgumentList.Add("-t:Rebuild");
            if (!restore && operation != "clean") info.ArgumentList.Add("--no-restore");
            Report("dotnet " + string.Join(" ", info.ArgumentList));
            int code = await ProcessExecutionCore.RunAsync(info, (_, line) => Report(line), token).ConfigureAwait(false);
            if (code != 0) SaveFailure(code, null);
            return new(code, false, watch.Elapsed.TotalSeconds, null);
        }
        catch (OperationCanceledException) { return new(null, true, watch.Elapsed.TotalSeconds, null); }
        catch (Exception ex) { SaveFailure(null, ex.Message); return new(null, false, watch.Elapsed.TotalSeconds, ex.Message, ex is ProcessLifecycleException); }
    }
}
