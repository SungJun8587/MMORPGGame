using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT40: Compare two GT39 benchmark CSVs using matching workloads.</summary>
internal sealed class LogBenchmarkComparisonDialog : Form
{
    private readonly string currentCsv;
    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };
    private readonly Label summary = new()
    {
        Dock = DockStyle.Bottom, Height = 60, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(10)
    };
    private readonly Button open = new() { Text = "이전 결과 CSV 선택", AutoSize = true };
    private readonly Button export = new() { Text = "비교 결과 CSV 저장", AutoSize = true, Enabled = false };
    private string comparisonCsv = "";

    internal LogBenchmarkComparisonDialog(string currentCsv)
    {
        this.currentCsv = currentCsv;
        Text = "로그 성능 회귀 비교";
        Width = 980; Height = 510; StartPosition = FormStartPosition.CenterParent;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8) };
        bar.Controls.Add(open); bar.Controls.Add(export);
        grid.Columns.Add("metric", "측정 항목");
        grid.Columns.Add("before", "이전");
        grid.Columns.Add("after", "현재");
        grid.Columns.Add("change", "변화율");
        grid.Columns.Add("status", "판정");
        Controls.Add(grid); Controls.Add(summary); Controls.Add(bar);
        open.Click += (_, _) => OpenBaseline();
        export.Click += (_, _) => Export();
        summary.Text = "GT39에서 저장한 이전 CSV를 선택하세요. 동일한 목표 속도·시간의 완료된 테스트만 비교합니다.";
    }

    private sealed record Result(int Target, int Duration, double Elapsed,
        long Received, long Displayed, long Pending, long Dropped, long PeakPending,
        long StartBytes, long PeakBytes)
    {
        internal double Throughput => Elapsed > 0 ? Displayed / Elapsed : 0;
        internal long PeakGrowth => Math.Max(0, PeakBytes - StartBytes);
    }

    private static Result Parse(string csv)
    {
        var lines = csv.TrimStart('\uFEFF').Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 2) throw new FormatException("GT39 CSV는 헤더와 결과 한 줄로 구성되어야 합니다.");
        var header = lines[0].Split(',');
        var values = lines[1].Split(',');
        string[] expected = { "Result", "TargetLinesPerSecond", "DurationSeconds", "ElapsedSeconds",
            "Received", "Displayed", "Pending", "Dropped", "PeakPending", "StartManagedBytes", "PeakManagedBytes" };
        if (header.Length != expected.Length || values.Length != expected.Length ||
            !header.SequenceEqual(expected, StringComparer.Ordinal))
            throw new FormatException("GT39 벤치마크 CSV 형식이 아닙니다.");
        LogBenchmarkCsvValidation.Validate(values);
        if (values[0] != "Completed")
            throw new FormatException("완료된 테스트(Completed)만 비교할 수 있습니다.");
        int I(int n) => int.Parse(values[n], NumberStyles.Integer, CultureInfo.InvariantCulture);
        long L(int n) => long.Parse(values[n], NumberStyles.Integer, CultureInfo.InvariantCulture);
        double D(int n) => double.Parse(values[n], NumberStyles.Float, CultureInfo.InvariantCulture);
        var result = new Result(I(1), I(2), D(3), L(4), L(5), L(6), L(7), L(8), L(9), L(10));
        if (result.Target <= 0 || result.Duration <= 0 || result.Elapsed <= 0 ||
            result.Received < 0 || result.Displayed < 0 || result.Pending < 0 ||
            result.Dropped < 0 || result.PeakPending < 0 || result.StartBytes < 0 ||
            result.PeakBytes < 0 || double.IsNaN(result.Elapsed) || double.IsInfinity(result.Elapsed))
            throw new FormatException("측정값이 올바르지 않습니다.");
        return result;
    }

    private void OpenBaseline()
    {
        using var dialog = new OpenFileDialog { Filter = "GT39 CSV (*.csv)|*.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var previous = Parse(File.ReadAllText(dialog.FileName, Encoding.UTF8));
            var current = Parse(currentCsv);
            if (previous.Target != current.Target || previous.Duration != current.Duration)
                throw new InvalidOperationException("목표 로그 속도와 테스트 시간이 같아야 비교할 수 있습니다.");
            ShowComparison(previous, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or OverflowException or InvalidOperationException)
        {
            grid.Rows.Clear();
            comparisonCsv = "";
            export.Enabled = false;
            summary.Text = "비교 불가: " + ex.Message;
        }
    }

    private void ShowComparison(Result previous, Result current)
    {
        grid.Rows.Clear();
        var rows = new List<string[]>();
        int regressions = 0;
        void Add(string name, double before, double after, string unit, bool lowerBetter)
        {
            double percent = before == 0 ? (after == 0 ? 0 : double.NaN) : (after - before) / before * 100;
            bool zeroBaselineRegression = lowerBetter && before == 0 && after > 0;
            bool regressed = zeroBaselineRegression ||
                (!double.IsNaN(percent) && (lowerBetter ? percent > 10 : percent < -10));
            if (regressed) regressions++;
            string verdict = zeroBaselineRegression ? "성능 저하 가능(기준값 0)"
                : double.IsNaN(percent) ? "비교 불가(기준값 0)"
                : regressed ? "성능 저하 가능" : "허용 범위";
            string[] cells = { name, before.ToString("N2", CultureInfo.InvariantCulture) + unit,
                after.ToString("N2", CultureInfo.InvariantCulture) + unit,
                double.IsNaN(percent) ? "N/A" : percent.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + "%",
                verdict };
            grid.Rows.Add(cells);
            rows.Add(cells);
        }
        Add("실측 화면 출력 속도", previous.Throughput, current.Throughput, "줄/초", false);
        Add("최대 대기열", previous.PeakPending, current.PeakPending, "줄", true);
        Add("생략 로그", previous.Dropped, current.Dropped, "줄", true);
        Add("관리 힙 최대 증가량", previous.PeakGrowth / 1048576d,
            current.PeakGrowth / 1048576d, "MiB", true);
        Add("실행 소요 시간", previous.Elapsed, current.Elapsed, "초", true);
        comparisonCsv = "Metric,Previous,Current,Change,Assessment\r\n" +
            string.Join("\r\n", rows.Select(row => string.Join(",", row.Select(Escape)))) + "\r\n";
        export.Enabled = true;
        summary.Text = $"목표 {current.Target:N0}줄/초 · {current.Duration}초 | 성능 저하 가능 항목 {regressions}개"
            + " | 판정 임계값 ±10% (참고용, 통계적 유의성 미검증)";
    }

    private static string Escape(string value) =>
        "\"" + value.Replace("\"", "\"\"") + "\"";

    private void Export()
    {
        if (comparisonCsv.Length == 0) return;
        using var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv",
            FileName = "GameTool_GT40_BenchmarkComparison.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(dialog.FileName, comparisonCsv, new UTF8Encoding(true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, ex.Message, "CSV 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
