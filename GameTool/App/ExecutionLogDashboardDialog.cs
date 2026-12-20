using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only browser for GT19 execution logs; never modifies the log files.</summary>
internal sealed class ExecutionLogDashboardDialog : Form
{
    private static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MMORPGGame", "GameTool", "ExecutionLogs");

    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };
    private readonly TextBox filter = new() { Width = 180, PlaceholderText = "파일명/상태 검색" };
    private readonly ComboBox stateFilter = new() { Width = 110, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown retentionDays = new() { Width = 65, Minimum = 1, Maximum = 3650, Value = 30 };
    private readonly TextBox preview = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Both, WordWrap = false,
        Font = new Font(FontFamily.GenericMonospace, 9)
    };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 28 };
    private readonly List<LogEntry> entries = new();
    private sealed record LogEntry(string File, DateTime Modified, long Bytes, string State, string Path);

    public ExecutionLogDashboardDialog()
    {
        Text = "실행 로그 대시보드";
        Width = 1120; Height = 720; MinimumSize = new Size(780, 500);
        StartPosition = FormStartPosition.CenterParent;
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(6) };
        var refresh = new Button { Text = "새로고침", AutoSize = true };
        var open = new Button { Text = "로그 폴더 열기", AutoSize = true };
        var export = new Button { Text = "목록 CSV 저장", AutoSize = true };
        var cleanup = new Button { Text = "오래된 로그 정리", AutoSize = true };
        var analyze = new Button { Text = "오류 분석", AutoSize = true };
        stateFilter.Items.AddRange(new object[] { "전체", "성공", "실패", "취소/실패", "미완료" });
        stateFilter.SelectedIndex = 0;
        top.Controls.Add(filter); top.Controls.Add(stateFilter); top.Controls.Add(refresh);
        top.Controls.Add(open); top.Controls.Add(export);
        top.Controls.Add(new Label { Text = "보관 일수", AutoSize = true, Margin = new Padding(8, 8, 2, 0) });
        top.Controls.Add(retentionDays); top.Controls.Add(cleanup); top.Controls.Add(analyze);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 290 };
        grid.Columns.Add("File", "파일");
        grid.Columns.Add("Modified", "수정 시각");
        grid.Columns.Add("Bytes", "크기 (bytes)");
        grid.Columns.Add("State", "상태");
        split.Panel1.Controls.Add(grid);
        split.Panel2.Controls.Add(preview);
        Controls.Add(split); Controls.Add(status); Controls.Add(top);
        refresh.Click += async (_, _) => await RefreshAsync();
        filter.TextChanged += (_, _) => ApplyFilter();
        stateFilter.SelectedIndexChanged += (_, _) => ApplyFilter();
        cleanup.Click += async (_, _) => await CleanupAsync();
        analyze.Click += (_, _) => { using var dialog = new ExecutionErrorAnalysisDialog(); dialog.ShowDialog(this); };
        grid.SelectionChanged += (_, _) => ShowSelection();
        open.Click += (_, _) =>
        {
            if (!Directory.Exists(LogDirectory)) { MessageBox.Show(this, "로그 폴더가 없습니다."); return; }
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + LogDirectory + "\"") { UseShellExecute = true });
        };
        export.Click += (_, _) => ExportCsv();
        Shown += async (_, _) => await RefreshAsync();
    }

    private static string StateOf(string text)
    {
        var end = text.Split('\n').Reverse().FirstOrDefault(line => line.Contains("[END]", StringComparison.Ordinal));
        if (end == null) return "미완료/알 수 없음";
        if (end.Contains("canceled or failed", StringComparison.OrdinalIgnoreCase)) return "취소/실패";
        var index = end.IndexOf("exit=", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return "알 수 없음";
        var token = end[(index + 5)..].Split(',', ' ', '\r', '\n')[0];
        return int.TryParse(token, out var code) ? (code == 0 ? "성공" : "실패 (" + code + ")") : "알 수 없음";
    }

    private static string ReadTail(string path, int maxBytes = 256 * 1024)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > maxBytes) stream.Seek(-maxBytes, SeekOrigin.End);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private async Task RefreshAsync()
    {
        status.Text = "로그 목록을 불러오는 중...";
        try
        {
            var items = await Task.Run(() =>
            {
                if (!Directory.Exists(LogDirectory)) return new List<LogEntry>();
                var list = new List<LogEntry>();
                foreach (var path in Directory.EnumerateFiles(LogDirectory, "*.log", SearchOption.TopDirectoryOnly)
                                              .OrderByDescending(File.GetLastWriteTimeUtc).Take(1000))
                {
                    try
                    {
                        var file = new FileInfo(path);
                        list.Add(new LogEntry(file.Name, file.LastWriteTime, file.Length,
                            StateOf(ReadTail(path, 8192)), path));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return list;
            });
            if (IsDisposed) return;
            entries.Clear(); entries.AddRange(items);
            ApplyFilter();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status.Text = "로그 검색 오류: " + ex.Message;
        }
    }

    private void ApplyFilter()
    {
        string query = filter.Text.Trim();
        grid.Rows.Clear();
        var selectedState = stateFilter.SelectedItem?.ToString() ?? "전체";
        foreach (var entry in entries.Where(e =>
            (selectedState == "전체" || (selectedState == "미완료"
                ? e.State.StartsWith("미완료", StringComparison.Ordinal)
                : selectedState == "실패" ? e.State.StartsWith("실패", StringComparison.Ordinal)
                : e.State == selectedState))
            && (query.Length == 0
                || e.File.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.State.Contains(query, StringComparison.OrdinalIgnoreCase))))
        {
            var index = grid.Rows.Add(entry.File, entry.Modified.ToString("yyyy-MM-dd HH:mm:ss"),
                entry.Bytes, entry.State);
            grid.Rows[index].Tag = entry;
        }
        int success = entries.Count(e => e.State == "성공");
        int failed = entries.Count(e => e.State.StartsWith("실패", StringComparison.Ordinal)
            || e.State == "취소/실패");
        long totalBytes = entries.Sum(e => e.Bytes);
        status.Text = $"표시 {grid.Rows.Count} / 조회 {entries.Count}개 (최대 1,000) | 성공 {success} | 실패/취소 {failed} | "
            + $"실패율 {(entries.Count == 0 ? 0 : 100.0 * failed / entries.Count):F1}% | 조회 로그 {totalBytes / 1048576.0:F1} MiB";
        if (grid.Rows.Count == 0) preview.Clear();
    }

    private void ShowSelection()
    {
        if (grid.CurrentRow?.Tag is not LogEntry entry) return;
        try
        {
            preview.Text = ReadTail(entry.Path);
            preview.SelectionStart = preview.TextLength;
            preview.ScrollToCaret();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            preview.Text = "로그를 읽을 수 없습니다: " + ex.Message;
        }
    }


    private async Task CleanupAsync()
    {
        int days = (int)retentionDays.Value;
        DateTime cutoff = DateTime.UtcNow.AddDays(-days);
        List<(string Path, long Size)> candidates;
        try
        {
            candidates = await Task.Run(() =>
            {
                var result = new List<(string Path, long Size)>();
                if (!Directory.Exists(LogDirectory)) return result;
                foreach (var path in Directory.EnumerateFiles(LogDirectory, "*.log", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.LastWriteTimeUtc >= cutoff) continue;
                        // Never remove a running or unfinished process log.
                        var tail = ReadTail(path, 8192);
                        if (!tail.Contains("[END]", StringComparison.Ordinal)) continue;
                        result.Add((path, info.Length));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return result;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "정리 대상 검색 실패: " + ex.Message);
            return;
        }
        long bytes = candidates.Sum(c => c.Size);
        if (candidates.Count == 0)
        {
            MessageBox.Show(this, $"{days}일 이전의 완료된 로그가 없습니다.");
            return;
        }
        var confirmation = MessageBox.Show(this,
            $"{days}일 이전의 완료된 로그 {candidates.Count}개 ({bytes / 1048576.0:F1} MiB)를 삭제합니다.\n"
            + "진행 중이거나 종료 기록이 없는 로그는 제외합니다. 계속할까요?",
            "로그 삭제 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (confirmation != DialogResult.Yes) return;
        int deleted = 0, skipped = 0;
        await Task.Run(() =>
        {
            foreach (var item in candidates)
            {
                try
                {
                    var info = new FileInfo(item.Path);
                    if (!info.Exists || info.LastWriteTimeUtc >= cutoff || !ReadTail(item.Path, 8192).Contains("[END]", StringComparison.Ordinal))
                    { skipped++; continue; }
                    // Exclusive access prevents deleting a log still held by the writer.
                    using (var exclusive = new FileStream(item.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    File.Delete(item.Path);
                    deleted++;
                }
                catch (IOException) { skipped++; }
                catch (UnauthorizedAccessException) { skipped++; }
            }
        });
        if (!IsDisposed)
        {
            MessageBox.Show(this, $"삭제 {deleted}개, 건너뜀 {skipped}개");
            await RefreshAsync();
        }
    }

    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    private void ExportCsv()
    {
        using var dialog = new SaveFileDialog { Filter = "CSV 파일|*.csv", FileName = "GameTool_ExecutionLogs.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
            writer.WriteLine("File,Modified,Bytes,State");
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.Tag is not LogEntry e) continue;
                writer.WriteLine(string.Join(",", Csv(e.File), Csv(e.Modified.ToString("O")),
                    e.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture), Csv(e.State)));
            }
            MessageBox.Show(this, "CSV 저장 완료");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "CSV 저장 실패: " + ex.Message);
        }
    }
}
