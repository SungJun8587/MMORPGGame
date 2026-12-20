using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT42: Compare two independent sets of completed GT39 measurements.</summary>
internal sealed class LogBenchmarkRegressionDialog : Form
{
    private readonly Button baseline = new() { Text = "이전 CSV 그룹 선택", AutoSize = true };
    private readonly Button current = new() { Text = "현재 CSV 그룹 선택", AutoSize = true };
    private readonly Button export = new() { Text = "비교 CSV 저장", AutoSize = true, Enabled = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 58, AutoEllipsis = true,
        Padding = new Padding(8), TextAlign = ContentAlignment.MiddleLeft };
    private readonly DataGridView table = new() { Dock = DockStyle.Fill, ReadOnly = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private Sample[]? before;
    private Sample[]? after;
    private string report = "";

    internal LogBenchmarkRegressionDialog()
    {
        Text = "반복 측정 성능 회귀 비교";
        Width = 1050; Height = 540; StartPosition = FormStartPosition.CenterParent;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8) };
        bar.Controls.Add(baseline); bar.Controls.Add(current); bar.Controls.Add(export);
        foreach (var name in new[] { "측정 항목", "이전 중앙값", "현재 중앙값", "중앙값 변화", "이전 범위", "현재 범위", "판정" })
            table.Columns.Add("c" + table.Columns.Count, name);
        Controls.Add(table); Controls.Add(status); Controls.Add(bar);
        baseline.Click += (_, _) => LoadGroup(true);
        current.Click += (_, _) => LoadGroup(false);
        export.Click += (_, _) => Export();
        status.Text = "각 그룹에서 완료된 GT39 CSV를 2~100개 선택하세요. 두 그룹의 목표 속도와 측정 시간은 같아야 합니다.";
    }

    private sealed record Sample(int Rate, int Duration, double Elapsed, long Displayed,
        long Dropped, long PeakPending, long StartMemory, long PeakMemory)
    {
        internal double Throughput => Displayed / Elapsed;
        internal double MemoryMiB => Math.Max(0, PeakMemory - StartMemory) / 1048576d;
    }

    private static Sample Read(string path)
    {
        var lines = File.ReadAllText(path, Encoding.UTF8).TrimStart('\uFEFF')
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        string[] header = { "Result", "TargetLinesPerSecond", "DurationSeconds", "ElapsedSeconds",
            "Received", "Displayed", "Pending", "Dropped", "PeakPending", "StartManagedBytes", "PeakManagedBytes" };
        if (lines.Length != 2 || !lines[0].Split(',').SequenceEqual(header, StringComparer.Ordinal))
            throw new FormatException("GT39 CSV 형식이 아닙니다: " + Path.GetFileName(path));
        var cells = lines[1].Split(',');
        if (cells.Length != header.Length || cells[0] != "Completed")
            throw new FormatException("완료된 측정만 지원합니다: " + Path.GetFileName(path));
        LogBenchmarkCsvValidation.Validate(cells);
        int I(int i) => int.Parse(cells[i], NumberStyles.Integer, CultureInfo.InvariantCulture);
        long L(int i) => long.Parse(cells[i], NumberStyles.Integer, CultureInfo.InvariantCulture);
        double D(int i) => double.Parse(cells[i], NumberStyles.Float, CultureInfo.InvariantCulture);
        var sample = new Sample(I(1), I(2), D(3), L(5), L(7), L(8), L(9), L(10));
        if (sample.Rate <= 0 || sample.Duration <= 0 || sample.Elapsed <= 0 ||
            double.IsNaN(sample.Elapsed) || double.IsInfinity(sample.Elapsed) ||
            sample.Displayed < 0 || sample.Dropped < 0 || sample.PeakPending < 0 ||
            sample.StartMemory < 0 || sample.PeakMemory < 0)
            throw new FormatException("측정값이 올바르지 않습니다: " + Path.GetFileName(path));
        return sample;
    }

    private void LoadGroup(bool isBaseline)
    {
        using var dialog = new OpenFileDialog { Filter = "GT39 CSV (*.csv)|*.csv", Multiselect = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            if (dialog.FileNames.Length < 2 || dialog.FileNames.Length > 100)
                throw new InvalidOperationException("각 그룹은 2~100개 파일이어야 합니다.");
            var samples = dialog.FileNames.Select(Read).ToArray();
            if (samples.Any(x => x.Rate != samples[0].Rate || x.Duration != samples[0].Duration))
                throw new InvalidOperationException("그룹 내 목표 속도와 측정 시간이 일치하지 않습니다.");
            var other = isBaseline ? after : before;
            if (other != null && (other[0].Rate != samples[0].Rate || other[0].Duration != samples[0].Duration))
                throw new InvalidOperationException("이전·현재 그룹의 목표 속도와 측정 시간이 다릅니다.");
            if (isBaseline) before = samples; else after = samples;
            table.Rows.Clear(); report = ""; export.Enabled = false;
            if (before != null && after != null) Compare();
            else status.Text = $"이전 그룹 {before?.Length ?? 0}개 / 현재 그룹 {after?.Length ?? 0}개. 나머지 그룹을 선택하세요.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or OverflowException or InvalidOperationException)
        {
            if (isBaseline) before = null; else after = null;
            table.Rows.Clear();
            report = "";
            export.Enabled = false;
            status.Text = "파일 불러오기 실패: " + ex.Message;
        }
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        int n = values.Length;
        return n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) / 2;
    }

    private void Compare()
    {
        var previous = before!;
        var latest = after!;
        var csvRows = new List<string[]>();
        int alerts = 0;
        void Add(string name, Func<Sample, double> selector, string unit, bool lowerBetter)
        {
            var a = previous.Select(selector).ToArray();
            var b = latest.Select(selector).ToArray();
            var am = Median((double[])a.Clone());
            var bm = Median((double[])b.Clone());
            double change = am == 0 ? (bm == 0 ? 0 : double.NaN) : (bm - am) / am * 100;
            // A zero baseline followed by a positive cost is a regression even though
            // the percentage change is mathematically undefined.
            bool zeroBaselineRegression = lowerBetter && am == 0 && bm > 0;
            bool alert = zeroBaselineRegression ||
                (!double.IsNaN(change) && (lowerBetter ? change > 10 : change < -10));
            if (alert) alerts++;
            string fmt(double v) => v.ToString("N2", CultureInfo.InvariantCulture) + unit;
            string[] cells = { name, fmt(am), fmt(bm),
                double.IsNaN(change) ? "N/A" : change.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + "%",
                fmt(a.Min()) + " ~ " + fmt(a.Max()), fmt(b.Min()) + " ~ " + fmt(b.Max()),
                zeroBaselineRegression ? "저하 가능(기준값 0)" : double.IsNaN(change) ? "기준값 0" : alert ? "저하 가능" : "허용 범위" };
            table.Rows.Add(cells); csvRows.Add(cells);
        }
        Add("화면 출력 속도", x => x.Throughput, "줄/초", false);
        Add("최대 대기열", x => x.PeakPending, "줄", true);
        Add("생략 로그", x => x.Dropped, "줄", true);
        Add("관리 힙 최대 증가량", x => x.MemoryMiB, "MiB", true);
        Add("실행 소요 시간", x => x.Elapsed, "초", true);
        string Escape(string v) => "\"" + v.Replace("\"", "\"\"") + "\"";
        report = "Metric,PreviousMedian,CurrentMedian,ChangePercent,PreviousRange,CurrentRange,Assessment\r\n"
            + string.Join("\r\n", csvRows.Select(r => string.Join(",", r.Select(Escape)))) + "\r\n";
        export.Enabled = true;
        status.Text = $"동일 조건 {previous[0].Rate:N0}줄/초 × {previous[0].Duration}초 | 이전 {previous.Length}회 / 현재 {latest.Length}회"
            + $" | 저하 가능 {alerts}항목 | 중앙값 변화 ±10% 기준, 통계적 유의성 검정 아님.";
    }

    private void Export()
    {
        if (report.Length == 0) return;
        using var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv",
            FileName = "GameTool_GT42_Regression.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(dialog.FileName, report, new UTF8Encoding(true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, ex.Message, "CSV 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
