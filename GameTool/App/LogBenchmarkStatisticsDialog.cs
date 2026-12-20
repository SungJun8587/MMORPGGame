using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT41: Compare repeated, completed GT39 benchmark runs under identical settings.</summary>
internal sealed class LogBenchmarkStatisticsDialog : Form
{
    private readonly Button load = new() { Text = "GT39 CSV 여러 개 선택", AutoSize = true };
    private readonly Button export = new() { Text = "요약 CSV 저장", AutoSize = true, Enabled = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 58, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8) };
    private readonly DataGridView table = new() { Dock = DockStyle.Fill, ReadOnly = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private string summaryCsv = "";

    internal LogBenchmarkStatisticsDialog()
    {
        Text = "반복 로그 성능 통계";
        Width = 960; Height = 520; StartPosition = FormStartPosition.CenterParent;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8) };
        toolbar.Controls.Add(load); toolbar.Controls.Add(export);
        foreach (var heading in new[] { "측정 항목", "횟수", "평균", "중앙값", "최솟값", "최댓값" })
            table.Columns.Add("col" + table.Columns.Count, heading);
        Controls.Add(table); Controls.Add(status); Controls.Add(toolbar);
        load.Click += (_, _) => LoadFiles();
        export.Click += (_, _) => Export();
        status.Text = "동일한 설정에서 완료된 GT39 CSV를 2개 이상 선택하세요. (최대 100개)";
    }

    private sealed record Sample(int Rate, int Duration, double Elapsed, long Displayed,
        long Dropped, long PeakPending, long StartMemory, long PeakMemory)
    {
        internal double Throughput => Displayed / Elapsed;
        internal double GrowthMiB => Math.Max(0, PeakMemory - StartMemory) / 1048576d;
    }

    private static Sample ReadSample(string path)
    {
        var lines = File.ReadAllText(path, Encoding.UTF8).TrimStart('\uFEFF')
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        string[] header = { "Result", "TargetLinesPerSecond", "DurationSeconds", "ElapsedSeconds",
            "Received", "Displayed", "Pending", "Dropped", "PeakPending", "StartManagedBytes", "PeakManagedBytes" };
        if (lines.Length != 2 || !lines[0].Split(',').SequenceEqual(header, StringComparer.Ordinal))
            throw new FormatException("GT39 형식이 아닙니다: " + Path.GetFileName(path));
        var cells = lines[1].Split(',');
        if (cells.Length != header.Length || cells[0] != "Completed")
            throw new FormatException("완료된 GT39 결과가 아닙니다: " + Path.GetFileName(path));
        LogBenchmarkCsvValidation.Validate(cells);
        int I(int i) => int.Parse(cells[i], CultureInfo.InvariantCulture);
        long L(int i) => long.Parse(cells[i], CultureInfo.InvariantCulture);
        double D(int i) => double.Parse(cells[i], CultureInfo.InvariantCulture);
        var result = new Sample(I(1), I(2), D(3), L(5), L(7), L(8), L(9), L(10));
        if (result.Rate <= 0 || result.Duration <= 0 || result.Elapsed <= 0 ||
            double.IsNaN(result.Elapsed) || double.IsInfinity(result.Elapsed) ||
            result.Displayed < 0 || result.Dropped < 0 || result.PeakPending < 0 ||
            result.StartMemory < 0 || result.PeakMemory < 0)
            throw new FormatException("측정값이 잘못되었습니다: " + Path.GetFileName(path));
        return result;
    }

    private void LoadFiles()
    {
        using var picker = new OpenFileDialog { Filter = "GT39 CSV (*.csv)|*.csv", Multiselect = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        table.Rows.Clear(); summaryCsv = ""; export.Enabled = false;
        try
        {
            if (picker.FileNames.Length < 2 || picker.FileNames.Length > 100)
                throw new InvalidOperationException("CSV 파일을 2~100개 선택하세요.");
            var samples = picker.FileNames.Select(ReadSample).ToArray();
            if (samples.Any(x => x.Rate != samples[0].Rate || x.Duration != samples[0].Duration))
                throw new InvalidOperationException("목표 속도와 테스트 시간이 서로 다릅니다.");
            var rows = new List<string[]>();
            void Add(string label, IEnumerable<double> numbers, string unit)
            {
                var values = numbers.OrderBy(x => x).ToArray();
                int n = values.Length;
                double median = n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) / 2;
                string Format(double value) => value.ToString("F2", CultureInfo.InvariantCulture) + unit;
                string[] row = { label, n.ToString(CultureInfo.InvariantCulture),
                    Format(values.Average()), Format(median), Format(values[0]), Format(values[n - 1]) };
                table.Rows.Add(row); rows.Add(row);
            }
            Add("화면 출력 속도", samples.Select(x => x.Throughput), "줄/초");
            Add("최대 대기열", samples.Select(x => (double)x.PeakPending), "줄");
            Add("생략 로그", samples.Select(x => (double)x.Dropped), "줄");
            Add("관리 힙 최대 증가량", samples.Select(x => x.GrowthMiB), "MiB");
            Add("소요 시간", samples.Select(x => x.Elapsed), "초");
            string Escape(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
            summaryCsv = "Metric,Count,Mean,Median,Minimum,Maximum\r\n" +
                string.Join("\r\n", rows.Select(r => string.Join(",", r.Select(Escape)))) + "\r\n";
            export.Enabled = true;
            status.Text = $"동일 조건: {samples[0].Rate:N0}줄/초 × {samples[0].Duration}초 | 완료된 측정 {samples.Length}회 | 통계는 기술통계이며 성능 개선의 유의성을 검증하지 않습니다.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or OverflowException or InvalidOperationException)
        {
            status.Text = "분석 실패: " + ex.Message;
        }
    }

    private void Export()
    {
        if (summaryCsv.Length == 0) return;
        using var picker = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv",
            FileName = "GameTool_GT41_LogBenchmarkStatistics.csv" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(picker.FileName, summaryCsv, new UTF8Encoding(true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, ex.Message, "CSV 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
