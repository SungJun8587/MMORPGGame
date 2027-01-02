using System;
using System.IO;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class HistoricalLogDialog : Form
{
    private readonly string root;
    private readonly TextBox query = new() { Width = 280, PlaceholderText = "검색어 (선택)" };
    private readonly ComboBox source = new() { Width = 140, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox level = new() { Width = 100, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly DateTimePicker from = new() { Format = DateTimePickerFormat.Short, ShowCheckBox = true, Checked = false, Width = 130 };
    private readonly DateTimePicker through = new() { Format = DateTimePickerFormat.Short, ShowCheckBox = true, Checked = false, Width = 130 };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 42, AutoEllipsis = true };
    private CancellationTokenSource? active;
    internal HistoricalLogDialog(string directory)
    {
        root = directory; Text = "과거 로그 검색"; Size = new Size(1150, 700); MinimumSize = new Size(800, 450);
        StartPosition = FormStartPosition.CenterParent;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 80, AutoScroll = true, Padding = new Padding(6) };
        source.Items.Add("전체"); source.Items.AddRange(LogStreamAnalysis.Sources); source.SelectedIndex = 0;
        level.Items.AddRange(new object[] { "전체", "ERROR", "WARNING", "INFO", "DEBUG", "TRACE", "기타" }); level.SelectedIndex = 0;
        var start = new Button { Text = "검색", AutoSize = true };
        var stop = new Button { Text = "취소", AutoSize = true };
        bar.Controls.AddRange(new Control[] { query, source, level, new Label { Text = "시작일", AutoSize = true }, from,
            new Label { Text = "종료일", AutoSize = true }, through, start, stop });
        Controls.Add(output); Controls.Add(status); Controls.Add(bar);
        start.Click += async (_, _) => await Search();
        stop.Click += (_, _) => active?.Cancel();
        FormClosing += (_, _) => active?.Cancel();
        StudioTheme.Apply(this);
    }
    private async Task Search()
    {
        if (active != null) return;
        var filter = new LogStreamAnalysis.Filter(query.Text.Trim(), source.Text, level.Text, from.Checked ? from.Value.Date : null, through.Checked ? through.Value.Date : null);
        if (filter.From.HasValue && filter.Through.HasValue && filter.From.Value > filter.Through.Value) { status.Text = "기간을 확인하세요."; return; }
        using var cts = new CancellationTokenSource(); active = cts;
        status.Text = "탐색 및 검색 중..."; output.Clear();
        try
        {
            var result = await Task.Run(() => Scan(filter, cts.Token), cts.Token);
            if (!IsDisposed) { output.Text = result; status.Text = "검색 완료 · 시작/종료일은 로그 시각 기준 (미확인 시각 제외)"; }
        }
        catch (OperationCanceledException) { if (!IsDisposed) status.Text = "취소됨"; }
        catch (Exception ex) { if (!IsDisposed) status.Text = ex.Message; }
        finally { active = null; }
    }
    private string Scan(LogStreamAnalysis.Filter filter, CancellationToken token)
    {
        var scan = LogStorageService.Scan(root, 0, 0, token);
        var text = new StringBuilder(); int hits = 0, skipped = 0;
        var budget = new LogStreamAnalysis.Budget(LogStreamAnalysis.SearchCharBudget);
        foreach (var entry in scan.Files)
        {
            token.ThrowIfCancellationRequested();
            if (filter.Source != "전체" && LogStreamAnalysis.Source(entry.Path) != filter.Source) continue;
            try
            {
                using var reader = LogStreamAnalysis.Open(entry.Path);
                foreach (var record in LogStreamAnalysis.ReadLines(reader, budget, token))
                {
                    if (!LogStreamAnalysis.Matches(filter, entry.Path, record.Text)) continue;
                    text.Append(Path.GetRelativePath(root, entry.Path)).Append(':').Append(record.Number).Append(" | ")
                        .AppendLine(record.Text.Length > 4096 ? record.Text[..4096] + " …" : record.Text);
                    if (++hits >= 1000) break;
                }
            }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
            if (hits >= 1000 || budget.Limited) break;
        }
        return text.AppendLine($"검색 결과 {hits}건, 접근 실패 {skipped + scan.Skipped}개, 긴 줄 제외 {budget.LongLines}개, 탐색 제한 {scan.Limited}, 읽기 제한 {budget.Limited}, 결과 제한 {hits >= 1000}").ToString();
    }
}
