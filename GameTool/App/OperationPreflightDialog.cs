using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class OperationPreflightDialog : Form
{
    private OperationPreflightDialog(string action, string detail, OperationPreflight result)
    {
        Text = action + " 사전 안전 검증"; StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(1050, 650); MinimumSize = new Size(700, 450);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), RowCount = 4, ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 74)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        layout.Controls.Add(new TextBox { Text = detail, Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical }, 0, 0);
        layout.Controls.Add(new Label { Dock = DockStyle.Fill, Text = $"통과 {result.Checks.Count(c => c.Level == "통과")} | 주의 {result.Checks.Count(c => c.Level == "주의")} | 차단 {result.Checks.Count(c => c.Level == "차단")}" + (result.Blocked ? " — 차단 항목을 수정하세요." : " — 주의 사항을 확인한 후 실행하세요.") }, 0, 1);
        var grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect };
        grid.Columns.Add("level", "상태"); grid.Columns.Add("name", "검증 항목"); grid.Columns.Add("detail", "상세");
        grid.Columns[0].FillWeight = 12; grid.Columns[1].FillWeight = 28; grid.Columns[2].FillWeight = 100;
        grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True; grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        foreach (var item in result.Checks.OrderBy(c => c.Level == "차단" ? 0 : c.Level == "주의" ? 1 : 2))
            grid.Rows.Add(item.Level, item.Name, IncidentAnalysisService.Redact(item.Detail));
        layout.Controls.Add(grid, 0, 2);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = "닫기 / 취소", AutoSize = true, DialogResult = DialogResult.Cancel };
        var proceed = new Button { Text = "확인 후 실행", AutoSize = true, DialogResult = DialogResult.OK, Enabled = !result.Blocked };
        bar.Controls.Add(cancel); bar.Controls.Add(proceed); CancelButton = cancel;
        layout.Controls.Add(bar, 0, 3); Controls.Add(layout);
        ToolTheme.Apply(this);
        foreach (DataGridViewRow row in grid.Rows)
            if (Equals(row.Cells[0].Value, "차단")) row.Cells[0].Style.ForeColor = Color.Firebrick;
            else if (Equals(row.Cells[0].Value, "주의")) row.Cells[0].Style.ForeColor = Color.DarkGoldenrod;
    }

    internal static bool Confirm(IWin32Window owner, string action, string detail, OperationPreflight result)
    {
        using var dialog = new OperationPreflightDialog(action, detail, result);
        var answer = dialog.ShowDialog(owner);
        return !result.Blocked && answer == DialogResult.OK;
    }
}
