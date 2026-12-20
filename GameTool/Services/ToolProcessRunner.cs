using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        catch (IOException) { writer?.Dispose(); writer = null; }
        catch (UnauthorizedAccessException) { writer?.Dispose(); writer = null; }
        catch (ArgumentException) { writer?.Dispose(); writer = null; }

        var logGate = new object();
        var stopwatch = Stopwatch.StartNew();
        void Report(string line)
        {
            lock (logGate)
            {
                if (writer != null)
                {
                    try { writer.WriteLine(DateTimeOffset.Now.ToString("O") + " " + line); }
                    catch (IOException) { writer.Dispose(); writer = null; }
                    catch (UnauthorizedAccessException) { writer.Dispose(); writer = null; }
                    catch (ObjectDisposedException) { writer = null; }
                }
            }
            try { onLine(line); }
            catch (ObjectDisposedException) { /* UI window disposed during cancellation. */ }
            catch (InvalidOperationException) { /* UI window closed while output was arriving. */ }
        }

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("프로세스 시작 실패");
        }
        catch
        {
            writer?.Dispose();
            throw;
        }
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
        using var registration = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });
        async Task DrainAsync(StreamReader reader, string prefix)
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                Report(prefix + line);
        }
        var stdout = DrainAsync(process.StandardOutput, "");
        var stderr = DrainAsync(process.StandardError, "[ERR] ");
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Report("[END] exit=" + process.ExitCode + ", elapsed=" + stopwatch.Elapsed);
            return process.ExitCode;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            Report("[END] canceled or failed, elapsed=" + stopwatch.Elapsed);
            throw;
        }
        finally
        {
            writer?.Dispose();
        }
    }
}
