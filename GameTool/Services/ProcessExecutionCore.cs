using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

/// <summary>Parent exit or inherited output handles could not be safely confirmed.</summary>
internal sealed class ProcessLifecycleException : IOException
{
    internal ProcessLifecycleException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>One lifecycle for build, test and script child processes. No shell, no global process search.</summary>
internal static class ProcessExecutionCore
{
    internal const int MaxLineCharacters = 32768;
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Read bounded lines, including CRLF split across reads and an unterminated final line.</summary>
    internal static async Task ReadLinesAsync(TextReader reader, Action<string> onLine, CancellationToken token)
    {
        var buffer = new char[4096];
        var line = new StringBuilder(4096);
        bool truncated = false, previousCr = false;
        void Emit()
        {
            onLine(line.ToString() + (truncated ? " … [긴 출력 줄 잘림]" : ""));
            line.Clear(); truncated = false;
        }
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < count; i++)
            {
                char c = buffer[i];
                if (c == '\n' && previousCr) { previousCr = false; continue; }
                previousCr = c == '\r';
                if (c is '\r' or '\n') { Emit(); continue; }
                if (line.Length < MaxLineCharacters) line.Append(c);
                else truncated = true;
            }
        }
        if (line.Length > 0 || truncated) Emit();
    }

    /// <summary>Cancellation is reported only after confirming the parent exited. Descendant
    /// exit cannot be guaranteed once the parent has already exited; inherited pipes time out.</summary>
    internal static Task<int> RunAsync(ProcessStartInfo info, Action<bool, string> output, CancellationToken token) =>
        Task.Run(() => RunCoreAsync(info, output, token), CancellationToken.None);

    private static async Task<int> RunCoreAsync(ProcessStartInfo info, Action<bool, string> output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("프로세스 시작 실패");
        using var pumpCancellation = new CancellationTokenSource();
        var reportGate = new object();
        bool accepting = true;
        Exception? reportError = null;
        void Report(bool error, string line)
        {
            lock (reportGate)
            {
                if (!accepting || reportError != null) return;
                try { output(error, line); }
                catch (ObjectDisposedException) { /* UI disposed; continue draining. */ }
                catch (Exception ex) { reportError = ex; }
            }
        }
        var stdout = ReadLinesAsync(process.StandardOutput, line => Report(false, line), pumpCancellation.Token);
        var stderr = ReadLinesAsync(process.StandardError, line => Report(true, line), pumpCancellation.Token);
        var exit = process.WaitForExitAsync(CancellationToken.None);
        _ = exit.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var both = Task.WhenAll(stdout, stderr);
        // Observe both tasks even when cancellation or a pipe timeout prevents awaiting their completion.
        _ = both.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            // A failed reader must not leave the child blocked on a full pipe.
            var first = await Task.WhenAny(exit, stdout, stderr).WaitAsync(token).ConfigureAwait(false);
            if (first != exit)
            {
                await first.ConfigureAwait(false);
                var other = first == stdout ? stderr : stdout;
                var next = await Task.WhenAny(exit, other).WaitAsync(token).ConfigureAwait(false);
                if (next != exit) await next.ConfigureAwait(false);
            }
            await exit.WaitAsync(token).ConfigureAwait(false);
            try { await both.WaitAsync(DrainTimeout, token).ConfigureAwait(false); }
            catch (TimeoutException ex) { throw new ProcessLifecycleException("부모 프로세스 종료 후 출력 파이프가 닫히지 않았습니다. 잔류 자식 프로세스 여부를 확인하세요.", ex); }
            token.ThrowIfCancellationRequested();
            lock (reportGate)
                if (reportError != null) throw new IOException("프로세스 출력 처리 실패", reportError);
            return process.ExitCode;
        }
        catch (Exception original)
        {
            // Never let late stdout/stderr callbacks arrive after this run returns.
            lock (reportGate) accepting = false;
            pumpCancellation.Cancel();
            bool confirmed;
            try
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
                await exit.WaitAsync(ExitTimeout).ConfigureAwait(false);
                confirmed = process.HasExited;
            }
            catch (Exception) { confirmed = false; }
            // Stop readers without waiting indefinitely on inherited handles.
            try { await both.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { }
            if (!confirmed)
                throw new ProcessLifecycleException("프로세스 종료를 확인하지 못했습니다. 다시 실행하기 전에 작업 관리자에서 확인하세요.", original);
            throw;
        }
        finally
        {
            lock (reportGate) accepting = false;
        }
    }
}
