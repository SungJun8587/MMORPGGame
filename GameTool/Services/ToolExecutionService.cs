using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

/// <summary>Runs an explicitly selected executable without a shell; captures diagnostics and supports cancellation.</summary>
internal static class ToolExecutionService
{
    internal sealed record Result(int ExitCode, string StandardOutput, string StandardError);

    internal static async Task<Result> RunAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executable)) throw new ArgumentException("실행 파일을 지정하세요.", nameof(executable));
        if (!Directory.Exists(workingDirectory)) throw new DirectoryNotFoundException(workingDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        const int maxCapture = 300_000;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        bool outTruncated = false, errTruncated = false;
        void Append(bool error, string line)
        {
            var target = error ? stderr : stdout;
            target.AppendLine(line);
            if (target.Length > maxCapture)
            {
                target.Remove(0, target.Length - maxCapture);
                if (error) errTruncated = true; else outTruncated = true;
            }
        }
        int code = await ProcessExecutionCore.RunAsync(info, Append, cancellationToken).ConfigureAwait(false);
        const string marker = "[이전 출력 생략: 최대 300,000자 보관]\r\n";
        return new Result(code, (outTruncated ? marker : "") + stdout.ToString(), (errTruncated ? marker : "") + stderr.ToString());
    }
}
