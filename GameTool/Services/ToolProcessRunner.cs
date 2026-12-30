using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

/// <summary>Streams a child process output and supports cooperative cancellation with tree termination.</summary>
internal static class ToolProcessRunner
{
    internal static async Task<int> RunAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, Action<string> onLine, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(workingDirectory)) throw new DirectoryNotFoundException(workingDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        // Log under the current user's profile; never place logs in the repository.
        // A log failure must not prevent a build or deployment.
        StreamWriter? writer = null;
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MMORPGGame", "GameTool", "ExecutionLogs");
            Directory.CreateDirectory(folder);
            var name = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fffffff", CultureInfo.InvariantCulture)
                + "_" + Guid.NewGuid().ToString("N")[..8] + ".log";
            writer = new StreamWriter(Path.Combine(folder, name), false, new UTF8Encoding(false))
            { AutoFlush = true };
        }
        catch (IOException) { try { writer?.Dispose(); } catch (Exception) { } writer = null; }
        catch (UnauthorizedAccessException) { try { writer?.Dispose(); } catch (Exception) { } writer = null; }
        catch (ArgumentException) { try { writer?.Dispose(); } catch (Exception) { } writer = null; }

        var logGate = new object();
        const long maxLogCharacters = 8 * 1024 * 1024;
        long loggedCharacters = 0;
        bool bodyLimited = false;
        void SafeDisposeWriter()
        {
            try { writer?.Dispose(); } catch (Exception) { }
            writer = null;
        }
        var stopwatch = Stopwatch.StartNew();
        void Report(string line, bool terminal = false)
        {
            lock (logGate)
            {
                if (writer != null)
                {
                    try
                    {
                        string safe = IncidentAnalysisService.Redact(line);
                        if (!bodyLimited && loggedCharacters + safe.Length + 48 > maxLogCharacters)
                        {
                            writer.WriteLine("[경고] 로그 본문 크기 제한 도달 — 후속 본문은 저장하지 않습니다.");
                            bodyLimited = true;
                        }
                        if (!bodyLimited || terminal)
                        {
                            writer.WriteLine(DateTimeOffset.Now.ToString("O") + " " + safe);
                            loggedCharacters += safe.Length + 48;
                        }
                    }
                    catch (Exception) { SafeDisposeWriter(); }
                }
            }
            try { onLine(line); }
            catch (ObjectDisposedException) { /* UI window disposed during cancellation. */ }
            catch (InvalidOperationException) { /* UI window closed while output was arriving. */ }
        }

        try
        {
            Report("[START] " + Path.GetFileName(executable));
            // Persist only non-sensitive, allowlisted execution attributes. Never log full
            // command lines or arbitrary argument values (which could contain secrets).
            var argv = new List<string>(start.ArgumentList);
            string Attribute(string key)
            {
                for (int i = 0; i + 1 < argv.Count; i++)
                    if (argv[i].Equals(key, StringComparison.OrdinalIgnoreCase))
                        return argv[i + 1];
                return "";
            }
            var script = Path.GetFileName(Attribute("-File"));
            var configuration = Attribute("-Configuration");
            if (configuration is not ("Debug" or "Release")) configuration = "Unknown";
            var role = Attribute("-Role");
            if (role.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(role, "^[A-Za-z0-9_-]{1,48}$"))
                role = "Unknown";
            if (!string.IsNullOrEmpty(script) && System.Text.RegularExpressions.Regex.IsMatch(script, "^[A-Za-z0-9_.-]{1,100}$"))
                Report("[META] script=" + script + ";config=" + configuration + ";role=" + role);
            int exitCode = await ProcessExecutionCore.RunAsync(start,
                (error, line) => Report((error ? "[ERR] " : "") + line), cancellationToken).ConfigureAwait(false);
            Report("[END] exit=" + exitCode + ", elapsed=" + stopwatch.Elapsed, terminal: true);
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            Report("[END] canceled, elapsed=" + stopwatch.Elapsed, terminal: true);
            throw;
        }
        catch (Exception ex)
        {
            Report("[ERROR] " + IncidentAnalysisService.Redact(ex.Message));
            Report("[END] failed, elapsed=" + stopwatch.Elapsed, terminal: true);
            throw;
        }
        finally
        {
            lock (logGate) { SafeDisposeWriter(); }
        }
    }
}
