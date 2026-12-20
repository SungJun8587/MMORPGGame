using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT39: Synthetic WinForms output benchmark. No build scripts or game servers are started.</summary>
internal sealed class LogThroughputBenchmarkDialog : Form
{
    private readonly ComboBox rate = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly NumericUpDown duration = new() { Minimum = 2, Maximum = 60, Value = 5, Width = 65 };
    private readonly Button run = new() { Text = "테스트 시작", AutoSize = true };
    private readonly Button stop = new() { Text = "중지", AutoSize = true, Enabled = false };
    private readonly Button save = new() { Text = "CSV 저장", AutoSize = true, Enabled = false };
    private readonly Button regression = new() { Text = "반복 회귀 비교", AutoSize = true };
    private readonly Button aggregate = new() { Text = "반복 결과 분석", AutoSize = true };
    private readonly Button compare = new() { Text = "이전 결과 비교", AutoSize = true, Enabled = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 48, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8) };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9) };
    private readonly BatchedExecutionOutput batched;
    private readonly System.Windows.Forms.Timer sampleTimer = new() { Interval = 250 };
    private CancellationTokenSource? cancellation;
    private bool closeRequested;
    private bool finishing;
    private readonly Stopwatch elapsed = new();
    private string csv = "";
    private long peakPending;
    private long peakMemory;
    private long startMemory;
    private double producerSeconds;

    internal LogThroughputBenchmarkDialog()
    {
        Text = "로그 출력 부하 테스트 (합성 데이터)";
        Width = 930; Height = 580; StartPosition = FormStartPosition.CenterParent;
        rate.Items.AddRange(new object[] { "1,000", "5,000", "10,000" });
        rate.SelectedIndex = 1;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8) };
        bar.Controls.Add(new Label { Text = "목표 줄/초", AutoSize = true, Margin = new Padding(4, 8, 4, 0) });
        bar.Controls.Add(rate);
        bar.Controls.Add(new Label { Text = "시간(초)", AutoSize = true, Margin = new Padding(12, 8, 4, 0) });
        bar.Controls.Add(duration);
        bar.Controls.Add(run); bar.Controls.Add(stop); bar.Controls.Add(save); bar.Controls.Add(compare); bar.Controls.Add(aggregate); bar.Controls.Add(regression);
        Controls.Add(output); Controls.Add(status); Controls.Add(bar);
        batched = new BatchedExecutionOutput(output);
        run.Click += async (_, _) => await RunAsync();
        stop.Click += (_, _) => cancellation?.Cancel();
        save.Click += (_, _) => SaveCsv();
        compare.Click += (_, _) => { using var dialog = new LogBenchmarkComparisonDialog(csv); dialog.ShowDialog(this); };
        aggregate.Click += (_, _) => { using var dialog = new LogBenchmarkStatisticsDialog(); dialog.ShowDialog(this); };
        regression.Click += (_, _) => { using var dialog = new LogBenchmarkRegressionDialog(); dialog.ShowDialog(this); };
        sampleTimer.Tick += (_, _) => Sample();
        FormClosing += (_, e) =>
        {
            if (cancellation == null) return;
            // Keep controls alive until the async producer and final UI flush finish.
            closeRequested = true;
            e.Cancel = true;
            if (!finishing) cancellation.Cancel();
            stop.Enabled = false;
            status.Text = "테스트 중지 및 정리 중입니다. 잠시 기다려 주세요.";
        };
        FormClosed += (_, _) => { sampleTimer.Stop(); sampleTimer.Dispose(); batched.Dispose(); };
        status.Text = "대기 중 · 테스트는 화면 출력만 측정하며 서버·빌드 작업을 실행하지 않습니다.";
    }

    private void Sample()
    {
        if (IsDisposed || Disposing) return;
        var m = batched.GetMetrics();
        peakPending = Math.Max(peakPending, m.Pending);
        peakMemory = Math.Max(peakMemory, GC.GetTotalMemory(false));
        status.Text = $"수신 {m.Received:N0} | 출력 {m.Displayed:N0} | 대기 {m.Pending:N0} | 생략 {m.Dropped:N0}"
            + $" | 입력/출력 {m.InputPerSecond:N0}/{m.OutputPerSecond:N0}줄/초 | {m.Pressure}";
    }

    private async Task RunAsync()
    {
        if (cancellation != null || closeRequested || IsDisposed || Disposing) return;
        cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        run.Enabled = false; stop.Enabled = true; save.Enabled = false; compare.Enabled = false;
        aggregate.Enabled = false; regression.Enabled = false;
        rate.Enabled = false; duration.Enabled = false;
        batched.Reset(); output.Clear(); csv = "";
        peakPending = 0; producerSeconds = 0; startMemory = GC.GetTotalMemory(true); peakMemory = startMemory;
        int linesPerSecond = int.Parse(rate.SelectedItem!.ToString()!.Replace(",", ""), CultureInfo.InvariantCulture);
        int seconds = (int)duration.Value;
        elapsed.Restart(); sampleTimer.Start();
        string result = "완료";
        try
        {
            // Generate in 50ms intervals, keeping work off the UI thread.
            await Task.Run(async () =>
            {
                long sent = 0;
                var clock = Stopwatch.StartNew();
                long total = (long)linesPerSecond * seconds;
                while (sent < total)
                {
                    token.ThrowIfCancellationRequested();
                    long target = Math.Min(total, (long)(clock.Elapsed.TotalSeconds * linesPerSecond));
                    while (sent < target)
                    {
                        token.ThrowIfCancellationRequested();
                        batched.Enqueue($"GT39 synthetic line {sent + 1}: abcdef0123456789");
                        sent++;
                    }
                    await Task.Delay(20, token).ConfigureAwait(false);
                }
            }, token);
        }
        catch (OperationCanceledException) { result = "사용자 중지"; }
        catch (Exception ex) { result = "실패: " + ex.Message; }
        finally
        {
            finishing = true;
            sampleTimer.Stop();
            producerSeconds = elapsed.Elapsed.TotalSeconds;
            if (token.IsCancellationRequested && result == "완료")
                result = "사용자 중지";
            stop.Enabled = false;
            if (!IsDisposed && !Disposing)
            {
                try
                {
                    await batched.FlushRemainingAsync();
                }
                catch (Exception ex)
                {
                    result = "실패: 화면 로그 정리 오류 - " + ex.Message;
                }
                elapsed.Stop(); // Include final UI drain in measured wall time.
                Sample();
                var m = batched.GetMetrics();
                bool complete = result == "완료" && m.Pending == 0 &&
                    m.Received == (long)linesPerSecond * seconds &&
                    m.Displayed <= m.Received && m.Dropped <= m.Received &&
                    m.Received - m.Displayed == m.Dropped;
                string csvResult = result == "사용자 중지" ? "Cancelled"
                    : result.StartsWith("실패", StringComparison.Ordinal) ? "Failed"
                    : complete ? "Completed" : "Incomplete";
                csv = "Result,TargetLinesPerSecond,DurationSeconds,ElapsedSeconds,Received,Displayed,Pending,Dropped,PeakPending,StartManagedBytes,PeakManagedBytes"
                    + Environment.NewLine
                    + string.Join(",", csvResult,
                        linesPerSecond.ToString(CultureInfo.InvariantCulture),
                        seconds.ToString(CultureInfo.InvariantCulture),
                        elapsed.Elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture),
                        m.Received.ToString(CultureInfo.InvariantCulture),
                        m.Displayed.ToString(CultureInfo.InvariantCulture),
                        m.Pending.ToString(CultureInfo.InvariantCulture),
                        m.Dropped.ToString(CultureInfo.InvariantCulture),
                        peakPending.ToString(CultureInfo.InvariantCulture),
                        startMemory.ToString(CultureInfo.InvariantCulture),
                        peakMemory.ToString(CultureInfo.InvariantCulture))
                    + Environment.NewLine;
                status.Text += $" | {result} | 생성 {producerSeconds:F2}초 | 실측 출력 {m.Displayed / Math.Max(0.001, elapsed.Elapsed.TotalSeconds):N0}줄/초 (잔여 출력 포함) | 최대 대기 {peakPending:N0} | 관리 메모리 최대 {peakMemory / 1024d / 1024d:F1}MiB";
                if (m.Dropped > 0)
                    status.Text += " | 주의: 화면 출력 누락 발생";
                if (m.Pending > 0)
                    status.Text += " | 주의: 화면 출력 대기 잔여";
                if (result == "완료" && !complete)
                    status.Text += " | 경고: 생성량 부족 또는 잔여 대기열";
                run.Enabled = true; stop.Enabled = false; save.Enabled = true; compare.Enabled = complete;
                aggregate.Enabled = true; regression.Enabled = true;
                rate.Enabled = true; duration.Enabled = true;
                sampleTimer.Stop();
            }
            elapsed.Stop();
            cancellation.Dispose();
            cancellation = null;
            finishing = false;
            if (closeRequested && !IsDisposed && !Disposing)
                Close();
        }
    }

    private void SaveCsv()
    {
        if (csv.Length == 0) return;
        using var dialog = new SaveFileDialog
        {
            Filter = "CSV 파일 (*.csv)|*.csv",
            FileName = "GameTool_GT39_LogBenchmark.csv"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(dialog.FileName, csv, new UTF8Encoding(true)); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "CSV 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
